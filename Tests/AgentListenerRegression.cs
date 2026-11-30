using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using RemoteFs.Agent;
using RemoteFs.Config;

namespace RemoteFs.RegressionTests;

internal static class AgentListenerRegression
{
    public static async Task RunAsync()
    {
        await FrameBackpressureAsync();
        var directory = Path.Combine(Path.GetTempPath(), "remote-fs-listener-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var key = RSA.Create(2048);
            var privateKeyPath = Path.Combine(directory, "identity");
            var publicKeyPath = privateKeyPath + ".pub";
            File.WriteAllText(privateKeyPath, key.ExportRSAPrivateKeyPem());
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(privateKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.WriteAllText(publicKeyPath, EncodePublicKey(key.ExportParameters(false)));
            var profile = new HostProfile { Name = "regression", PrivateKeyPath = privateKeyPath };
            var configuration = new AppConfig
            {
                AgentAuthorizedKeysPath = publicKeyPath,
                AgentAllowedRoots = ["/"],
                RemoteExecPolicy = RemoteExecPolicy.Allow,
                MaxOutputCharacters = 4096
            };
            await AuthenticationAndDisconnectAsync(configuration, profile, directory);
            await ConnectionLimitAsync(configuration);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task FrameBackpressureAsync()
    {
        var budget = new AgentFrameBudget(2);
        using var firstStream = Frame("{}");
        using var secondStream = Frame("{}");
        using var first = await AgentFrame.ReadRequestAsync(firstStream, budget, CancellationToken.None)
            ?? throw new Exception("首帧未读到");
        var pending = AgentFrame.ReadRequestAsync(secondStream, budget, CancellationToken.None);
        if (pending.IsCompleted)
        {
            throw new Exception("请求处理未结束时提前释放了帧预算");
        }

        first.Dispose();
        using var second = await pending.WaitAsync(TimeSpan.FromSeconds(2))
            ?? throw new Exception("归还预算后第二帧未恢复");
        second.Dispose();

        using var reservation = await budget.ReserveAsync(2, CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        var waiting = budget.ReserveAsync(2, cancelled.Token);
        cancelled.Cancel();
        try
        {
            using var unexpected = await waiting;
            throw new Exception("帧预算等待未响应取消");
        }
        catch (OperationCanceledException)
        {
        }

        reservation.Dispose();
        using var afterCancellation = Frame("{}");
        using var resumed = await AgentFrame.ReadRequestAsync(afterCancellation, budget, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
        var partialBudget = new AgentFrameBudget(3);
        using var truncated = Frame("{}", declaredLength: 3);
        try
        {
            using var unexpected = await AgentFrame.ReadRequestAsync(truncated, partialBudget, CancellationToken.None);
            throw new Exception("半帧被当成完整请求");
        }
        catch (InvalidOperationException)
        {
        }
        using var afterFailure = Frame("{}");
        using var recovered = await AgentFrame.ReadRequestAsync(afterFailure, partialBudget, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Console.WriteLine("PASS 在途帧预算背压、归还、取消和半帧拒绝");
    }

    private static async Task AuthenticationAndDisconnectAsync(AppConfig configuration, HostProfile profile, string directory)
    {
        using var shutdown = new CancellationTokenSource();
        var port = FreePort();
        var server = AgentListener.RunAsync(configuration, port, shutdown.Token);
        try
        {
            using (var invalid = new TcpClient())
            {
                await invalid.ConnectAsync(IPAddress.Loopback, port);
                var header = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(header, AgentFrame.AuthenticationMaxBytes + 1);
                await invalid.GetStream().WriteAsync(header);
                await ExpectClosedAsync(invalid);
            }

            using (var client = await ConnectAuthenticatedAsync(port, profile))
            {
                await AgentFrame.WriteAsync(client.GetStream(), new JsonObject
                {
                    ["tool"] = "unknown-regression-tool",
                    ["arguments"] = new JsonObject()
                }.ToJsonString(), CancellationToken.None);
                using var responseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var response = JsonNode.Parse(await AgentFrame.ReadAsync(client.GetStream(), responseTimeout.Token)
                    ?? throw new Exception("认证后没有响应"));
                if (response?["ok"]?.GetValue<bool>() != false
                    || response["text"]?.GetValue<string>().Contains("不支持工具 unknown-regression-tool") != true)
                {
                    throw new Exception("认证后的工具调用没有返回真实分派错误");
                }
            }

            Console.WriteLine("PASS 认证超长帧仅发送帧头即拒绝、合法签名后真实工具请求");
            if (OperatingSystem.IsLinux())
            {
                var processFile = Path.Combine(directory, "foreground.pid");
                using var client = await ConnectAuthenticatedAsync(port, profile);
                await AgentFrame.WriteAsync(client.GetStream(), new JsonObject
                {
                    ["tool"] = "remote_exec",
                    ["arguments"] = new JsonObject
                    {
                        ["command"] = $"echo $$ > '{processFile}'; sleep 30",
                        ["timeout"] = 30000
                    }
                }.ToJsonString(), CancellationToken.None);
                await UntilAsync(() => File.Exists(processFile) && new FileInfo(processFile).Length != 0,
                    "未启动断连回归命令");
                var processId = int.Parse(File.ReadAllText(processFile).Trim());
                client.Dispose();
                await UntilAsync(() => ProcessEnded(processId), "客户端断连后远端命令仍存活");
                Console.WriteLine("PASS 真实 TCP 客户端断连后取消并回收前台进程");
            }
        }
        finally
        {
            shutdown.Cancel();
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task ConnectionLimitAsync(AppConfig configuration)
    {
        using var shutdown = new CancellationTokenSource();
        var port = FreePort();
        var server = AgentListener.RunAsync(configuration, port, shutdown.Token);
        var clients = new List<TcpClient>();
        try
        {
            for (var index = 0; index < AgentListener.MaximumConnections; index++)
            {
                var client = new TcpClient();
                clients.Add(client);
                await client.ConnectAsync(IPAddress.Loopback, port);
                await AgentFrame.WriteAsync(client.GetStream(), "{\"type\":\"hello\"}", CancellationToken.None);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var challenge = await AgentFrame.ReadAsync(client.GetStream(), timeout.Token);
                if (JsonNode.Parse(challenge ?? "null")?["type"]?.GetValue<string>() != "challenge")
                {
                    throw new Exception("连接上限内的握手被拒绝");
                }
            }

            using var extra = new TcpClient();
            await extra.ConnectAsync(IPAddress.Loopback, port);
            await ExpectClosedAsync(extra);
            shutdown.Cancel();
            await server.WaitAsync(TimeSpan.FromSeconds(3));
            foreach (var client in clients)
            {
                await ExpectClosedAsync(client);
            }

            Console.WriteLine("PASS 慢握手连接达到总上限即拒绝、停机关闭所有在途连接");
        }
        finally
        {
            foreach (var client in clients)
            {
                client.Dispose();
            }

            shutdown.Cancel();
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task<TcpClient> ConnectAuthenticatedAsync(int port, HostProfile profile)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await Task.Run(() => AgentHandshake.AuthenticateAsClient(client.GetStream(),
                nonce => AgentSshIdentity.Sign(profile, nonce), timeout.Token));
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task ExpectClosedAsync(TcpClient client)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (await client.GetStream().ReadAsync(new byte[1], timeout.Token) != 0)
            {
                throw new Exception("应关闭的连接仍返回数据");
            }
        }
        catch (IOException)
        {
            // 1.1 TCP 复位与 EOF 均表示服务器已关闭连接。
        }
    }

    private static MemoryStream Frame(string text, int? declaredLength = null)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var stream = new MemoryStream();
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, declaredLength ?? payload.Length);
        stream.Write(header);
        stream.Write(payload);
        stream.Position = 0;
        return stream;
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task UntilAsync(Func<bool> predicate, string error)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(4))
            {
                throw new Exception(error);
            }

            await Task.Delay(25);
        }
    }

    private static bool ProcessEnded(int processId)
    {
        var path = $"/proc/{processId}/stat";
        if (!File.Exists(path))
        {
            return true;
        }

        try
        {
            var state = File.ReadAllText(path);
            return state[(state.LastIndexOf(')') + 2)..].StartsWith('Z');
        }
        catch (FileNotFoundException)
        {
            return true;
        }
    }

    private static string EncodePublicKey(RSAParameters parameters)
    {
        using var stream = new MemoryStream();
        WriteField(stream, Encoding.ASCII.GetBytes("ssh-rsa"));
        WriteField(stream, parameters.Exponent!);
        var modulus = parameters.Modulus!;
        if ((modulus[0] & 0x80) != 0)
        {
            var positive = new byte[modulus.Length + 1];
            modulus.CopyTo(positive, 1);
            modulus = positive;
        }

        WriteField(stream, modulus);
        return "ssh-rsa " + Convert.ToBase64String(stream.ToArray());
    }

    private static void WriteField(Stream stream, byte[] content)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, content.Length);
        stream.Write(length);
        stream.Write(content);
    }
}
