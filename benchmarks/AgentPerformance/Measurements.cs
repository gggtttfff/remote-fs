using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentPerformance;

internal readonly record struct Sample(string Scenario, int Worker, int Iteration, double Milliseconds,
    bool Success, int ResponseBytes, string? Error);
internal sealed record ProcessUsage(double CpuMilliseconds, double CpuCorePercent,
    double SampledPeakRssMiB, int SampledPeakThreads);
internal sealed record ScenarioResult(string Name, int Connections, int Attempts, int Successes, int Failures,
    double WallSeconds, double SuccessfulOperationsPerSecond, double ResponseMiBPerSecond,
    double P50Milliseconds, double P95Milliseconds, double P99Milliseconds, double MaximumMilliseconds,
    ProcessUsage Agent, ProcessUsage? Mcp, IReadOnlyList<string> Errors);

internal sealed class Measurements(Process agent)
{
    public List<ScenarioResult> Results { get; } = [];
    public List<Sample> Samples { get; } = [];

    public async Task RunAsync(string name, IReadOnlyList<Func<CancellationToken, Task<Reply>>> workers,
        int iterations, string expectedText, CancellationToken cancellationToken, Process? mcp = null)
    {
        // 1.1 每个连接预热，冷连接场景的操作本身仍会重新连接和认证
        foreach (var worker in workers)
        {
            for (var index = 0; index < 3; index++)
            {
                Validate(await worker(cancellationToken), expectedText);
            }
        }

        var agentMonitor = new ProcessMonitor(agent);
        var mcpMonitor = mcp is null ? null : new ProcessMonitor(mcp);
        using var sampling = new CancellationTokenSource();
        var samplingTask = SampleProcessesAsync(agentMonitor, mcpMonitor, sampling.Token);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = workers.Select((worker, workerIndex) => CollectAsync(worker, workerIndex)).ToArray();
        var elapsed = Stopwatch.StartNew();
        start.SetResult();
        Sample[][] batches;
        try
        {
            batches = await Task.WhenAll(pending);
        }
        finally
        {
            elapsed.Stop();
            sampling.Cancel();
            await samplingTask;
        }

        var samples = batches.SelectMany(batch => batch).ToArray();
        Samples.AddRange(samples);
        var latencies = samples.Select(sample => sample.Milliseconds).Order().ToArray();
        var successes = samples.Count(sample => sample.Success);
        var responseBytes = samples.Sum(sample => (long)sample.ResponseBytes);
        var seconds = Math.Max(elapsed.Elapsed.TotalSeconds, double.Epsilon);
        var result = new ScenarioResult(name, workers.Count, samples.Length, successes, samples.Length - successes,
            seconds, successes / seconds, responseBytes / 1_048_576.0 / seconds,
            Percentile(latencies, 0.50), Percentile(latencies, 0.95), Percentile(latencies, 0.99), latencies[^1],
            agentMonitor.Finish(seconds), mcpMonitor?.Finish(seconds),
            samples.Where(sample => !sample.Success).Select(sample => sample.Error!).Distinct().Take(5).ToArray());
        Results.Add(result);
        Console.WriteLine($"{name}: {successes}/{samples.Length}, {result.SuccessfulOperationsPerSecond:F1} ops/s, "
            + $"p50={result.P50Milliseconds:F3} ms, p95={result.P95Milliseconds:F3} ms, "
            + $"agent peak RSS={result.Agent.SampledPeakRssMiB:F1} MiB");

        async Task<Sample[]> CollectAsync(Func<CancellationToken, Task<Reply>> worker, int workerIndex)
        {
            await start.Task;
            var collected = new Sample[iterations];
            for (var index = 0; index < iterations; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                request.CancelAfter(TimeSpan.FromSeconds(30));
                var watch = Stopwatch.StartNew();
                try
                {
                    var reply = await worker(request.Token);
                    watch.Stop();
                    Validate(reply, expectedText);
                    collected[index] = new Sample(name, workerIndex, index, watch.Elapsed.TotalMilliseconds,
                        true, reply.ResponseBytes, null);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    watch.Stop();
                    collected[index] = new Sample(name, workerIndex, index, watch.Elapsed.TotalMilliseconds,
                        false, 0, exception.Message);
                }
            }
            return collected;
        }
    }

    public async Task SaveAsync(string output, object metadata, string? fatalError)
    {
        Directory.CreateDirectory(output);
        var options = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        await File.WriteAllTextAsync(Path.Combine(output, "report.json"),
            JsonSerializer.Serialize(new { metadata, fatalError, scenarios = Results }, options));
        var samples = new StringBuilder("scenario,worker,iteration,latency_ms,success,response_bytes,error\n");
        foreach (var sample in Samples)
        {
            samples.Append(Csv(sample.Scenario)).Append(',').Append(sample.Worker).Append(',').Append(sample.Iteration)
                .Append(',').Append(sample.Milliseconds.ToString("F6", CultureInfo.InvariantCulture))
                .Append(',').Append(sample.Success ? "true" : "false").Append(',').Append(sample.ResponseBytes)
                .Append(',').AppendLine(Csv(sample.Error ?? string.Empty));
        }
        await File.WriteAllTextAsync(Path.Combine(output, "samples.csv"), samples.ToString());
        var summary = new StringBuilder("## Agent performance baseline\n\n")
            .AppendLine("Loopback; warm filesystem; closed-loop clients; production default output limits and audit logging.")
            .AppendLine("Cold cases include TCP authentication and key loading, not process startup. CPU 100% = one core.")
            .AppendLine("RSS is sampled every 20 ms and can miss short peaks; scenario RSS is not an allocation delta.")
            .AppendLine("P99 with fewer than 100 observations is effectively a maximum. Runner noise prevents precise cross-run ranking.\n")
            .AppendLine("| Scenario | Connections | Attempts | Failures | ops/s | P50 ms | P95 ms | P99 ms | Agent CPU % | Agent peak RSS MiB |")
            .AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var result in Results)
        {
            summary.AppendLine(FormattableString.Invariant($"| {result.Name} | {result.Connections} | {result.Attempts} | {result.Failures} | {result.SuccessfulOperationsPerSecond:F1} | {result.P50Milliseconds:F3} | {result.P95Milliseconds:F3} | {result.P99Milliseconds:F3} | {result.Agent.CpuCorePercent:F1} | {result.Agent.SampledPeakRssMiB:F1} |"));
        }
        if (fatalError is not null)
        {
            summary.AppendLine().AppendLine("Run failed; see report.json for the error. Partial measurements are not a complete baseline.");
        }
        await File.WriteAllTextAsync(Path.Combine(output, "summary.txt"), summary.ToString());
        var stepSummary = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (!string.IsNullOrWhiteSpace(stepSummary))
        {
            await File.AppendAllTextAsync(stepSummary, summary.ToString());
        }
    }

    private static void Validate(Reply reply, string expectedText)
    {
        if (!reply.Text.Contains(expectedText, StringComparison.Ordinal))
        {
            throw new IOException($"Unexpected tool result; expected fragment: {expectedText}");
        }
    }

    private static double Percentile(double[] sorted, double percentile) =>
        sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * percentile) - 1, 0, sorted.Length - 1)];

    private static string Csv(string value) => '"' + value.Replace("\"", "\"\"") + '"';

    private static async Task SampleProcessesAsync(ProcessMonitor agent, ProcessMonitor? mcp, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(20, cancellationToken);
                agent.Sample();
                mcp?.Sample();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 1.1 场景结束，保留已采集的资源峰值
        }
    }

    private sealed class ProcessMonitor
    {
        private readonly Process _process;
        private readonly TimeSpan _cpuStart;
        private long _peakRss;
        private int _peakThreads;

        public ProcessMonitor(Process process)
        {
            _process = process;
            process.Refresh();
            _cpuStart = process.TotalProcessorTime;
            Sample();
        }

        public void Sample()
        {
            _process.Refresh();
            _peakRss = Math.Max(_peakRss, _process.WorkingSet64);
            _peakThreads = Math.Max(_peakThreads, _process.Threads.Count);
        }

        public ProcessUsage Finish(double seconds)
        {
            Sample();
            var cpuMilliseconds = (_process.TotalProcessorTime - _cpuStart).TotalMilliseconds;
            return new ProcessUsage(cpuMilliseconds, cpuMilliseconds / (seconds * 10), _peakRss / 1_048_576.0, _peakThreads);
        }
    }
}
