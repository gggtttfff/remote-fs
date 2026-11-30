using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AgentPerformance;

internal static class Program
{
    private const string FixtureLine = "fixture-line-";
    private static readonly UTF8Encoding Utf8 = new(false);

    public static async Task<int> Main(string[] arguments)
    {
        CultureSetup();
        var executable = Path.GetFullPath(Option(arguments, "--agent"));
        var output = Path.GetFullPath(Option(arguments, "--output"));
        var profile = Option(arguments, "--profile", "full");
        if (profile is not ("full" or "smoke"))
        {
            throw new ArgumentException("--profile must be full or smoke");
        }
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Agent filesystem benchmark requires Linux absolute paths");
        }

        var temporary = Path.Combine(Path.GetTempPath(), "remote-fs-performance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        Process? agent = null;
        Measurements? measurements = null;
        string? agentVersion = null;
        string? fatalError = null;
        var smoke = profile == "smoke";
        var listingEntries = smoke ? 100 : 10_000;
        var searchFiles = smoke ? 20 : 1_000;
        var patchBytes = smoke ? 1_048_576 : 16 * 1_048_576;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        try
        {
            agentVersion = await ReadVersionAsync(executable, deadline.Token);
            var fixtures = Path.Combine(temporary, "fixtures");
            Directory.CreateDirectory(fixtures);
            var keyPath = Path.Combine(temporary, "identity");
            await GenerateKeyAsync(keyPath, deadline.Token);
            PrepareFixtures(fixtures, listingEntries, searchFiles, patchBytes);
            var port = ReservePort();
            var configuration = Path.Combine(temporary, "configuration");
            Directory.CreateDirectory(configuration);
            await File.WriteAllTextAsync(Path.Combine(configuration, "config.json"), JsonSerializer.Serialize(new
            {
                agentAllowedRoots = new[] { fixtures },
                agentAuthorizedKeysPath = keyPath + ".pub",
                defaultHost = "benchmark",
                auditLogEnabled = true,
                logRecordPayloads = true,
                logLevel = "Info"
            }), deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(configuration, "hosts.json"), JsonSerializer.Serialize(new[]
            {
                new
                {
                    name = "benchmark", host = "127.0.0.1", port = 1, username = "benchmark",
                    privateKeyPath = keyPath, agentPort = port, agentFirst = true,
                    allowedRoots = new[] { fixtures }, strictHostKeyChecking = false
                }
            }), deadline.Token);

            // 1.1 分开安装目录，避免客户端与服务端争用同一日志文件
            var agentExecutable = CopyExecutable(executable, Path.Combine(temporary, "agent"));
            var mcpExecutable = CopyExecutable(executable, Path.Combine(temporary, "client"));
            agent = StartAgent(agentExecutable, configuration, port);
            var stdout = agent.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var stderr = agent.StandardError.BaseStream.CopyToAsync(Stream.Null);
            await WaitUntilReadyAsync(agent, port, keyPath, deadline.Token);
            measurements = new Measurements(agent);
            await RunScenariosAsync(measurements, fixtures, port, keyPath, mcpExecutable, configuration,
                listingEntries, searchFiles, patchBytes, smoke, deadline.Token);
            Stop(agent);
            await Task.WhenAll(stdout, stderr);
        }
        catch (Exception exception)
        {
            fatalError = exception.ToString();
            Console.Error.WriteLine(fatalError);
        }
        finally
        {
            if (agent is not null)
            {
                Stop(agent);
                agent.Dispose();
            }
            var metadata = new
            {
                timestampUtc = DateTimeOffset.UtcNow,
                revision = Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "local",
                profile,
                operatingSystem = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                framework = RuntimeInformation.FrameworkDescription,
                processorCount = Environment.ProcessorCount,
                cpuModel = File.ReadLines("/proc/cpuinfo").FirstOrDefault(line => line.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim(),
                agentVersion,
                transport = "IPv4 loopback; no network latency emulation; no TLS/compression",
                auditLogging = "Info; payload logging enabled; separate agent/MCP log directories",
                workload = "Warm filesystem, closed-loop, sequential cases; cold connects do not include process startup",
                outputLimitCharacters = 200_000,
                readLimitBytes = 1_048_576,
                memorySampleIntervalMilliseconds = 20,
                listingEntries,
                searchFiles,
                searchFileBytes = 4096,
                initialPatchFileBytes = patchBytes,
                warmupsPerConnection = 3,
                client = "Direct protocol for agent_*; real serve subprocess and production connection pool for mcp_*",
                limitations = "No WAN, SFTP comparison, open-loop saturation, or sustained soak. P99 needs sufficient samples."
            };
            if (measurements is not null)
            {
                await measurements.SaveAsync(output, metadata, fatalError);
            }
            else
            {
                Directory.CreateDirectory(output);
                await File.WriteAllTextAsync(Path.Combine(output, "report.json"), JsonSerializer.Serialize(new { metadata, fatalError }));
            }
            try
            {
                Directory.Delete(temporary, recursive: true);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Temporary fixture cleanup failed: {exception.Message}");
            }
        }
        return fatalError is null && measurements is not null && measurements.Results.All(result => result.Failures == 0) ? 0 : 1;
    }

    private static async Task RunScenariosAsync(Measurements measurements, string fixtures, int port, string keyPath,
        string mcpExecutable, string configuration, int listingEntries, int searchFiles, int patchBytes,
        bool smoke, CancellationToken cancellationToken)
    {
        var small = Path.Combine(fixtures, "read-4k.txt");
        var statArguments = new { path = small };
        await measurements.RunAsync("agent_cold_stat", [async token =>
        {
            using var cold = await AgentClient.ConnectAsync(port, keyPath, token);
            return await cold.CallAsync("remote_stat", statArguments, token);
        }], smoke ? 3 : 40, small, cancellationToken);

        using var connection = await AgentClient.ConnectAsync(port, keyPath, cancellationToken);
        await Warm("agent_warm_stat", "remote_stat", statArguments, small, 300);
        await Warm("agent_read_4k", "remote_read_file", new { path = small }, "1: " + FixtureLine, 300);
        await Warm("agent_read_64k", "remote_read_file", new { path = Path.Combine(fixtures, "read-64k.txt") }, "1: " + FixtureLine, 100);
        await Warm("agent_read_1m_output_capped", "remote_read_file", new { path = Path.Combine(fixtures, "read-1m.txt") }, "[输出已截断]", 50);
        await Warm("agent_read_1m_maxlines_10", "remote_read_file", new { path = Path.Combine(fixtures, "read-1m.txt"), maxLines = 10 }, "已返回本段的前 10 行", 50);

        var written = Path.Combine(fixtures, "written.txt");
        var content = FixtureText(4096);
        await Warm("agent_write_4k", "remote_write_file", new { path = written, content }, "4096 字节", 100);
        if (await File.ReadAllTextAsync(written, cancellationToken) != content)
        {
            throw new IOException("Write benchmark did not preserve the expected fixture content");
        }

        var editPath = Path.Combine(fixtures, "edit.txt");
        var current = "state=left";
        await measurements.RunAsync("agent_edit_4k", [async token =>
        {
            var next = current == "state=left" ? "state=right" : "state=left";
            var reply = await connection.CallAsync("remote_edit_file", new { path = editPath, oldText = current, newText = next }, token);
            current = next;
            return reply;
        }], smoke ? 3 : 100, "替换 1 处", cancellationToken);
        if (await File.ReadAllTextAsync(editPath, cancellationToken) != current + "\n" + content)
        {
            throw new IOException("Edit benchmark changed content outside the requested replacement");
        }

        var patchPath = Path.Combine(fixtures, "patch.txt");
        var patchCounter = 0;
        await measurements.RunAsync($"agent_patch_{patchBytes / 1_048_576}m", [token =>
            connection.CallAsync("remote_patch", new
            {
                path = patchPath, startLine = 2, endLine = 2, content = $"patch-marker-{++patchCounter}"
            }, token)], smoke ? 3 : 20, "第 2-2 行替换", cancellationToken);
        if (File.ReadLines(patchPath).Skip(1).First() != $"patch-marker-{patchCounter}"
            || File.ReadLines(patchPath).Count() != patchBytes / 128)
        {
            throw new IOException("Patch benchmark did not preserve the expected line replacement and line count");
        }

        await Warm($"agent_list_{listingEntries}", "remote_ls", new { path = Path.Combine(fixtures, "listing") }, "entry-00000.txt", 30);
        await Warm($"agent_search_{searchFiles}_one_match", "remote_search",
            new { path = Path.Combine(fixtures, "search"), pattern = "unique-benchmark-needle", filePattern = "*.txt" },
            "unique-benchmark-needle", 20);
        await Warm($"agent_search_{searchFiles}_miss", "remote_search",
            new { path = Path.Combine(fixtures, "search"), pattern = "absent-benchmark-needle", filePattern = "*.txt" },
            "没有找到", 20);

        foreach (var concurrency in new[] { 1, 4, 16 })
        {
            var connections = new List<AgentClient>();
            try
            {
                for (var index = 0; index < concurrency; index++)
                {
                    connections.Add(await AgentClient.ConnectAsync(port, keyPath, cancellationToken));
                }
                Func<CancellationToken, Task<Reply>>[] workers = connections.Select<AgentClient, Func<CancellationToken, Task<Reply>>>(
                    client => token => client.CallAsync("remote_read_file", new { path = small }, token)).ToArray();
                await measurements.RunAsync($"agent_concurrent_read_4k_{concurrency}", workers,
                    smoke ? 3 : 100, "1: " + FixtureLine, cancellationToken);
            }
            finally
            {
                foreach (var client in connections)
                {
                    client.Dispose();
                }
            }
        }

        using var mcp = new McpClient(mcpExecutable, configuration);
        await mcp.InitializeAsync(cancellationToken);
        await measurements.RunAsync("mcp_warm_stat", [token => mcp.CallAsync("remote_stat", statArguments, token)],
            smoke ? 3 : 300, small, cancellationToken, mcp.Process);
        await measurements.RunAsync("mcp_read_4k", [token => mcp.CallAsync("remote_read_file", new { path = small }, token)],
            smoke ? 3 : 300, "1: " + FixtureLine, cancellationToken, mcp.Process);
        await measurements.RunAsync("mcp_read_64k", [token => mcp.CallAsync("remote_read_file",
            new { path = Path.Combine(fixtures, "read-64k.txt") }, token)],
            smoke ? 3 : 100, "1: " + FixtureLine, cancellationToken, mcp.Process);

        Task Warm(string name, string tool, object arguments, string expected, int iterations) =>
            measurements.RunAsync(name, [token => connection.CallAsync(tool, arguments, token)],
                smoke ? 3 : iterations, expected, cancellationToken);
    }

    private static void PrepareFixtures(string directory, int listingEntries, int searchFiles, int patchBytes)
    {
        foreach (var (name, bytes) in new[] { ("read-4k.txt", 4096), ("read-64k.txt", 65536), ("read-1m.txt", 1_048_576), ("patch.txt", patchBytes) })
        {
            using var writer = new StreamWriter(Path.Combine(directory, name), false, Utf8);
            var line = FixtureText(128);
            for (var offset = 0; offset < bytes; offset += 128)
            {
                writer.Write(line);
            }
        }
        File.WriteAllText(Path.Combine(directory, "edit.txt"), "state=left\n" + FixtureText(4096), Utf8);
        var listing = Path.Combine(directory, "listing");
        Directory.CreateDirectory(listing);
        for (var index = 0; index < listingEntries; index++)
        {
            File.WriteAllText(Path.Combine(listing, $"entry-{index:D5}.txt"), "entry\n", Utf8);
        }
        var search = Path.Combine(directory, "search");
        Directory.CreateDirectory(search);
        var content = FixtureText(4096);
        for (var index = 0; index < searchFiles; index++)
        {
            File.WriteAllText(Path.Combine(search, $"search-{index:D5}.txt"), content, Utf8);
        }
        File.AppendAllText(Path.Combine(search, $"search-{searchFiles - 1:D5}.txt"), "unique-benchmark-needle\n", Utf8);
    }

    private static string FixtureText(int bytes) => string.Concat(Enumerable.Repeat(FixtureLine.PadRight(127, 'x') + "\n", bytes / 128));

    private static async Task GenerateKeyAsync(string path, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("ssh-keygen") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-q", "-t", "ed25519", "-N", "", "-f", path })
        {
            start.ArgumentList.Add(argument);
        }
        using var process = Process.Start(start) ?? throw new IOException("Could not generate the temporary key");
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        await stdout;
        var error = await stderr;
        if (process.ExitCode != 0)
        {
            throw new IOException($"Temporary key generation failed: {error}");
        }
    }

    private static string CopyExecutable(string executable, string directory)
    {
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, Path.GetFileName(executable));
        File.Copy(executable, destination);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, File.GetUnixFileMode(executable));
        }
        return destination;
    }

    private static Process StartAgent(string executable, string configuration, int port)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["REMOTE_FS_HOME"] = configuration;
        start.ArgumentList.Add("listen");
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Process.Start(start) ?? throw new IOException("Could not start Agent");
    }

    private static async Task WaitUntilReadyAsync(Process process, int port, string privateKey, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (process.HasExited)
            {
                throw new IOException($"Agent exited before readiness: {process.ExitCode}");
            }
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                using var client = await AgentClient.ConnectAsync(port, privateKey, timeout.Token);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(100, cancellationToken);
            }
        }
        throw new TimeoutException("Agent did not become ready within 10 seconds");
    }

    private static async Task<string> ReadVersionAsync(string executable, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("version");
        using var process = Process.Start(start) ?? throw new IOException("Could not read Agent version");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var text = (await output).Trim();
        var detail = await error;
        if (process.ExitCode != 0 || !text.StartsWith("remote-fs ", StringComparison.Ordinal))
        {
            throw new IOException($"Agent version command failed: {detail}");
        }
        return text;
    }

    private static int ReservePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void Stop(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }
    }

    private static string Option(string[] arguments, string name, string? fallback = null)
    {
        var index = Array.IndexOf(arguments, name);
        return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1]
            : fallback ?? throw new ArgumentException($"Missing {name}");
    }

    private static void CultureSetup()
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
    }
}
