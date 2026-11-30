using Timer = System.Threading.Timer;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using RemoteFs.Common;
using RemoteFs.Mcp;
using RemoteFs.Services;

namespace RemoteFs.Agent;

internal sealed partial class AgentToolExecutor
{
    private readonly CancellationToken _serviceCancellationToken;
    private readonly CancellationTokenRegistration _serviceStopping;
    private readonly ConcurrentDictionary<string, ProcessGroupIdentity> _backgroundJobs = new(StringComparer.Ordinal);
    private readonly object _backgroundSync = new();
    private Timer? _backgroundTimer;
    private bool _backgroundStopped;

    private readonly record struct ProcessGroupIdentity(int ProcessId, string StartTime);

    private async Task<(bool Ok, string Text)> RunForegroundAsync(
        ToolCallContext context, string command, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new InvalidOperationException("备用通道命令执行需要 Linux 独立进程组支持");
        }

        var timeout = Math.Clamp(context.GetInt("timeout") ?? 60_000, 1_000, 3_600_000);
        var encodingName = ResolveEncoding(context);
        EnsureSupportedEncoding(encodingName);
        // 命令摘要最多 256 字符，另为状态、分段标题和截断提示保留控制预算。
        const int metadataBudget = 512;
        var characterBudget = (int)Math.Max(4L, (long)_config.MaxOutputCharacters - metadataBudget);
        var stdoutBudget = characterBudget / 2;
        var stderrBudget = characterBudget - stdoutBudget;
        var byteBudget = (int)Math.Min(Math.Max(1, _config.MaxReadBytes), Math.Min(int.MaxValue, (long)characterBudget * 2));
        var stdout = new OutputCapture(byteBudget);
        var stderr = new OutputCapture(byteBudget);
        var shell = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
        var directory = Path.Combine(Path.GetTempPath(), "remote-fs-exec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var identityPath = Path.Combine(directory, "identity");
        var resultPath = Path.Combine(directory, "result");
        using var deadline = new CancellationTokenSource(timeout);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _serviceCancellationToken, deadline.Token);
        using var drain = new CancellationTokenSource();
        Process? process = null;
        var stdoutTask = Task.CompletedTask;
        var stderrTask = Task.CompletedTask;
        var exitCode = -1;
        var cancelled = false;
        var timedOut = false;
        var cleanupFailed = false;
        try
        {
            execution.Token.ThrowIfCancellationRequested();
            var start = CreateIsolatedForegroundStart(shell, command, identityPath, resultPath);
            process = Process.Start(start) ?? throw new InvalidOperationException($"无法启动 {shell}");
            stdoutTask = stdout.DrainAsync(process.StandardOutput.BaseStream, drain.Token);
            stderrTask = stderr.DrainAsync(process.StandardError.BaseStream, drain.Token);
            var resultTask = WaitForCommandResultAsync(process, resultPath, execution.Token);
            // 锚点不退出；只有命令已结束、双管道已排空，前台调用才算完成。
            await Task.WhenAll(resultTask, stdoutTask, stderrTask).WaitAsync(execution.Token).ConfigureAwait(false);
            exitCode = await resultTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (execution.IsCancellationRequested)
        {
            cancelled = cancellationToken.IsCancellationRequested || _serviceCancellationToken.IsCancellationRequested;
            timedOut = !cancelled;
            AuditLogger.Info($"备用命令{(cancelled ? "已取消" : "超时")} pid={process?.Id} timeout={timeout} command={CommandSummary(command)}");
        }
        catch (Exception exception)
        {
            AuditLogger.Warn($"备用命令执行失败 pid={process?.Id} command={CommandSummary(command)}: {exception.Message}");
            throw;
        }
        finally
        {
            if (process is not null)
            {
                // 先回收整组，再关闭管道；不能只 Dispose 读端而留下持管道的后代。
                if (TryReadGroupIdentity(identityPath, out var identity))
                {
                    cleanupFailed |= !KillProcessGroup(identity, "前台命令清理");
                }
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is InvalidOperationException
                    or System.ComponentModel.Win32Exception or TimeoutException)
                {
                    cleanupFailed |= !process.HasExited;
                    AuditLogger.Warn($"备用命令进程回收失败 pid={process.Id}: {exception.Message}");
                }
                try
                {
                    await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is TimeoutException or IOException or ObjectDisposedException)
                {
                    AuditLogger.Warn($"备用命令进程组终止后管道读取未正常结束 pid={process.Id}: {exception.Message}");
                }
                finally
                {
                    drain.Cancel();
                    process.Dispose();
                }
                // 取消 ReadAsync 后也等待读任务退出，避免捕获缓冲区仍被并发写入。
                try
                {
                    await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or TimeoutException)
                {
                    AuditLogger.Warn($"备用命令管道读取失败: {exception.Message}");
                }
            }
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AuditLogger.Warn($"清理备用命令临时目录失败 path={directory}: {exception.Message}");
            }
        }

        var builder = new StringBuilder();
        builder.AppendLine($"命令: {CommandSummary(command)}");
        builder.AppendLine(cancelled ? "状态: 已取消" : timedOut ? "状态: 已超时终止" : $"退出码: {exitCode}");
        AppendCapturedOutput(builder, "标准输出", stdout, encodingName, stdoutBudget);
        AppendCapturedOutput(builder, "标准错误", stderr, encodingName, stderrBudget);
        if (cleanupFailed)
        {
            builder.AppendLine("[进程组清理失败，请检查服务端日志]");
        }
        return (!cancelled && !timedOut && !cleanupFailed && exitCode == 0, builder.ToString());
    }

    private static ProcessStartInfo CreateIsolatedForegroundStart(
        string shell, string command, string identityPath, string resultPath)
    {
        ProcessGroupLauncher.EnsureAvailableLocally();
        var start = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(ProcessGroupLauncher.BuildExecCommand("\"$@\""));
        start.ArgumentList.Add("remote-fs");
        start.ArgumentList.Add("/bin/sh");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(ForegroundWrapper);
        start.ArgumentList.Add("remote-fs");
        start.ArgumentList.Add(identityPath);
        start.ArgumentList.Add(resultPath);
        start.ArgumentList.Add(shell);
        start.ArgumentList.Add(command);
        return start;
    }

    private const string ForegroundWrapper = "IDENTITY=$1; RESULT=$2; SHELL_PATH=$3; COMMAND=$4\n"
        + "IFS= read -r STAT < /proc/$$/stat || exit 125\n"
        + "set -- ${STAT##*) }\n"
        + "[ \"$3\" = \"$$\" ] || { echo '无法创建独立进程组' >&2; exit 125; }\n"
        + "shift 19\n"
        + "printf '%s %s\\n' \"$$\" \"$1\" > \"$IDENTITY\"\n"
        + "\"$SHELL_PATH\" -c \"$COMMAND\"\n"
        + "printf '%s\\n' \"$?\" > \"$RESULT\"\n"
        + "exec 1>&- 2>&-\n"
        + "while :; do sleep 1; done\n";

    private static async Task<int> WaitForCommandResultAsync(Process process, string resultPath, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(resultPath) && int.TryParse(await File.ReadAllTextAsync(resultPath, cancellationToken).ConfigureAwait(false), out var result))
            {
                return result;
            }
            if (process.HasExited)
            {
                throw new InvalidOperationException($"命令包装进程提前退出，退出码 {process.ExitCode}");
            }
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void AppendCapturedOutput(StringBuilder builder, string title, OutputCapture capture, string encodingName, int characterBudget)
    {
        if (capture.Count == 0 && !capture.Truncated)
        {
            return;
        }
        var content = capture.Content;
        var bom = TextEncodingResolver.DetectBom(content);
        var encoding = TextEncodingResolver.ResolveForWrite(bom.EncodingName ?? encodingName);
        var body = content[bom.PreambleLength..];
        string text;
        int consumed;
        try
        {
            text = DecodeCompletePrefix(body, encoding, characterBudget, capture.Truncated, out consumed);
        }
        catch (DecoderFallbackException)
        {
            var lenient = TextEncodingResolver.ResolveLenient(bom.EncodingName ?? encodingName) ?? TextEncodingResolver.LenientUtf8;
            text = DecodeCompletePrefix(body, lenient, characterBudget, allowIncompleteTail: false, out consumed);
        }
        builder.AppendLine($"--- {title} ---");
        builder.AppendLine(text);
        if (capture.Truncated || consumed < body.Length)
        {
            builder.AppendLine("[输出已截断，已保留预算内的前缀，其余输出已排空]");
        }
    }

    private static string DecodeCompletePrefix(ReadOnlySpan<byte> content, Encoding encoding,
        int characterBudget, bool allowIncompleteTail, out int consumed)
    {
        consumed = 0;
        if (content.IsEmpty)
        {
            return string.Empty;
        }
        var limit = Math.Max(2, characterBudget);
        var characters = ArrayPool<char>.Shared.Rent(limit);
        try
        {
            int charactersUsed;
            try
            {
                encoding.GetDecoder().Convert(content, characters.AsSpan(0, limit), flush: true,
                    out consumed, out charactersUsed, out _);
            }
            catch (DecoderFallbackException exception) when (allowIncompleteTail && exception.Index >= Math.Max(0, content.Length - 4))
            {
                // 缺失的尾字节留给下一页；不得把它们算入 nextOffset。
                var completeLength = Math.Clamp(exception.Index, 0, content.Length);
                if (completeLength == 0)
                {
                    consumed = 0;
                    return string.Empty;
                }
                encoding.GetDecoder().Convert(content[..completeLength], characters.AsSpan(0, limit), flush: true,
                    out consumed, out charactersUsed, out _);
            }
            // 代码页 Decoder.Convert 可能把下一个字符的前导字节计入 bytesUsed，
            // 但该字节仍留在 Decoder 内部。分页只能提交可独立解码的完整前缀。
            while (consumed > 0)
            {
                try
                {
                    var completeCharacters = encoding.GetCharCount(content[..consumed]);
                    if (completeCharacters <= charactersUsed)
                    {
                        charactersUsed = completeCharacters;
                        break;
                    }
                    consumed--;
                }
                catch (DecoderFallbackException exception) when (exception.Index >= Math.Max(0, consumed - 4))
                {
                    consumed = Math.Clamp(exception.Index, 0, consumed - 1);
                }
            }
            if (consumed == 0)
            {
                charactersUsed = 0;
            }
            return new string(characters, 0, charactersUsed);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(characters);
        }
    }

    private static string CommandSummary(string command)
    {
        const int limit = 256;
        var length = Math.Min(limit, command.Length);
        if (length < command.Length && length > 0 && char.IsHighSurrogate(command[length - 1]))
        {
            length--;
        }
        return length < command.Length ? command[..length] + "…" : command;
    }

    private sealed class OutputCapture(int limit)
    {
        private byte[]? _prefix;
        public int Count { get; private set; }
        public bool Truncated { get; private set; }
        public ReadOnlySpan<byte> Content => _prefix is null ? ReadOnlySpan<byte>.Empty : _prefix.AsSpan(0, Count);

        public async Task DrainAsync(Stream stream, CancellationToken cancellationToken)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return;
                    }
                    var retained = Math.Min(read, limit - Count);
                    if (retained > 0)
                    {
                        _prefix ??= GC.AllocateUninitializedArray<byte>(limit);
                        buffer.AsSpan(0, retained).CopyTo(_prefix.AsSpan(Count));
                        Count += retained;
                    }
                    Truncated |= retained < read;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 进程组已终止后才取消读端，捕获到的前缀仍可返回。
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static bool TryReadGroupIdentity(string identityPath, out ProcessGroupIdentity identity)
    {
        identity = default;
        try
        {
            var fields = File.ReadAllText(identityPath).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 2 && int.TryParse(fields[0], out var processId) && processId > 1)
            {
                identity = new ProcessGroupIdentity(processId, fields[1]);
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 提交取消可能早于锚点发布元数据，此时由仍存活的启动进程回收其子树。
        }
        return false;
    }

    private static bool IsSameProcessGroup(ProcessGroupIdentity identity)
    {
        var leaderPath = $"/proc/{identity.ProcessId}/stat";
        try
        {
            if (!MatchesProcessGroup(File.ReadAllText(leaderPath), identity, leader: true, out var live))
            {
                return false;
            }
            if (live)
            {
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 身份不可读时不能猜测；只有组长确已消失才允许以原会话的活成员确认。
            if (File.Exists(leaderPath))
            {
                return false;
            }
        }

        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out _))
            {
                continue;
            }
            try
            {
                if (MatchesProcessGroup(File.ReadAllText(Path.Combine(directory, "stat")), identity,
                    leader: false, out var live) && live)
                {
                    return true;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // /proc 成员可在扫描过程中退出。
            }
        }
        return false;
    }

    private static bool MatchesProcessGroup(ReadOnlySpan<char> stat, ProcessGroupIdentity identity,
        bool leader, out bool live)
    {
        live = false;
        var close = stat.LastIndexOf(')');
        if (close < 0 || identity.ProcessId <= 1)
        {
            return false;
        }
        var fields = stat[(close + 1)..].Trim();
        Span<Range> ranges = stackalloc Range[21];
        if (fields.Split(ranges, ' ', StringSplitOptions.RemoveEmptyEntries) <= 19
            || !int.TryParse(fields[ranges[2]], out var groupId) || groupId != identity.ProcessId
            || !int.TryParse(fields[ranges[3]], out var sessionId) || sessionId != identity.ProcessId)
        {
            return false;
        }
        live = fields[ranges[0]][0] is not ('Z' or 'X');
        return leader ? fields[ranges[19]].SequenceEqual(identity.StartTime)
            : ulong.TryParse(fields[ranges[19]], out var memberStart)
                && ulong.TryParse(identity.StartTime, out var recordedStart) && memberStart >= recordedStart;
    }

    private static bool KillProcessGroup(ProcessGroupIdentity identity, string reason)
    {
        return SignalProcessGroup(identity, 9, reason);
    }

    private static bool SignalProcessGroup(ProcessGroupIdentity identity, int signal, string reason)
    {
        if (!IsSameProcessGroup(identity))
        {
            return true;
        }
        if (KillUnix(-identity.ProcessId, signal) != 0 && Marshal.GetLastPInvokeError() != 3)
        {
            AuditLogger.Warn($"{reason}失败 pgid={identity.ProcessId} errno={Marshal.GetLastPInvokeError()}");
            return false;
        }
        return true;
    }

    private static bool TryReadBackgroundIdentity(string directory, out ProcessGroupIdentity identity, bool requireReady = false)
    {
        identity = default;
        try
        {
            if (int.TryParse(File.ReadAllText(Path.Combine(directory, "pid")).Trim(), out var processId) && processId > 1)
            {
                var startTime = File.ReadAllText(Path.Combine(directory, "starttime")).Trim();
                if (startTime.Length > 0 && startTime.All(char.IsAsciiDigit))
                {
                    if (requireReady && File.ReadAllText(Path.Combine(directory, "watchdog-ready")).Trim() != $"{processId} {startTime}")
                    {
                        return false;
                    }
                    identity = new ProcessGroupIdentity(processId, startTime);
                    return true;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 提交确认必须等原子 ready 文件；终止清理仍可提前定位启动中的锚点。
        }
        return false;
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillUnix(int processId, int signal);

    private void RememberBackgroundJob(string directory, ProcessGroupIdentity identity, CancellationToken cancellationToken)
    {
        lock (_backgroundSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_backgroundStopped)
            {
                throw new OperationCanceledException("备用通道服务正在退出", _serviceCancellationToken);
            }
            _backgroundJobs[directory] = identity;
            _backgroundTimer ??= new Timer(PruneBackgroundJobs, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    private void PruneBackgroundJobs(object? state)
    {
        foreach (var (directory, identity) in _backgroundJobs)
        {
            if (!IsSameProcessGroup(identity))
            {
                _backgroundJobs.TryRemove(directory, out _);
            }
        }
    }

    private void StopBackgroundJobs()
    {
        try
        {
            KeyValuePair<string, ProcessGroupIdentity>[] jobs;
            lock (_backgroundSync)
            {
                if (_backgroundStopped)
                {
                    return;
                }
                _backgroundStopped = true;
                _backgroundTimer?.Dispose();
                _backgroundTimer = null;
                jobs = _backgroundJobs.ToArray();
                _backgroundJobs.Clear();
            }
            if (!_config.KillJobsOnExit)
            {
                return;
            }
            foreach (var (directory, identity) in jobs)
            {
                try
                {
                    // 只发整组 KILL，不逐任务等待 TTL 或管道。
                    if (KillProcessGroup(identity, "备用通道退出清理"))
                    {
                        AuditLogger.Info($"备用通道退出清理 job={Path.GetFileName(directory)} pgid={identity.ProcessId}");
                    }
                }
                catch (Exception exception)
                {
                    AuditLogger.Warn($"备用通道退出清理失败 job={Path.GetFileName(directory)} pgid={identity.ProcessId}: {exception.Message}");
                }
            }
        }
        catch (Exception exception)
        {
            // CancellationToken 回调不得向 shutdown.Cancel 传播异常。
            AuditLogger.Warn($"备用通道退出清理失败: {exception.Message}");
        }
    }

    public void Dispose()
    {
        StopBackgroundJobs();
        _serviceStopping.Dispose();
    }
}
