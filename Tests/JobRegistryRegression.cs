using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using RemoteFs.Config;
using RemoteFs.Services;
using RemoteFs.Ssh;

namespace RemoteFs.RegressionTests;

internal static class JobRegistryRegression
{
    public static async Task RunAsync()
    {
        var portText = Environment.GetEnvironmentVariable("REMOTE_FS_TEST_SSH_PORT");
        var key = Environment.GetEnvironmentVariable("REMOTE_FS_TEST_SSH_KEY");
        var username = Environment.GetEnvironmentVariable("REMOTE_FS_TEST_SSH_USER");
        if (!int.TryParse(portText, out var port) || port is <= 0 or > 65535
            || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(username))
        {
            Console.WriteLine("SKIP job-registry: temporary loopback SSH fixture is not configured");
            return;
        }

        var configuration = new AppConfig
        {
            KillJobsOnExit = true,
            JobMaxCount = int.MaxValue,
            JobRetentionDays = 36_500,
            ConnectionTimeoutMilliseconds = 3_000,
            SftpOperationTimeoutMilliseconds = 3_000
        };
        var profile = new HostProfile
        {
            Name = "job-registry-" + Guid.NewGuid().ToString("N"),
            Host = "127.0.0.1",
            Port = port,
            Username = username,
            Auth = AuthMethod.Key,
            PrivateKeyPath = key,
            StrictHostKeyChecking = false
        };
        var factory = new SshConnectionFactory(configuration);
        using var sftpPool = new SftpConnectionPool(factory, configuration);
        using var sshPool = new SshConnectionPool(factory, configuration);
        using var manager = new RemoteJobManager(configuration, sftpPool, sshPool);

        for (var index = 0; index < 4; index++)
        {
            var completed = CompleteJob(manager, profile);
            AssertCollected(completed.Reference, "completed foreground handle remains retained");
            var historical = manager.FindJob(profile, completed.JobId)
                ?? throw new InvalidOperationException("completed job can no longer be found remotely");
            if (manager.GetStatus(profile, historical).State != RemoteJobState.Completed)
                throw new InvalidOperationException("historical completed job lost its status");
        }
        Console.WriteLine("PASS completed jobs release handles without losing remote history");

        var credentials = CompleteWithTransientProfile(manager, profile, sftpPool, sshPool);
        AssertCollected(credentials, "completed job retains its transient credential profile");
        Console.WriteLine("PASS completed jobs release transient credential profiles");
        var background = StartUnobservedJob(manager, profile);
        var deadline = Stopwatch.StartNew();
        while (background.Reference.IsAlive && deadline.Elapsed < TimeSpan.FromSeconds(12))
        {
            Collect();
            await Task.Delay(100);
        }
        AssertCollected(background.Reference, "unobserved completed background handle remains retained");
        var backgroundHistory = manager.FindJob(profile, background.JobId)
            ?? throw new InvalidOperationException("swept background history disappeared");
        if (manager.GetStatus(profile, backgroundHistory).State != RemoteJobState.Completed)
            throw new InvalidOperationException("swept background job was not completed");
        Console.WriteLine("PASS unobserved background completion is reclaimed automatically");

        var active = manager.StartJob(profile, "sleep 60", 90, "utf-8");
        int processGroupId;
        using (var lease = sftpPool.Acquire(profile))
        {
            processGroupId = int.Parse(lease.Client.ReadAllText(active.RemoteDirectory + "/pid").Trim());
            // An exit marker must not hide a live process group from shutdown cleanup.
            lease.Client.WriteAllText(active.RemoteDirectory + "/exit", "0\n");
        }
        manager.GetStatus(profile, active);
        using (var lease = sshPool.Acquire(profile, out _))
        using (var command = lease.Client.CreateCommand(
            $"kill -KILL {processGroupId}; i=0; while [ -e /proc/{processGroupId}/stat ] && [ $i -lt 20 ]; "
                + "do i=$((i+1)); sleep 0.05; done"))
        {
            command.CommandTimeout = TimeSpan.FromSeconds(3);
            command.Execute();
        }
        manager.KillAllStarted();
        using (var lease = sshPool.Acquire(profile, out _))
        using (var command = lease.Client.CreateCommand(
            $"ps -eo pgid=,stat= | awk '$1 == {processGroupId} && $2 !~ /^[ZX]/ {{ live=1 }} END {{ print live+0 }}'"))
        {
            command.CommandTimeout = TimeSpan.FromSeconds(3);
            if (command.Execute().Trim() != "0")
                throw new InvalidOperationException("shutdown ignored a live group with an exit marker");
        }
        Console.WriteLine("PASS exit markers do not bypass live-group shutdown cleanup");

        var waiting = await StartForegroundWaitAsync(manager, profile);
        await Task.Run(manager.KillAllStarted).WaitAsync(TimeSpan.FromSeconds(5));
        await waiting.Waiter.WaitAsync(TimeSpan.FromSeconds(3));
        AssertGroupStopped(profile, waiting.Handle, sftpPool, sshPool);
        Console.WriteLine("PASS shutdown interrupts an in-flight long foreground wait");
        await AssertRepeatedShutdownDoesNotBlockAsync(configuration, profile, sftpPool, sshPool);

        using var stalledMaintenance = await AssertMaintenanceIsolationAsync(
            manager, profile, background.JobId, sftpPool, sshPool);
        var waitingForDispose = await StartForegroundWaitAsync(manager, profile);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(manager.Dispose)))
            .WaitAsync(TimeSpan.FromSeconds(6));
        await waitingForDispose.Waiter.WaitAsync(TimeSpan.FromSeconds(3));
        AssertGroupStopped(profile, waitingForDispose.Handle, sftpPool, sshPool);
        try
        {
            manager.StartJob(profile, "true", 10, "utf-8");
            throw new InvalidOperationException("disposed manager accepted a new job");
        }
        catch (ObjectDisposedException)
        {
        }
        Console.WriteLine("PASS concurrent disposal stops maintenance and rejects new jobs");
    }

    private static async Task AssertRepeatedShutdownDoesNotBlockAsync(
        AppConfig configuration, HostProfile template, SftpConnectionPool sftpPool, SshConnectionPool sshPool)
    {
        using var manager = new RemoteJobManager(configuration, sftpPool, sshPool);
        var profile = new HostProfile
        {
            Name = template.Name + "-repeated-shutdown",
            Host = template.Host,
            Port = template.Port,
            Username = template.Username,
            Auth = template.Auth,
            PrivateKeyPath = template.PrivateKeyPath,
            StrictHostKeyChecking = false
        };
        var handle = manager.StartJob(profile, "sleep 60", 90, "utf-8");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        TcpClient? stalledHandshake = null;
        Task? firstCleanup = null;
        try
        {
            profile.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            sftpPool.Invalidate(profile.Name);
            sshPool.Invalidate(profile.Name);
            firstCleanup = Task.Run(manager.KillAllStarted);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            stalledHandshake = await listener.AcceptTcpClientAsync(deadline.Token);
            if (firstCleanup.IsCompleted)
                throw new InvalidOperationException("first shutdown cleanup was not held in a handshake");
            await Task.Run(manager.KillAllStarted).WaitAsync(TimeSpan.FromSeconds(1));
            Console.WriteLine("PASS repeated shutdown cleanup does not wait for an in-flight handshake");
        }
        finally
        {
            stalledHandshake?.Dispose();
            listener.Stop();
            profile.Port = template.Port;
            if (firstCleanup is not null)
                await firstCleanup.WaitAsync(TimeSpan.FromSeconds(4));
            var cleanup = manager.Kill(profile, handle, force: true);
            if (!cleanup.Success)
                throw new InvalidOperationException("explicit shutdown fixture cleanup failed: " + cleanup.Message);
            AssertGroupStopped(profile, handle, sftpPool, sshPool);
        }
    }

    private static void AssertGroupStopped(
        HostProfile profile, RemoteJobHandle handle, SftpConnectionPool sftpPool, SshConnectionPool sshPool)
    {
        int processGroupId;
        using (var lease = sftpPool.Acquire(profile))
        {
            processGroupId = int.Parse(lease.Client.ReadAllText(handle.RemoteDirectory + "/pid").Trim());
        }
        using var ssh = sshPool.Acquire(profile, out _);
        using var command = ssh.Client.CreateCommand(
            $"ps -eo pgid=,stat= | awk '$1 == {processGroupId} && $2 !~ /^[ZX]/ {{ live=1 }} END {{ print live+0 }}'");
        command.CommandTimeout = TimeSpan.FromSeconds(3);
        if (command.Execute().Trim() != "0")
            throw new InvalidOperationException("shutdown returned while the foreground process group was still alive");
    }

    private static async Task<(Task Waiter, RemoteJobHandle Handle)> StartForegroundWaitAsync(
        RemoteJobManager manager, HostProfile profile)
    {
        var handle = manager.StartJob(profile, "printf waiting; sleep 60", 90, "utf-8");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiter = Task.Run(() =>
        {
            entered.SetResult();
            try
            {
                manager.WaitForCompletion(profile, handle, 60_000);
            }
            catch (OperationCanceledException)
            {
                // Explicit shutdown cancels the wait independently of the remote exit file.
            }
        });
        await entered.Task;
        await Task.Delay(100);
        return (waiter, handle);
    }

    private static async Task<TcpClient> AssertMaintenanceIsolationAsync(
        RemoteJobManager manager, HostProfile template, string historicalJobId,
        SftpConnectionPool sftpPool, SshConnectionPool sshPool)
    {
        var profile = new HostProfile
        {
            Name = template.Name + "-stalled-maintenance",
            Host = template.Host,
            Port = template.Port,
            Username = template.Username,
            Auth = template.Auth,
            PrivateKeyPath = template.PrivateKeyPath,
            StrictHostKeyChecking = false
        };
        manager.StartJob(profile, "sleep 60", 90, "utf-8");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            profile.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            sftpPool.Invalidate(profile.Name);
            sshPool.Invalidate(profile.Name);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var connection = await listener.AcceptTcpClientAsync(deadline.Token);
            try
            {
                // Accepted TCP without an SSH banner leaves the maintenance handshake in flight.
                var elapsed = Stopwatch.StartNew();
                if (manager.FindJob(template, historicalJobId) is null)
                    throw new InvalidOperationException("foreground history lookup failed during maintenance");
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(2))
                    throw new InvalidOperationException("maintenance network I/O blocked a foreground query");
                Console.WriteLine("PASS stalled maintenance does not block foreground queries");
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }
        finally
        {
            profile.Port = template.Port;
            listener.Stop();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Reference, string JobId) CompleteJob(
        RemoteJobManager manager, HostProfile profile)
    {
        var handle = manager.StartJob(profile, "printf registry-foreground", 20, "utf-8");
        var result = manager.WaitForCompletion(profile, handle, 5_000);
        if (result.TimedOut || result.ExitCode != 0 || result.StandardOutput != "registry-foreground")
            throw new InvalidOperationException("foreground fixture did not complete successfully");
        return (new WeakReference(handle), handle.JobId);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Reference, string JobId) StartUnobservedJob(
        RemoteJobManager manager, HostProfile profile)
    {
        var handle = manager.StartJob(profile, "printf registry-background", 20, "utf-8");
        return (new WeakReference(handle), handle.JobId);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CompleteWithTransientProfile(
        RemoteJobManager manager, HostProfile template, SftpConnectionPool sftpPool, SshConnectionPool sshPool)
    {
        var profile = new HostProfile
        {
            Name = template.Name + "-transient",
            Host = template.Host,
            Port = template.Port,
            Username = template.Username,
            Auth = template.Auth,
            PrivateKeyPath = template.PrivateKeyPath,
            StrictHostKeyChecking = false
        };
        CompleteJob(manager, profile);
        sftpPool.Invalidate(profile.Name);
        sshPool.Invalidate(profile.Name);
        return new WeakReference(profile);
    }


    private static void AssertCollected(WeakReference reference, string message)
    {
        Collect();
        if (reference.IsAlive)
            throw new InvalidOperationException(message);
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
