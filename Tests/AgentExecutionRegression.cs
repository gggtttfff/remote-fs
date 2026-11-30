using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using RemoteFs.Agent;
using RemoteFs.Common;
using RemoteFs.Config;
using RemoteFs.Services;

namespace RemoteFs.RegressionTests;

internal static class AgentExecutionRegression
{
    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.WriteLine("SKIP Agent execution/process-group regressions require Linux");
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "remote-fs-execution-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var executor = CreateExecutor();
            var marker = Path.Combine(root, "drained");
            var output = executor.ExecuteRequest("remote_exec", new JsonObject
            {
                ["command"] = "i=0; while [ $i -lt 4096 ]; do printf '中文输出'; printf '错误输出' >&2; i=$((i+1)); done; printf done > " + ShellQuoting.Quote(marker),
                ["timeout"] = 5_000,
                ["encoding"] = "utf-8"
            });
            Require(output.Ok && File.ReadAllText(marker) == "done", "oversized output must drain both pipes and finish successfully");
            Require(output.Text.Contains("标准输出", StringComparison.Ordinal)
                && output.Text.Contains("标准错误", StringComparison.Ordinal)
                && output.Text.Contains("截断", StringComparison.Ordinal)
                && !output.Text.Contains('�'), "captured output must mark truncation without broken UTF-8 boundaries");
            Require(output.Text.Length < 2_000, "foreground output must remain bounded by the configured payload budget");
            Console.WriteLine("PASS Agent bounded stdout/stderr capture and drain");

            await CheckLogPagesAsync(executor, root, "utf-8", "甲乙😀丙丁戊己庚辛壬癸");
            await CheckLogPagesAsync(executor, root, "gbk", "甲乙丙丁戊己庚辛壬癸");
            await CheckProcessCleanupAsync(executor, root, cancel: false);
            await CheckProcessCleanupAsync(executor, root, cancel: true);
            await CheckBackgroundGroupsAsync(root, useSetsid: true);
            await CheckBackgroundGroupsAsync(root, useSetsid: false);
            await CheckBackgroundShutdownAsync(root, killOnExit: true);
            await CheckBackgroundShutdownAsync(root, killOnExit: false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static AgentToolExecutor CreateExecutor() => new(new AppConfig
    {
        AgentAllowedRoots = new List<string> { "/" },
        RemoteExecPolicy = RemoteExecPolicy.Allow,
        MaxReadBytes = 257,
        MaxOutputCharacters = 640,
        DefaultEncoding = "utf-8"
    });

    private static async Task CheckLogPagesAsync(AgentToolExecutor executor, string root, string encodingName, string expected)
    {
        var input = Path.Combine(root, "input-" + encodingName);
        File.WriteAllBytes(input, TextEncodingResolver.EncodeBytes(expected,
            TextEncodingResolver.ResolveForWrite(encodingName), writeBom: false));
        var started = executor.ExecuteRequest("remote_exec", new JsonObject
        {
            ["command"] = "cat " + ShellQuoting.Quote(input) + "; cat " + ShellQuoting.Quote(input) + " >&2",
            ["background"] = true,
            ["encoding"] = encodingName
        });
        Require(started.Ok, "background log fixture must start: " + started.Text);
        var jobId = started.Text.Split('\n')[0].Split(':', 2)[1].Trim();
        using var limited = new AgentToolExecutor(new AppConfig
        {
            AgentAllowedRoots = new List<string> { "/" },
            MaxReadBytes = 5,
            MaxOutputCharacters = 8
        });
        try
        {
            var negative = limited.ExecuteRequest("remote_job_status", new JsonObject
            {
                ["jobId"] = jobId,
                ["stdoutOffset"] = -1
            });
            Require(!negative.Ok, "negative output offsets must be rejected");
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            long stdoutOffset = 0;
            long stderrOffset = 0;
            var finished = false;
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(5))
            {
                var page = limited.ExecuteRequest("remote_job_status", new JsonObject
                {
                    ["jobId"] = jobId,
                    ["stdoutOffset"] = stdoutOffset,
                    ["stderrOffset"] = stderrOffset
                });
                Require(page.Ok, "job status must succeed: " + page.Text);
                var outPage = ReadSection(page.Text, "标准输出", "nextStdoutOffset: ");
                var errPage = ReadSection(page.Text, "标准错误", "nextStderrOffset: ");
                Require(!outPage.Text.Contains('�') && !errPage.Text.Contains('�'),
                    $"log pages must not split multibyte characters encoding={encodingName} stdoutOffset={stdoutOffset} stderrOffset={stderrOffset}: {page.Text}");
                Require(outPage.Offset >= stdoutOffset && errPage.Offset >= stderrOffset, "log offsets must advance monotonically");
                stdout.Append(outPage.Text);
                stderr.Append(errPage.Text);
                stdoutOffset = outPage.Offset;
                stderrOffset = errPage.Offset;
                finished = page.Text.Contains("已结束", StringComparison.Ordinal);
                if (finished && stdout.ToString() == expected && stderr.ToString() == expected)
                {
                    break;
                }
                await Task.Delay(20);
            }
            Require(finished && stdout.ToString() == expected && stderr.ToString() == expected,
                "paginated output must reproduce every byte exactly once for " + encodingName);
            Require(stdoutOffset == new FileInfo(input).Length && stderrOffset == stdoutOffset,
                "final offsets must equal the consumed encoded byte count");
            Console.WriteLine("PASS Agent incremental logs and byte offsets " + encodingName);
        }
        finally
        {
            executor.ExecuteRequest("remote_job_kill", new JsonObject { ["jobId"] = jobId, ["force"] = true });
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".remote-fs", "jobs", jobId);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static (string Text, long Offset) ReadSection(string response, string title, string offsetLabel)
    {
        var start = response.IndexOf("--- " + title + " ---", StringComparison.Ordinal);
        Require(start >= 0, "output section must be preserved even for tiny output budgets");
        start = response.IndexOf('\n', start) + 1;
        var end = response.IndexOf(offsetLabel, start, StringComparison.Ordinal);
        Require(end >= start, "pagination metadata must never be truncated");
        var text = response[start..end];
        if (text.EndsWith(Environment.NewLine, StringComparison.Ordinal))
        {
            text = text[..^Environment.NewLine.Length];
        }
        var offsetEnd = response.IndexOf('\n', end);
        var value = response[(end + offsetLabel.Length)..(offsetEnd < 0 ? response.Length : offsetEnd)].Trim();
        return (text, long.Parse(value));
    }

    private static async Task CheckProcessCleanupAsync(AgentToolExecutor executor, string root, bool cancel)
    {
        var pidPath = Path.Combine(root, cancel ? "cancel-child" : "timeout-child");
        using var cancellation = new CancellationTokenSource();
        var elapsed = Stopwatch.StartNew();
        var execution = Task.Run(() => executor.ExecuteRequest("remote_exec", new JsonObject
        {
            ["command"] = "sleep 30 & echo $! > " + ShellQuoting.Quote(pidPath) + "; exit 0",
            ["timeout"] = cancel ? 30_000 : 1_000
        }, cancellation.Token));
        while (!File.Exists(pidPath) && elapsed.Elapsed < TimeSpan.FromSeconds(3))
        {
            await Task.Delay(10);
        }
        Require(File.Exists(pidPath), "child pid must be observable before cancellation/timeout");
        var childId = int.Parse(File.ReadAllText(pidPath).Trim());
        if (cancel)
        {
            cancellation.Cancel();
        }
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        Require(!result.Ok && result.Text.Contains(cancel ? "取消" : "超时", StringComparison.Ordinal),
            "pipe-holding descendants must cause bounded timeout/cancellation");
        Require(elapsed.Elapsed < TimeSpan.FromSeconds(5), "pipe drain must share the execution deadline");
        await RequireStoppedAsync(childId);
        Console.WriteLine(cancel ? "PASS Agent cancellation kills pipe-holding descendants" : "PASS Agent timeout covers pipe drain and kills descendants");
    }

    private static async Task CheckBackgroundGroupsAsync(string root, bool useSetsid)
    {
        if (useSetsid && !File.Exists("/usr/bin/setsid") && !File.Exists("/bin/setsid"))
        {
            Console.WriteLine("SKIP setsid background job regression: setsid unavailable");
            return;
        }
        foreach (var scenario in new[] { "completion", "ttl", "kill" })
        {
            var directory = Path.Combine(root, (useSetsid ? "background-setsid-" : "background-fallback-") + scenario);
            Directory.CreateDirectory(directory);
            var childPath = Path.Combine(directory, "child");
            var finish = scenario == "completion" ? "; exit 0\n" : "; wait\n";
            File.WriteAllText(Path.Combine(directory, "cmd"), "sleep 30 & echo $! > " + ShellQuoting.Quote(childPath) + finish);
            File.WriteAllText(Path.Combine(directory, "run.sh"), RemoteJobScripts.BuildRunScript(directory, "/bin/sh", useSetsid));
            File.WriteAllText(Path.Combine(directory, "watchdog.sh"), RemoteJobScripts.BuildWatchdogScript(directory, scenario == "ttl" ? 2 : 30));
            try
            {
                using var launch = StartShell(RemoteJobScripts.BuildLaunchCommand(directory, useSetsid));
                await launch.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                var elapsed = Stopwatch.StartNew();
                while (!File.Exists(childPath) && elapsed.Elapsed < TimeSpan.FromSeconds(3))
                {
                    await Task.Delay(10);
                }
                Require(File.Exists(childPath), "background fixture must start before group cleanup");
                if (scenario == "kill")
                {
                    var processId = int.Parse(File.ReadAllText(Path.Combine(directory, "pid")).Trim());
                    var startTime = File.ReadAllText(Path.Combine(directory, "starttime")).Trim();
                    using var kill = StartShell(RemoteJobScripts.BuildKillCommand(processId, startTime, force: true));
                    await kill.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                }
                elapsed.Restart();
                while (!File.Exists(Path.Combine(directory, "exit")) && elapsed.Elapsed < TimeSpan.FromSeconds(5))
                {
                    await Task.Delay(20);
                }
                Require(File.Exists(Path.Combine(directory, "exit")), "job completion must include cleanup of every descendant");
                var expected = scenario == "completion" ? "0" : scenario == "ttl" ? "124" : "137";
                Require(File.ReadAllText(Path.Combine(directory, "exit")).Trim() == expected,
                    "job exit status must distinguish completion, TTL and group KILL");
                await RequireStoppedAsync(int.Parse(File.ReadAllText(childPath).Trim()));
                Console.WriteLine("PASS background " + scenario + " cleanup " + (useSetsid ? "setsid" : "no-setsid fallback"));
            }
            finally
            {
                if (File.Exists(Path.Combine(directory, "pid")))
                {
                    var processId = int.Parse(File.ReadAllText(Path.Combine(directory, "pid")).Trim());
                    var startTime = File.ReadAllText(Path.Combine(directory, "starttime")).Trim();
                    using var kill = StartShell(RemoteJobScripts.BuildKillCommand(processId, startTime, force: true));
                    await kill.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                }
            }
        }
    }

    private static async Task CheckBackgroundShutdownAsync(string root, bool killOnExit)
    {
        using var service = new CancellationTokenSource();
        using var request = new CancellationTokenSource();
        using var executor = new AgentToolExecutor(new AppConfig
        {
            AgentAllowedRoots = new List<string> { "/" },
            RemoteExecPolicy = RemoteExecPolicy.Allow,
            KillJobsOnExit = killOnExit
        }, service.Token);
        using var observer = CreateExecutor();
        var pidPath = Path.Combine(root, killOnExit ? "shutdown-child" : "surviving-child");
        var started = executor.ExecuteRequest("remote_exec", new JsonObject
        {
            ["command"] = "sleep 30 & echo $! > " + ShellQuoting.Quote(pidPath) + "; wait",
            ["background"] = true
        }, request.Token);
        Require(started.Ok, "shutdown fixture must submit: " + started.Text);
        var jobId = started.Text.Split('\n')[0].Split(':', 2)[1].Trim();
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".remote-fs", "jobs", jobId);
        try
        {
            var elapsed = Stopwatch.StartNew();
            while (!File.Exists(pidPath) && elapsed.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(10);
            }
            Require(File.Exists(pidPath), "submitted background command must have started");
            var childId = int.Parse(File.ReadAllText(pidPath).Trim());
            request.Cancel();
            await Task.Delay(50);
            Require(IsRunning(childId), "disconnect after successful background submission must not kill the job");
            service.Cancel();
            if (killOnExit)
            {
                await RequireStoppedAsync(childId);
            }
            else
            {
                await Task.Delay(50);
                Require(IsRunning(childId), "KillJobsOnExit=false must leave background jobs under their TTL watchdog");
            }
            Console.WriteLine("PASS Agent background shutdown KillJobsOnExit=" + killOnExit);
        }
        finally
        {
            observer.ExecuteRequest("remote_job_kill", new JsonObject { ["jobId"] = jobId, ["force"] = true });
            var elapsed = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(directory, "exit")) && elapsed.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(20);
            }
            Directory.Delete(directory, recursive: true);
        }
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{processId}/stat");
            return stat[(stat.LastIndexOf(')') + 1)..].TrimStart()[0] is not ('Z' or 'X');
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static Process StartShell(string command)
    {
        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);
        return Process.Start(start) ?? throw new InvalidOperationException("cannot start regression shell");
    }

    private static async Task RequireStoppedAsync(int processId)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(2))
        {
            try
            {
                var stat = File.ReadAllText($"/proc/{processId}/stat");
                var state = stat[(stat.LastIndexOf(')') + 1)..].TrimStart()[0];
                if (state is 'Z' or 'X')
                {
                    return;
                }
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            await Task.Delay(10);
        }
        throw new InvalidOperationException("descendant remains alive: " + processId);
    }

    private static (bool Ok, string Text) ExecuteRequest(
        this AgentToolExecutor executor, string tool, JsonObject arguments,
        CancellationToken cancellationToken = default) =>
        executor.Execute(tool, JsonNode.Parse(arguments.ToJsonString())!.AsObject(), cancellationToken);

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
