using System.Diagnostics;
using System.Text.Json.Nodes;
using RemoteFs.Agent;
using RemoteFs.Common;
using RemoteFs.Config;
using RemoteFs.Services;
using RemoteFs.Ssh;

namespace RemoteFs.RegressionTests;

internal static class JobLifecycleFixRegression
{
    public static async Task RunAsync()
    {
        var directories = new List<string>();
        try
        {
            CheckAgentStateReasons(directories);
            if (!OperatingSystem.IsLinux())
            {
                Console.WriteLine("SKIP job-fixes process groups and loopback SSH require Linux");
                return;
            }
            var python = new[] { "/usr/bin/python3", "/bin/python3" }.FirstOrDefault(File.Exists);
            if (python is null)
            {
                Console.WriteLine("SKIP job-fixes controlled zombie fixture requires python3");
                return;
            }

            await CheckZombieKillCommandAsync(python, NewDirectory(directories));
            await CheckZombieWatchdogAsync(python, NewDirectory(directories));
            var manuallyKilled = NewDirectory(directories);
            await CheckAgentZombieKillAsync(python, manuallyKilled);
            var completed = NewDirectory(directories);
            await CheckScriptResultAsync(completed, timedOut: false);
            var timedOut = NewDirectory(directories);
            await CheckScriptResultAsync(timedOut, timedOut: true);
            await CheckSshManagerAsync(python, directories, completed, timedOut, manuallyKilled);
        }
        finally
        {
            foreach (var directory in directories)
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static string NewDirectory(List<string> directories)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".remote-fs", "jobs", "job-fixes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        directories.Add(directory);
        return directory;
    }

    private static AgentToolExecutor CreateExecutor() => new(new AppConfig
    {
        AgentAllowedRoots = ["/"],
        RemoteExecPolicy = RemoteExecPolicy.Allow,
        MaxOutputCharacters = 4_096,
        DefaultEncoding = "utf-8"
    });

    private static (bool Ok, string Text) Request(AgentToolExecutor executor, string tool, string directory,
        bool force = false) => executor.Execute(tool, JsonNode.Parse(new JsonObject
        {
            ["jobId"] = Path.GetFileName(directory),
            ["force"] = force
        }.ToJsonString())!.AsObject());

    private static void CheckAgentStateReasons(List<string> directories)
    {
        using var executor = CreateExecutor();
        foreach (var (marker, exitCode, expected) in new[]
        {
            ("", "7", "已结束"), ("timeout", "124", "已超时终止"), ("terminated", "137", "已手动终止")
        })
        {
            var directory = NewDirectory(directories);
            File.WriteAllText(Path.Combine(directory, "exit"), exitCode);
            if (marker.Length > 0)
            {
                File.WriteAllText(Path.Combine(directory, marker), "1");
            }
            var status = Request(executor, "remote_job_status", directory);
            Require(status.Ok && status.Text.Contains($"状态: {expected}（退出码 {exitCode}）", StringComparison.Ordinal),
                "Agent status must retain the termination reason and exit code");
            var listed = executor.Execute("remote_job_list", new JsonObject { ["limit"] = 200 });
            Require(listed.Ok && listed.Text.Contains($"{Path.GetFileName(directory)}  {expected}（退出码 {exitCode}）", StringComparison.Ordinal),
                "Agent list must retain the termination reason and exit code");
        }
        Console.WriteLine("PASS job-fixes Agent completion/timeout/manual state with exit codes");
    }

    private static async Task CheckZombieKillCommandAsync(string python, string directory)
    {
        await using var fixture = await ZombieFixture.StartAsync(python, directory);
        await fixture.MakeZombieAsync();
        var wrongStart = (ulong.Parse(fixture.StartTime) + 1).ToString();
        var refused = await RunShellAsync(RemoteJobScripts.BuildKillCommand(fixture.ProcessId, wrongStart, force: true));
        Require(refused.ExitCode != 0 && !refused.Output.Contains("killed", StringComparison.Ordinal)
            && IsLive(fixture.ChildId), "recorded starttime mismatch must not signal the real process group");
        var killed = await RunShellAsync(RemoteJobScripts.BuildKillCommand(fixture.ProcessId, fixture.StartTime, force: true));
        Require(killed.ExitCode == 0, "zombie leader with matching identity must allow group KILL: " + killed.Error);
        await UntilAsync(() => !IsLive(fixture.ChildId), "group KILL left the zombie leader's live descendant");
        Require(ReadStat(fixture.ProcessId)?.State == 'Z', "controlled parent must retain the zombie until fixture cleanup");
        Console.WriteLine("PASS job-fixes shell zombie leader cleanup and starttime reuse guard");
    }

    private static async Task CheckZombieWatchdogAsync(string python, string directory)
    {
        await using var fixture = await ZombieFixture.StartAsync(python, directory);
        await fixture.MakeZombieAsync();
        await RunWatchdogAsync(directory);
        Require(File.ReadAllText(Path.Combine(directory, "exit")).Trim() == "137",
            "dead leader watchdog must record abnormal exit 137");
        await UntilAsync(() => !IsLive(fixture.ChildId), "watchdog published exit without clearing the zombie leader's group");
        Console.WriteLine("PASS job-fixes watchdog cleans live descendants of a zombie leader");
    }

    private static async Task CheckAgentZombieKillAsync(string python, string directory)
    {
        await using var fixture = await ZombieFixture.StartAsync(python, directory);
        await fixture.MakeZombieAsync();
        using var executor = CreateExecutor();
        File.WriteAllText(Path.Combine(directory, "starttime"), (ulong.Parse(fixture.StartTime) + 1).ToString());
        var refused = Request(executor, "remote_job_kill", directory, force: true);
        Require(refused.Ok && refused.Text.Contains("未发送信号", StringComparison.Ordinal) && IsLive(fixture.ChildId),
            "Agent starttime mismatch must leave the real group alive");
        File.WriteAllText(Path.Combine(directory, "starttime"), fixture.StartTime);
        var killed = Request(executor, "remote_job_kill", directory, force: true);
        Require(killed.Ok && killed.Text.Contains("已终止任务", StringComparison.Ordinal),
            "Agent must signal descendants while their matching group leader is a zombie");
        await UntilAsync(() => !IsLive(fixture.ChildId), "Agent KILL left the zombie leader's descendant alive");
        await RunWatchdogAsync(directory);
        var status = Request(executor, "remote_job_status", directory);
        Require(File.Exists(Path.Combine(directory, "terminated")) && status.Ok
            && status.Text.Contains("已手动终止（退出码 137）", StringComparison.Ordinal),
            "Agent manual termination marker must survive the watchdog exit file");
        Console.WriteLine("PASS job-fixes Agent zombie cleanup and manual termination reason");
    }

    private static async Task CheckScriptResultAsync(string directory, bool timedOut)
    {
        var childPath = Path.Combine(directory, "child");
        File.WriteAllText(Path.Combine(directory, "cmd"),
            "sleep 30 & echo $! > " + ShellQuoting.Quote(childPath) + (timedOut ? "; wait\n" : "; exit 7\n"));
        File.WriteAllText(Path.Combine(directory, "run.sh"), RemoteJobScripts.BuildRunScript(directory, "/bin/sh", true));
        File.WriteAllText(Path.Combine(directory, "watchdog.sh"), RemoteJobScripts.BuildWatchdogScript(directory, timedOut ? 2 : 30));
        try
        {
            var launch = await RunShellAsync(RemoteJobScripts.BuildLaunchCommand(directory, true));
            Require(launch.ExitCode == 0, "job launch failed: " + launch.Error);
            await UntilAsync(() => File.Exists(Path.Combine(directory, "exit")), "job watchdog did not publish exit");
            Require(File.Exists(childPath), "job command did not start its descendant");
            var expected = timedOut ? "124" : "7";
            Require(File.ReadAllText(Path.Combine(directory, "exit")).Trim() == expected,
                "watchdog changed the command/TTL exit code");
            Require(File.Exists(Path.Combine(directory, "timeout")) == timedOut
                && !File.Exists(Path.Combine(directory, "terminated")), "ordinary completion must not acquire a termination reason");
            await UntilAsync(() => !IsLive(int.Parse(File.ReadAllText(childPath).Trim())), "watchdog left command descendants alive");
            Console.WriteLine("PASS job-fixes actual watchdog " + (timedOut ? "TTL" : "ordinary completion"));
        }
        finally
        {
            var pidPath = Path.Combine(directory, "pid");
            var startPath = Path.Combine(directory, "starttime");
            if (File.Exists(pidPath) && File.Exists(startPath))
            {
                await RunShellAsync(RemoteJobScripts.BuildKillCommand(int.Parse(File.ReadAllText(pidPath).Trim()),
                    File.ReadAllText(startPath).Trim(), force: true));
            }
        }
    }

    private static async Task RunWatchdogAsync(string directory)
    {
        var script = RemoteJobScripts.BuildWatchdogScript(directory, 30);
        var result = await RunShellAsync(ProcessGroupLauncher.BuildExecCommand(
            "/bin/sh -c " + ShellQuoting.Quote(script)));
        Require(result.ExitCode == 0 && File.Exists(Path.Combine(directory, "exit")),
            "watchdog did not complete group cleanup: " + result.Error);
    }

    private static async Task CheckSshManagerAsync(string python, List<string> directories,
        string completed, string timedOut, string manuallyKilled)
    {
        var portText = Environment.GetEnvironmentVariable("REMOTE_FS_TEST_SSH_PORT");
        var privateKey = Environment.GetEnvironmentVariable("REMOTE_FS_TEST_SSH_KEY");
        var username = Environment.GetEnvironmentVariable("REMOTE_FS_TEST_SSH_USER");
        if (!int.TryParse(portText, out var port) || port is <= 0 or > 65535
            || string.IsNullOrWhiteSpace(privateKey) || string.IsNullOrWhiteSpace(username))
        {
            Console.WriteLine("SKIP job-fixes SSH manager: loopback REMOTE_FS_TEST_SSH_* fixture is not configured");
            return;
        }
        var configuration = new AppConfig { KillJobsOnExit = false, ConnectionTimeoutMilliseconds = 3_000 };
        var profile = new HostProfile
        {
            Name = "job-fixes-" + Guid.NewGuid().ToString("N"), Host = "127.0.0.1", Port = port,
            Username = username, Auth = AuthMethod.Key, PrivateKeyPath = privateKey, StrictHostKeyChecking = false
        };
        var factory = new SshConnectionFactory(configuration);
        using var sftpPool = new SftpConnectionPool(factory, configuration);
        using var sshPool = new SshConnectionPool(factory, configuration);
        using var manager = new RemoteJobManager(configuration, sftpPool, sshPool);
        foreach (var (directory, state, exitCode) in new[]
        {
            (completed, RemoteJobState.Completed, 7), (timedOut, RemoteJobState.TimedOut, 124),
            (manuallyKilled, RemoteJobState.Terminated, 137)
        })
        {
            var info = manager.GetStatus(profile, Handle(profile, directory));
            Require(info.State == state && info.ExitCode == exitCode,
                $"SSH status lost reason/exit: expected {state}/{exitCode}, got {info.State}/{info.ExitCode}");
        }

        var zombieDirectory = NewDirectory(directories);
        await using var fixture = await ZombieFixture.StartAsync(python, zombieDirectory);
        await fixture.MakeZombieAsync();
        var handle = Handle(profile, zombieDirectory);
        Require(manager.GetStatus(profile, handle).State == RemoteJobState.Running,
            "SSH task must remain active while a zombie leader has a live same-session descendant");
        File.WriteAllText(Path.Combine(zombieDirectory, "starttime"), (ulong.Parse(fixture.StartTime) + 1).ToString());
        var refused = manager.Kill(profile, handle, force: true);
        Require(!refused.Success && IsLive(fixture.ChildId), "SSH starttime reuse guard signalled a mismatched group");
        File.WriteAllText(Path.Combine(zombieDirectory, "starttime"), fixture.StartTime);
        var killed = manager.Kill(profile, handle, force: true);
        Require(killed.Success, "SSH zombie group termination failed: " + killed.Message);
        await UntilAsync(() => !IsLive(fixture.ChildId), "SSH KillCore claimed success without killing the zombie leader's descendant");
        await RunWatchdogAsync(zombieDirectory);
        var terminated = manager.GetStatus(profile, handle);
        Require(terminated.State == RemoteJobState.Terminated && terminated.ExitCode == 137,
            "SSH manual termination reason was hidden by the watchdog exit file");
        Console.WriteLine("PASS job-fixes real SSH KillCore zombie/reuse guard and BuildStatus reason precedence");
    }

    private static RemoteJobHandle Handle(HostProfile profile, string directory) =>
        new(profile.Name, Path.GetFileName(directory), directory, "job-fixes fixture", DateTime.UtcNow);

    private static (char State, string StartTime)? ReadStat(int processId)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{processId}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return (fields[0][0], fields[19]);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static bool IsLive(int processId) => ReadStat(processId) is { State: not ('Z' or 'X') };

    private static async Task UntilAsync(Func<bool> condition, string message)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            Require(deadline.Elapsed < TimeSpan.FromSeconds(5), message);
            await Task.Delay(10);
        }
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunShellAsync(string command)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("cannot start job-fixes shell");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));
            return (process.ExitCode, await output, await error);
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ZombieFixture(Process process, string directory) : IAsyncDisposable
    {
        public int ProcessId => int.Parse(File.ReadAllText(Path.Combine(directory, "pid")).Trim());
        public int ChildId => int.Parse(File.ReadAllText(Path.Combine(directory, "child")).Trim());
        public string StartTime => File.ReadAllText(Path.Combine(directory, "original-starttime")).Trim();

        public static async Task<ZombieFixture> StartAsync(string python, string directory)
        {
            var start = new ProcessStartInfo(python) { UseShellExecute = false };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(PythonFixture);
            start.ArgumentList.Add(directory);
            var fixture = new ZombieFixture(Process.Start(start)
                ?? throw new InvalidOperationException("cannot start controlled zombie parent"), directory);
            try
            {
                await UntilAsync(() => File.Exists(Path.Combine(directory, "ready")), "controlled zombie fixture did not become ready");
                Require(ReadStat(fixture.ProcessId)?.StartTime == fixture.StartTime && IsLive(fixture.ChildId),
                    "fixture must establish the original process-group identity");
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async Task MakeZombieAsync()
        {
            File.WriteAllText(Path.Combine(directory, "die"), "1");
            await UntilAsync(() => ReadStat(ProcessId)?.State == 'Z' && IsLive(ChildId),
                "fixture parent must delay waitpid while the group leader is Z and its descendant is alive");
        }

        public async ValueTask DisposeAsync()
        {
            File.WriteAllText(Path.Combine(directory, "release"), "1");
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                Require(process.ExitCode == 0, "controlled zombie parent failed to reap its children");
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.Dispose();
            }
        }

        // 父进程显式延迟 waitpid；subreaper 只收养并回收该 fixture 的后代。
        private const string PythonFixture = """
            import ctypes, os, signal, sys, time
            root = sys.argv[1]
            if ctypes.CDLL(None).prctl(36, 1, 0, 0, 0) != 0:
                raise RuntimeError('cannot enable fixture child subreaper')
            def write(name, value):
                with open(os.path.join(root, name), 'w') as stream:
                    stream.write(str(value) + '\n')
            leader = os.fork()
            if leader == 0:
                os.setsid()
                child = os.fork()
                if child == 0:
                    while True:
                        signal.pause()
                with open('/proc/self/stat') as stream:
                    stat = stream.read().rsplit(')', 1)[1].split()
                write('pid', os.getpid())
                write('starttime', stat[19])
                write('original-starttime', stat[19])
                write('child', child)
                write('ready', 1)
                while not os.path.exists(os.path.join(root, 'die')):
                    time.sleep(0.01)
                os._exit(0)
            try:
                while not os.path.exists(os.path.join(root, 'release')):
                    time.sleep(0.01)
            finally:
                try:
                    os.killpg(leader, signal.SIGKILL)
                except ProcessLookupError:
                    try:
                        os.kill(leader, signal.SIGKILL)
                    except ProcessLookupError:
                        pass
                while True:
                    try:
                        os.waitpid(-1, 0)
                    except ChildProcessError:
                        break
            """;
    }
}
