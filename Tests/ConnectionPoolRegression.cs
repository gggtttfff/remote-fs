using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using RemoteFs.Agent;
using RemoteFs.Config;
using RemoteFs.Services;
using RemoteFs.Ssh;
using Renci.SshNet;

namespace RemoteFs.RegressionTests;

internal static class ConnectionPoolRegression
{
    public static async Task RunAsync()
    {
        var portText = Environment.GetEnvironmentVariable("REMOTE_FS_TEST_SSH_PORT");
        var keyPath = Environment.GetEnvironmentVariable("REMOTE_FS_TEST_SSH_KEY");
        var userName = Environment.GetEnvironmentVariable("REMOTE_FS_TEST_SSH_USER");
        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535
            || string.IsNullOrWhiteSpace(keyPath) || string.IsNullOrWhiteSpace(userName))
        {
            Console.WriteLine("SKIP connection pools: temporary sshd environment is not configured");
            return;
        }

        var profile = new HostProfile
        {
            Name = "connection-pool-regression",
            Host = "127.0.0.1",
            Port = port,
            Username = userName,
            Auth = AuthMethod.Key,
            PrivateKeyPath = keyPath,
            StrictHostKeyChecking = false
        };
        var config = new AppConfig
        {
            ConnectionIdleSeconds = 1,
            ConnectionTimeoutMilliseconds = 5_000,
            SftpOperationTimeoutMilliseconds = 5_000
        };
        TestConfigurationReload();
        await Task.WhenAll(TestSshAsync(profile, config), TestSftpAsync(profile, config));
        await TestSshCancellationAsync(profile, config);
        await TestAgentAsync(profile, config);
        Console.WriteLine("PASS connection pool generations, active leases, idle sockets and shutdown");
    }

    private static void TestConfigurationReload()
    {
        var directory = Path.Combine(Path.GetTempPath(), "remote-fs-pool-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new ConfigStore(Path.Combine(directory, "hosts.json"));
            var profile = new HostProfile
            {
                Name = "configuration-reload-regression",
                Host = "127.0.0.1",
                Port = 1,
                AgentPort = 1
            };
            store.SaveHosts([profile]);
            using var service = new RemoteFsService(new AppConfig
            {
                CacheEnabled = false,
                KillJobsOnExit = false
            }, store);
            SshRouteCache.MarkDown(profile);
            var skipped = false;
            try
            {
                SshRouteCache.ThrowIfSkipped(profile);
            }
            catch (SshUnavailableException)
            {
                skipped = true;
            }
            if (!skipped)
            {
                throw new InvalidOperationException("SSH failure did not preserve its cooldown policy");
            }
            profile.Description = "Updated configuration must discard the previous SSH cooldown";
            store.SaveHosts([profile]);
            var reloaded = service.ResolveHost(profile.Name);
            SshRouteCache.ThrowIfSkipped(reloaded);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task TestSshAsync(HostProfile profile, AppConfig config)
    {
        await using var probe = new SocketProbe(profile.Port);
        profile = ThroughSshProbe(profile, probe.Port);
        using var pool = new SshConnectionPool(new SshConnectionFactory(config), config);
        using var previous = pool.Acquire(profile, out _);
        pool.InvalidateAll();
        AssertSshWorks(previous.Client);
        using var current = pool.Acquire(profile, out _);
        previous.Client.Disconnect();
        previous.Dispose();
        AssertSshWorks(current.Client);

        await Task.Delay(2_200);
        AssertSshWorks(current.Client);
        current.Dispose();
        await WaitUntilAsync(() => !IsConnected(current.Client) && probe.ActiveConnections == 0,
            "SSH idle socket was not closed without another request");

        var pending = new[]
        {
            Task.Run(() => pool.Acquire(profile, out _)),
            Task.Run(() => pool.Acquire(profile, out _))
        };
        var leases = await Task.WhenAll(pending);
        using var first = leases[0];
        using var second = leases[1];
        if (ReferenceEquals(first.Client, second.Client))
        {
            throw new InvalidOperationException("Concurrent SSH consumers received the same leased client");
        }
        pool.Dispose();
        AssertSshWorks(first.Client);
        AssertSshWorks(second.Client);
        ExpectDisposed(() => pool.Acquire(profile, out _));
        first.Dispose();
        second.Dispose();
        await WaitUntilAsync(() => !IsConnected(first.Client) && !IsConnected(second.Client) && probe.ActiveConnections == 0,
            "Retired SSH leases kept their sockets after the final return");
    }

    private static async Task TestSftpAsync(HostProfile profile, AppConfig config)
    {
        await using var probe = new SocketProbe(profile.Port);
        profile = ThroughSshProbe(profile, probe.Port);
        using var pool = new SftpConnectionPool(new SshConnectionFactory(config), config);
        using var previous = pool.Acquire(profile);
        pool.InvalidateAll();
        AssertSftpWorks(previous.Client);
        using var current = pool.Acquire(profile);
        previous.Client.Disconnect();
        previous.Dispose();
        AssertSftpWorks(current.Client);

        await Task.Delay(2_200);
        AssertSftpWorks(current.Client);
        current.Dispose();
        await WaitUntilAsync(() => !IsConnected(current.Client) && probe.ActiveConnections == 0,
            "SFTP idle socket was not closed without another request");

        var leases = await Task.WhenAll(
            Task.Run(() => pool.Acquire(profile)), Task.Run(() => pool.Acquire(profile)));
        using var first = leases[0];
        using var second = leases[1];
        if (ReferenceEquals(first.Client, second.Client))
        {
            throw new InvalidOperationException("Concurrent SFTP consumers received the same leased client");
        }
        pool.Dispose();
        AssertSftpWorks(first.Client);
        AssertSftpWorks(second.Client);
        ExpectDisposed(() => pool.Acquire(profile));
        first.Dispose();
        second.Dispose();
        await WaitUntilAsync(() => !IsConnected(first.Client) && !IsConnected(second.Client) && probe.ActiveConnections == 0,
            "Retired SFTP leases kept their sockets after the final return");
    }

    private static HostProfile ThroughSshProbe(HostProfile profile, int port) => new()
    {
        Name = profile.Name,
        Host = "127.0.0.1",
        Port = port,
        Username = profile.Username,
        Auth = AuthMethod.Key,
        PrivateKeyPath = profile.PrivateKeyPath,
        StrictHostKeyChecking = false
    };

    private static async Task TestAgentAsync(HostProfile profile, AppConfig config)
    {
        var publicKeyPath = profile.PrivateKeyPath + ".pub";
        if (!File.Exists(publicKeyPath))
        {
            Console.WriteLine("SKIP Agent connection pool: temporary public key file is unavailable");
            return;
        }

        var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var agentPort = ((IPEndPoint)portReservation.LocalEndpoint).Port;
        portReservation.Stop();
        config.AgentAuthorizedKeysPath = publicKeyPath;
        config.AgentAllowedRoots = [Path.GetTempPath()];
        config.RemoteExecPolicy = RemoteExecPolicy.Allow;
        using var cancellation = new CancellationTokenSource();
        var listener = AgentListener.RunAsync(config, agentPort, cancellation.Token);
        await using var probe = new SocketProbe(agentPort);
        profile.AgentPort = probe.Port;
        using var registration = AgentConnectionPool.Use(config);
        try
        {
            await WaitUntilAsync(() => CanConnect(agentPort), "Temporary Agent listener did not start");
            await SendStatAsync(profile);
            await WaitUntilAsync(() => probe.ActiveConnections == 0,
                "Agent idle socket was not closed without another request");
            var firstAccepted = probe.AcceptedConnections;
            if (OperatingSystem.IsLinux())
            {
                var active = Task.Run(() => AgentConnectionPool.Send(profile, "remote_exec", new JsonObject
                {
                    ["command"] = "sleep 2.2; printf agent-pool-ok",
                    ["timeout"] = 5_000
                }));
                await WaitUntilAsync(() => probe.ActiveConnections == 1, "Active Agent request did not connect");
                AgentConnectionPool.InvalidateAll();
                await SendStatAsync(profile);
                var completed = await active.WaitAsync(TimeSpan.FromSeconds(5));
                if (!completed.Ok || !completed.Text.Contains("agent-pool-ok", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Invalidation interrupted an active Agent lease: " + completed.Text);
                }
            }
            else
            {
                await SendStatAsync(profile);
            }
            await SendStatAsync(profile);
            if (probe.AcceptedConnections <= firstAccepted)
            {
                throw new InvalidOperationException("Agent did not create a fresh socket after idle retirement");
            }
            registration.Dispose();
            await WaitUntilAsync(() => probe.ActiveConnections == 0,
                "Agent service shutdown retained an authenticated socket");
        }
        finally
        {
            registration.Dispose();
            cancellation.Cancel();
            await listener.WaitAsync(TimeSpan.FromSeconds(5));
            profile.AgentPort = 0;
        }
    }

    private static async Task SendStatAsync(HostProfile profile)
    {
        var result = await Task.Run(() => AgentConnectionPool.Send(profile, "remote_stat",
            new JsonObject { ["path"] = Path.GetTempPath() }));
        if (!result.Ok)
        {
            throw new InvalidOperationException("Temporary Agent request failed: " + result.Text);
        }
    }

    private static bool CanConnect(int port)
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync(IPAddress.Loopback, port).Wait(TimeSpan.FromMilliseconds(100));
        }
        catch (Exception exception) when (exception is SocketException or AggregateException)
        {
            return false;
        }
    }

    private static bool IsConnected(BaseClient client)
    {
        try
        {
            return client.IsConnected;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private static void AssertSshWorks(SshClient client)
    {
        using var command = client.CreateCommand("printf pool-ok");
        command.CommandTimeout = TimeSpan.FromSeconds(3);
        if (command.Execute() != "pool-ok" || command.ExitStatus != 0)
        {
            throw new InvalidOperationException("An active SSH lease lost its connection");
        }
    }

    private static void AssertSftpWorks(SftpClient client)
    {
        if (!client.Exists("."))
        {
            throw new InvalidOperationException("An active SFTP lease lost its connection");
        }
    }

    private static void ExpectDisposed(Action acquire)
    {
        try
        {
            acquire();
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        throw new InvalidOperationException("Disposed connection pool accepted another acquisition");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string failure)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }
            await Task.Delay(50);
        }
        throw new InvalidOperationException(failure);
    }

    private static async Task TestSshCancellationAsync(HostProfile profile, AppConfig config)
    {
        var stalledServer = new TcpListener(IPAddress.Loopback, 0);
        using var pool = new SshConnectionPool(new SshConnectionFactory(config), config);
        using var cancellation = new CancellationTokenSource();
        try
        {
            stalledServer.Start();
            var port = ((IPEndPoint)stalledServer.LocalEndpoint).Port;
            var stalledProfile = ThroughSshProbe(profile, port);
            var acquisition = Task.Run(() => pool.Acquire(stalledProfile, out _, cancellation.Token));
            using var accepted = await stalledServer.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(3));
            // 对端故意不发送 SSH banner；取消必须中断握手，而不是等待全局连接超时。
            cancellation.Cancel();
            try
            {
                using var unexpected = await acquisition.WaitAsync(TimeSpan.FromSeconds(3));
                throw new InvalidOperationException("Canceled SSH handshake unexpectedly returned a lease");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            var buffer = new byte[256];
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                while (await accepted.GetStream().ReadAsync(buffer, deadline.Token) != 0)
                {
                }
            }
            catch (IOException exception) when (exception.InnerException is SocketException
                { SocketErrorCode: SocketError.ConnectionReset })
            {
            }
        }
        finally
        {
            cancellation.Cancel();
            stalledServer.Stop();
        }

        using var available = pool.Acquire(profile, out _);
        available.Dispose();
        using var alreadyCanceled = new CancellationTokenSource();
        alreadyCanceled.Cancel();
        try
        {
            using var unexpected = pool.Acquire(profile, out _, alreadyCanceled.Token);
            throw new InvalidOperationException("Already canceled acquisition borrowed an idle SSH connection");
        }
        catch (OperationCanceledException) when (alreadyCanceled.IsCancellationRequested)
        {
        }
        using var afterCancellation = pool.Acquire(profile, out _);
        AssertSshWorks(afterCancellation.Client);
    }

    /// <summary>透明转发到真实 sshd/AgentListener，仅在传输边界观察 EOF，不读取池内部状态。</summary>
    private sealed class SocketProbe : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cancellation = new();
        private readonly ConcurrentDictionary<TcpClient, TcpClient> _connections = new();
        private readonly List<Task> _relays = new();
        private readonly int _destinationPort;
        private readonly Task _acceptLoop;
        private int _acceptedConnections;

        public SocketProbe(int destinationPort)
        {
            _destinationPort = destinationPort;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = AcceptAsync();
        }

        public int Port { get; }
        public int ActiveConnections => _connections.Count;
        public int AcceptedConnections => Volatile.Read(ref _acceptedConnections);

        private async Task AcceptAsync()
        {
            try
            {
                while (!_cancellation.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cancellation.Token);
                    _relays.Add(RelayAsync(client));
                }
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
            }
        }

        private async Task RelayAsync(TcpClient client)
        {
            using (client)
            using (var upstream = new TcpClient())
            {
                _connections[client] = upstream;
                Interlocked.Increment(ref _acceptedConnections);
                try
                {
                    await upstream.ConnectAsync(IPAddress.Loopback, _destinationPort, _cancellation.Token);
                    var upload = client.GetStream().CopyToAsync(upstream.GetStream(), _cancellation.Token);
                    var download = upstream.GetStream().CopyToAsync(client.GetStream(), _cancellation.Token);
                    await Task.WhenAny(upload, download);
                    client.Close();
                    upstream.Close();
                    await Task.WhenAll(upload, download);
                }
                catch (Exception exception) when (exception is IOException or SocketException
                    or OperationCanceledException or ObjectDisposedException)
                {
                }
                finally
                {
                    _connections.TryRemove(client, out _);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cancellation.CancelAsync();
            await _acceptLoop;
            _listener.Stop();
            foreach (var connection in _connections)
            {
                connection.Key.Dispose();
                connection.Value.Dispose();
            }
            await Task.WhenAll(_relays);
            _cancellation.Dispose();
        }
    }
}
