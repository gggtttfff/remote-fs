using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using RemoteFs.Common;
using RemoteFs.Config;

namespace RemoteFs.Agent;

/// <summary>
/// 在服务器本机监听备用端口。Windows 上的 remote-fs 只在 SSH 连不上时才会连过来。
/// </summary>
public static class AgentListener
{
    internal const int MaximumConnections = 16;
    internal const int InflightFrameBytes = 64 * 1024 * 1024;
    internal const int ResponseWriteTimeoutMilliseconds = 120_000;

    public static async Task<int> RunAsync(AppConfig config, int port, CancellationToken cancellationToken)
    {
        IReadOnlyList<Renci.SshNet.Security.Key> authorizedKeys;
        try
        {
            authorizedKeys = AgentSshIdentity.LoadAuthorizedKeys(config.AgentAuthorizedKeysPath);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"拒绝监听：{exception.Message}");
            return 1;
        }

        if (config.AgentAllowedRoots.Count == 0)
        {
            Console.Error.WriteLine(
                "拒绝监听：agentAllowedRoots 为空。请在 config.json 写明允许修改的目录，例如 [\"/var/www\"]。");
            return 1;
        }

        if (port is < 1 or > 65535)
        {
            Console.Error.WriteLine($"端口 {port} 不在 1-65535 之间");
            return 1;
        }

        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var connectionSlots = new SemaphoreSlim(MaximumConnections, MaximumConnections);
        using var executor = new AgentToolExecutor(config, shutdown.Token);
        var frameBudget = new AgentFrameBudget(InflightFrameBytes);
        var sessions = new HashSet<Task>();
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        Console.WriteLine($"备用通道已监听 0.0.0.0:{port}");
        Console.WriteLine("允许目录: " + string.Join(", ", config.AgentAllowedRoots));
        AuditLogger.Info($"备用通道已监听 0.0.0.0:{port}");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (!connectionSlots.Wait(0))
                {
                    client.Dispose();
                    AuditLogger.Warn($"备用通道连接已达上限 {MaximumConnections}，拒绝新连接");
                    continue;
                }

                sessions.RemoveWhere(task => task.IsCompleted);
                sessions.Add(HandleClientAsync(client, authorizedKeys, executor, frameBudget,
                    connectionSlots, shutdown.Token));
            }
        }
        finally
        {
            listener.Stop();
            shutdown.Cancel();
            await Task.WhenAll(sessions);
        }

        return 0;
    }

    /// <summary>命令行里的 --port 优先，其次用配置，都没有则用 43336。</summary>
    public static int ResolvePort(AppConfig config, string[] args)
    {
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] is "--port" or "-p" && index + 1 < args.Length
                && int.TryParse(args[index + 1], out var port))
            {
                return port;
            }
        }

        return config.AgentListenPort > 0 ? config.AgentListenPort : 43336;
    }

    private static async Task HandleClientAsync(
        TcpClient client,
        IReadOnlyList<Renci.SshNet.Security.Key> authorizedKeys,
        AgentToolExecutor executor,
        AgentFrameBudget frameBudget,
        SemaphoreSlim connectionSlots,
        CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                using (var authentication = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    authentication.CancelAfter(TimeSpan.FromSeconds(30));
                    if (!await AgentHandshake.AuthenticateAsServerAsync(stream, authorizedKeys, authentication.Token))
                    {
                        AuditLogger.Warn("备用通道公钥认证失败");
                        return;
                    }
                }

                while (!cancellationToken.IsCancellationRequested)
                {
                    using var requestIdle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    requestIdle.CancelAfter(TimeSpan.FromMinutes(10));
                    using var frame = await AgentFrame.ReadRequestAsync(stream, frameBudget, requestIdle.Token);
                    if (frame is null)
                    {
                        return;
                    }

                    await ProcessRequestAsync(client, stream, frame, executor, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                AuditLogger.Info("备用通道已取消或空闲超时，关闭连接");
            }
            catch (Exception exception)
            {
                AuditLogger.Warn($"备用通道处理连接失败: {exception.Message}");
            }
            finally
            {
                connectionSlots.Release();
            }
        }
    }

    private static async Task ProcessRequestAsync(
        TcpClient client, Stream stream, AgentRequestFrame frame,
        AgentToolExecutor executor, CancellationToken cancellationToken)
    {
        var request = JsonNode.Parse(frame.Json) as JsonObject;
        if (request is null)
        {
            await WriteResponseAsync(stream, false, "请求不是 JSON 对象", cancellationToken);
            return;
        }

        var tool = request["tool"]?.GetValue<string>() ?? string.Empty;
        var arguments = request["arguments"] as JsonObject ?? new JsonObject();
        var path = arguments["path"] is JsonValue pathValue
            && pathValue.TryGetValue<string>(out var pathText) ? pathText : null;
        AuditLogger.Info($"备用通道 {tool} {path}");

        using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var monitorStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var monitor = WatchDisconnectAsync(client, execution, monitorStop.Token);
        try
        {
            // 1.1 执行时限由工具负责，不复用读请求的空闲超时。
            var (ok, text) = await Task.Run(() => executor.Execute(tool, arguments, execution.Token), execution.Token);
            execution.Token.ThrowIfCancellationRequested();
            using var responseWrite = CancellationTokenSource.CreateLinkedTokenSource(execution.Token);
            responseWrite.CancelAfter(ResponseWriteTimeoutMilliseconds);
            await WriteResponseAsync(stream, ok, text, responseWrite.Token);
        }
        finally
        {
            monitorStop.Cancel();
            await monitor;
        }
    }

    private static async Task WatchDisconnectAsync(
        TcpClient client, CancellationTokenSource execution, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(250, cancellationToken);
                if (client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0)
                {
                    AuditLogger.Info("备用通道客户端已断开，取消在途执行");
                    execution.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            execution.Cancel();
        }
    }

    private static async Task WriteResponseAsync(Stream stream, bool ok, string text, CancellationToken cancellationToken)
    {
        var response = new JsonObject
        {
            ["ok"] = ok,
            ["text"] = text
        };
        await AgentFrame.WriteAsync(stream, response.ToJsonString(), cancellationToken);
    }
}
