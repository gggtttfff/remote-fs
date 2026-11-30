using Timer = System.Threading.Timer;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using RemoteFs.Common;
using RemoteFs.Config;

namespace RemoteFs.Agent;

/// <summary>
/// 按主机复用备用端口连接，同一连接的请求串行执行。
/// 活跃请求持有条目租约，配置失效或停机只退役，最后一个请求结束后才关闭。
/// </summary>
internal static class AgentConnectionPool
{
    private static readonly object LifecycleGate = new();
    private static Pool? _current;
    private static bool _shutdown;

    static AgentConnectionPool()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
    }

    /// <summary>服务持有注册期间主动回收空闲连接；最后一个服务退出时停止定时器。</summary>
    public static IDisposable Use(AppConfig config)
    {
        lock (LifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_shutdown, typeof(AgentConnectionPool));
            var pool = _current ??= new Pool(config);
            pool.Configure(config);
            pool.Owners++;
            return new Registration(pool);
        }
    }

    public static void InvalidateAll()
    {
        Pool? pool;
        lock (LifecycleGate)
        {
            pool = _current;
        }
        pool?.InvalidateAll();
    }

    public static (bool Ok, string Text) Send(HostProfile profile, string toolName, JsonObject arguments)
    {
        var (json, timeout) = PrepareRequest(profile, toolName, arguments);
        Pool pool;
        PooledAgent pooled;
        lock (LifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_shutdown, typeof(AgentConnectionPool));
            pool = _current ??= new Pool(new AppConfig());
            pooled = pool.Acquire(profile);
        }

        var success = false;
        try
        {
            lock (pooled.SyncRoot)
            {
                try
                {
                    var result = SendOnce(profile, pooled, json, timeout);
                    success = true;
                    return result;
                }
                catch (AgentRequestExecutedException first)
                {
                    AuditLogger.Warn($"主机 {profile.Name} 的备用端口请求发出后未收到响应，不自动重发 {pooled.Key}: {first.Message}");
                    throw new IOException(
                        $"已向备用端口 {profile.AgentPort} 发出 {toolName}，但没收到响应。"
                        + "为避免重复执行没有自动重发，请先确认服务器上的结果再决定是否重试。", first);
                }
                catch (Exception first)
                {
                    // 只有尚未完整发送的请求才沿用原有重连一次策略。
                    AuditLogger.Info($"主机 {profile.Name} 的备用连接不可用，重新连接 {pooled.Key}: {first.Message}");
                    pooled.ResetConnection();
                    var result = SendOnce(profile, pooled, json, timeout);
                    success = true;
                    return result;
                }
            }
        }
        finally
        {
            pool.Release(pooled, success);
        }
    }

    internal static (string Json, TimeSpan Timeout) PrepareRequest(
        HostProfile profile, string toolName, JsonObject arguments)
    {
        var forwardedArguments = (JsonObject)arguments.DeepClone();
        var timeoutMilliseconds = Math.Max(profile.CommandTimeoutMilliseconds, 30_000);
        if (toolName == "remote_exec"
            && !(forwardedArguments["background"] is JsonValue backgroundValue
                && backgroundValue.TryGetValue<bool>(out var background) && background))
        {
            // 1.1 下发与 SSH 路径一致的执行期限，缺省值不能丢失主机配置。
            var requestedMilliseconds = forwardedArguments["timeout"] is JsonValue timeoutValue
                && timeoutValue.TryGetValue<int>(out var timeoutNumber)
                    ? timeoutNumber : profile.CommandTimeoutMilliseconds;
            var executionMilliseconds = Math.Clamp(requestedMilliseconds, 1_000, 3_600_000);
            forwardedArguments["timeout"] = executionMilliseconds;
            // 1.2 为进程清理预留 5 秒，回包期限与服务端保持一致。
            timeoutMilliseconds = Math.Max(timeoutMilliseconds,
                executionMilliseconds + 5_000 + AgentListener.ResponseWriteTimeoutMilliseconds);
        }
        var request = new JsonObject
        {
            ["tool"] = toolName,
            ["arguments"] = forwardedArguments
        };
        return (request.ToJsonString(), TimeSpan.FromMilliseconds(timeoutMilliseconds));
    }

    private static (bool Ok, string Text) SendOnce(
        HostProfile profile, PooledAgent pooled, string json, TimeSpan timeout)
    {
        EnsureConnected(profile, pooled);
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            AgentFrame.WriteAsync(pooled.Stream!, json, cancellation.Token).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            pooled.ResetConnection();
            throw;
        }

        try
        {
            // 1.1 请求发送耗时不占用服务端执行、清理和回包的预算。
            cancellation.CancelAfter(timeout);
            var responseJson = AgentFrame.ReadAsync(pooled.Stream!, cancellation.Token).GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new IOException("备用端口没有返回结果");
            }
            var response = JsonNode.Parse(responseJson) as JsonObject
                ?? throw new InvalidOperationException("备用端口返回的不是 JSON 对象");
            return (response["ok"]?.GetValue<bool>() ?? false, response["text"]?.GetValue<string>() ?? string.Empty);
        }
        catch (Exception exception)
        {
            pooled.ResetConnection();
            throw new AgentRequestExecutedException("读取响应失败", exception);
        }
    }

    private static void EnsureConnected(HostProfile profile, PooledAgent pooled)
    {
        if (IsAlive(pooled))
        {
            AuditLogger.Debug($"复用主机 {profile.Name} 的备用连接 {profile.Host}:{profile.AgentPort}");
            return;
        }
        pooled.ResetConnection();
        var client = new TcpClient { NoDelay = true };
        using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            client.ConnectAsync(profile.Host, profile.AgentPort, connect.Token).GetAwaiter().GetResult();
            var stream = client.GetStream();
            AgentHandshake.AuthenticateAsClient(
                stream, nonce => AgentSshIdentity.Sign(profile, nonce), connect.Token);
            pooled.Client = client;
            pooled.Stream = stream;
            AuditLogger.Info($"建立主机 {profile.Name} 的备用连接 {profile.Host}:{profile.AgentPort}");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static bool IsAlive(PooledAgent pooled)
    {
        if (pooled.Stream is null || pooled.Client is not { Connected: true })
        {
            return false;
        }
        try
        {
            var socket = pooled.Client.Client;
            return !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void ReleaseOwner(Pool pool)
    {
        var dispose = false;
        lock (LifecycleGate)
        {
            if (--pool.Owners == 0)
            {
                if (ReferenceEquals(_current, pool))
                {
                    _current = null;
                }
                dispose = true;
            }
        }
        if (dispose)
        {
            pool.Dispose();
        }
    }

    private static void Shutdown()
    {
        Pool? pool;
        lock (LifecycleGate)
        {
            _shutdown = true;
            pool = _current;
            _current = null;
        }
        pool?.Dispose();
        SshRouteCache.Clear();
    }

    private sealed class Registration(Pool pool) : IDisposable
    {
        private Pool? _pool = pool;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _pool, null);
            if (owner is not null)
            {
                ReleaseOwner(owner);
            }
        }
    }

    private sealed class Pool : IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, PooledAgent> _connections = new(StringComparer.OrdinalIgnoreCase);
        private readonly Timer _cleanupTimer;
        private AppConfig _config;
        private bool _disposed;
        private int _sweeping;

        public Pool(AppConfig config)
        {
            _config = config;
            _cleanupTimer = new Timer(_ => SweepIdle(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        public int Owners { get; set; }

        public void Configure(AppConfig config)
        {
            lock (_gate)
            {
                _config = config;
            }
        }

        public PooledAgent Acquire(HostProfile profile)
        {
            var key = $"{profile.Name}@{profile.Host}:{profile.AgentPort}";
            PooledAgent? discarded = null;
            PooledAgent pooled;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_connections.TryGetValue(key, out var existing) && existing.ActiveRequests == 0
                    && (!IsAlive(existing) || Stopwatch.GetElapsedTime(existing.LastReleasedTimestamp).TotalSeconds
                        >= Math.Max(0, _config.ConnectionIdleSeconds)))
                {
                    RetireLocked(existing);
                    discarded = existing;
                }
                if (!_connections.TryGetValue(key, out pooled!))
                {
                    pooled = new PooledAgent(key, profile.Name);
                    _connections[key] = pooled;
                }
                pooled.ActiveRequests++;
            }
            discarded?.ResetConnection();
            return pooled;
        }

        public void Release(PooledAgent pooled, bool success)
        {
            var dispose = false;
            lock (_gate)
            {
                pooled.ActiveRequests--;
                pooled.LastReleasedTimestamp = Stopwatch.GetTimestamp();
                if (!success || _disposed || _config.ConnectionIdleSeconds <= 0)
                {
                    RetireLocked(pooled);
                }
                dispose = pooled.Retired && pooled.ActiveRequests == 0;
            }
            if (dispose)
            {
                pooled.ResetConnection();
            }
        }

        public void InvalidateAll()
        {
            List<PooledAgent>? discarded;
            lock (_gate)
            {
                discarded = RetireAllLocked();
            }
            DisposeEntries(discarded);
        }

        private void RetireLocked(PooledAgent pooled)
        {
            pooled.Retired = true;
            if (_connections.TryGetValue(pooled.Key, out var current) && ReferenceEquals(current, pooled))
            {
                _connections.Remove(pooled.Key);
            }
        }

        private List<PooledAgent>? RetireAllLocked()
        {
            List<PooledAgent>? discarded = null;
            foreach (var pooled in _connections.Values)
            {
                pooled.Retired = true;
                if (pooled.ActiveRequests == 0)
                {
                    (discarded ??= new List<PooledAgent>()).Add(pooled);
                }
                AuditLogger.Debug($"已退役主机 {pooled.HostName} 的备用连接 {pooled.Key}");
            }
            _connections.Clear();
            return discarded;
        }

        private void SweepIdle()
        {
            if (Interlocked.Exchange(ref _sweeping, 1) != 0)
            {
                return;
            }
            try
            {
                List<PooledAgent>? discarded = null;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    foreach (var pooled in _connections.Values)
                    {
                        if (pooled.ActiveRequests == 0 && (!IsAlive(pooled)
                            || Stopwatch.GetElapsedTime(pooled.LastReleasedTimestamp).TotalSeconds
                                >= Math.Max(0, _config.ConnectionIdleSeconds)))
                        {
                            (discarded ??= new List<PooledAgent>()).Add(pooled);
                        }
                    }
                    if (discarded is not null)
                    {
                        foreach (var pooled in discarded)
                        {
                            RetireLocked(pooled);
                        }
                    }
                }
                DisposeEntries(discarded);
                SshRouteCache.PruneExpired();
            }
            finally
            {
                Volatile.Write(ref _sweeping, 0);
            }
        }

        private static void DisposeEntries(List<PooledAgent>? entries)
        {
            if (entries is null)
            {
                return;
            }
            foreach (var pooled in entries)
            {
                pooled.ResetConnection();
            }
        }

        public void Dispose()
        {
            List<PooledAgent>? discarded;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                discarded = RetireAllLocked();
            }
            _cleanupTimer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            DisposeEntries(discarded);
        }
    }

    private sealed class AgentRequestExecutedException(string message, Exception inner) : Exception(message, inner)
    {
    }

    private sealed class PooledAgent(string key, string hostName)
    {
        public object SyncRoot { get; } = new();
        public string Key { get; } = key;
        public string HostName { get; } = hostName;
        public TcpClient? Client { get; set; }
        public NetworkStream? Stream { get; set; }
        public int ActiveRequests { get; set; }
        public bool Retired { get; set; }
        public long LastReleasedTimestamp { get; set; } = Stopwatch.GetTimestamp();

        public void ResetConnection()
        {
            try
            {
                Stream?.Dispose();
            }
            catch (Exception exception)
            {
                AuditLogger.Warn($"释放主机 {HostName} 的备用连接流失败: {exception.Message}");
            }
            try
            {
                Client?.Dispose();
            }
            catch (Exception exception)
            {
                AuditLogger.Warn($"释放主机 {HostName} 的备用连接失败: {exception.Message}");
            }
            Stream = null;
            Client = null;
        }
    }
}
