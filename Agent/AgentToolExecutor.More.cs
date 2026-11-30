using System.Diagnostics;
using System.Text;
using RemoteFs.Common;
using RemoteFs.Config;
using RemoteFs.Mcp;
using RemoteFs.Services;

namespace RemoteFs.Agent;

internal sealed partial class AgentToolExecutor
{
    private string Move(ToolCallContext context)
    {
        var source = Prepare(context.RequireString("source"), mustExist: true);
        var destination = Prepare(context.RequireString("destination"), mustExist: false);
        var overwrite = context.GetBool("overwrite");
        if (Exists(destination) && !overwrite)
        {
            throw new InvalidOperationException($"目标路径 {destination} 已存在。如需覆盖请设置 overwrite=true。");
        }

        if (overwrite && File.Exists(destination) && !IsSymlink(destination))
        {
            File.Delete(destination);
        }

        if (Directory.Exists(source) && !IsSymlink(source))
        {
            Directory.Move(source, destination);
        }
        else
        {
            File.Move(source, destination, overwrite);
        }

        return $"已将 {source} 移动到 {destination}";
    }

    private string Copy(ToolCallContext context)
    {
        var source = Prepare(context.RequireString("source"), mustExist: true);
        var destination = Prepare(context.RequireString("destination"), mustExist: false);
        var recursive = context.GetBool("recursive", true);
        if (Directory.Exists(source) && !IsSymlink(source))
        {
            if (!recursive)
            {
                throw new InvalidOperationException($"源路径 {source} 是目录，需要 recursive=true 才能复制");
            }

            CopyDirectory(source, destination, 0);
        }
        else
        {
            CopyFile(source, destination);
        }

        return $"已将 {source} 复制到 {destination}";
    }

    private string Chmod(ToolCallContext context)
    {
        var path = Prepare(context.RequireString("path"), mustExist: true);
        var permissionsText = context.RequireString("permissions");
        if (!TryParseOctal(permissionsText, out var mode))
        {
            throw new ArgumentException($"权限值 '{permissionsText}' 不是合法的八进制权限，示例：644、755");
        }

        AgentFileOwnership.ApplyMode(path, mode);
        var octal = Convert.ToString(mode, 8).PadLeft(3, '0');
        return $"已将 {path} 权限修改为 {octal}";
    }

    private string Symlink(ToolCallContext context)
    {
        var target = Prepare(context.RequireString("target"), mustExist: false);
        var linkPath = Prepare(context.RequireString("linkPath"), mustExist: false);
        if (Exists(linkPath))
        {
            throw new InvalidOperationException($"链接路径 {linkPath} 已存在");
        }

        File.CreateSymbolicLink(linkPath, target);
        return $"已创建符号链接 {linkPath} -> {target}";
    }

    private string Search(ToolCallContext context)
    {
        var path = Prepare(context.RequireString("path"), mustExist: true);
        var pattern = context.RequireString("pattern");
        var filePattern = context.GetString("filePattern");
        var comparison = context.GetBool("caseSensitive")
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        var maxResults = Math.Clamp(context.GetInt("maxResults") ?? 50, 1, _config.MaxSearchResults);
        var recursive = context.GetBool("recursive", true);
        var encodingName = ResolveEncoding(context);
        var builder = new StringBuilder();
        var matches = 0;
        var skipped = 0;
        foreach (var file in EnumerateFiles(path, recursive, filePattern))
        {
            if (matches >= maxResults)
            {
                break;
            }

            try
            {
                // 解码要宽松：非法字节用替换字符兜住，一个坏文件不该让整次搜索失败
                var decoding = TextEncodingResolver.ResolveLenient(encodingName) ?? TextEncodingResolver.LenientUtf8;
                using var reader = new StreamReader(file, decoding, detectEncodingFromByteOrderMarks: true);
                var number = 0;
                while (reader.ReadLine() is { } line)
                {
                    number++;
                    if (!line.Contains(pattern, comparison))
                    {
                        continue;
                    }

                    builder.AppendLine($"{file}:{number}: {line.Trim()}");
                    matches++;
                    if (matches >= maxResults)
                    {
                        break;
                    }
                }
            }
            catch (Exception exception)
            {
                skipped++;
                AuditLogger.Warn($"备用通道搜索跳过文件 {file}: {exception.Message}");
            }
        }

        if (matches == 0)
        {
            return skipped > 0
                ? $"在 {path} 中没有找到 \"{pattern}\"（已跳过 {skipped} 个无法读取的文件）"
                : $"在 {path} 中没有找到 \"{pattern}\"";
        }

        if (matches >= maxResults)
        {
            builder.AppendLine($"[已达到结果上限 {maxResults}]");
        }

        if (skipped > 0)
        {
            builder.AppendLine($"[已跳过 {skipped} 个无法读取的文件]");
        }

        return Truncate(builder.ToString());
    }

    private string Tree(ToolCallContext context)
    {
        var path = Prepare(context.RequireString("path"), mustExist: true);
        var depth = Math.Clamp(context.GetInt("depth") ?? 2, 1, _config.MaxTreeDepth);
        var builder = new StringBuilder();
        builder.AppendLine(path);
        var count = 0;
        AppendTree(path, builder, 1, depth, ref count);
        if (count >= _config.MaxListEntries)
        {
            builder.AppendLine($"[条目数达到上限 {_config.MaxListEntries}，未继续展开]");
        }

        return Truncate(builder.ToString());
    }

    private (bool Ok, string Text) ExecuteCommand(ToolCallContext context, CancellationToken cancellationToken)
    {
        var command = context.RequireString("command");
        var guardHost = _allowEverything ? new HostProfile { Name = "local" } : _localHost;
        _guard.EnsureCommandAllowed(guardHost, command);
        if (context.GetBool("background"))
        {
            return (true, StartBackground(context, command, cancellationToken));
        }

        return RunForegroundAsync(context, command, cancellationToken).GetAwaiter().GetResult();
    }

    private string StartBackground(ToolCallContext context, string command, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new InvalidOperationException("备用通道后台任务需要 Linux 独立进程组支持");
        }
        using var submission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _serviceCancellationToken);
        submission.Token.ThrowIfCancellationRequested();
        var ttlSeconds = (int)Math.Clamp((long)(context.GetInt("ttlMinutes") ?? _config.BackgroundJobTtlMinutes) * 60, 60, 86_400);
        var jobRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".remote-fs", "jobs");
        var jobId = $"job-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
        var directory = Path.Combine(jobRoot, jobId);
        var shell = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
        ProcessGroupLauncher.EnsureAvailableLocally();
        const bool useSetsid = true;
        var encodingName = ResolveEncoding(context);
        EnsureSupportedEncoding(encodingName);
        Directory.CreateDirectory(directory);
        // 脚本与命令恒用 UTF-8，只有 out / err 跟随指定编码。
        File.WriteAllText(Path.Combine(directory, "cmd"), command + "\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(directory, "run.sh"), RemoteJobScripts.BuildRunScript(directory, shell, useSetsid), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(directory, "watchdog.sh"), RemoteJobScripts.BuildWatchdogScript(directory, ttlSeconds), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(directory, "encoding"), encodingName + "\n", new UTF8Encoding(false));

        var launch = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        launch.ArgumentList.Add("-c");
        launch.ArgumentList.Add(RemoteJobScripts.BuildLaunchCommand(directory, useSetsid));
        using var process = Process.Start(launch) ?? throw new InvalidOperationException("无法启动后台任务");
        var committed = false;
        try
        {
            var elapsed = Stopwatch.StartNew();
            ProcessGroupIdentity identity;
            while (!TryReadBackgroundIdentity(directory, out identity, requireReady: true))
            {
                submission.Token.ThrowIfCancellationRequested();
                if (elapsed.ElapsedMilliseconds >= 5_000 || File.Exists(Path.Combine(directory, "exit")))
                {
                    throw new InvalidOperationException($"后台任务未能完成独立看护就绪握手 job={jobId}");
                }
                Thread.Sleep(20);
            }
            RememberBackgroundJob(directory, identity, submission.Token);
            committed = true;
            AuditLogger.Info($"备用通道后台任务已提交 job={jobId} pgid={identity.ProcessId} ttl={ttlSeconds}");
            return $"任务已提交: {jobId}{Environment.NewLine}任务目录: {directory}{Environment.NewLine}后续: 用 remote_job_status 拉取输出，用 remote_job_kill 终止。";
        }
        finally
        {
            if (!committed)
            {
                // 即使取消早于 pid 发布，迟启动的包装器也不能再执行用户命令。
                File.WriteAllText(Path.Combine(directory, "cancelled"), "1\n", new UTF8Encoding(false));
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                var cleanup = Stopwatch.StartNew();
                ProcessGroupIdentity identity;
                while (!TryReadBackgroundIdentity(directory, out identity) && cleanup.ElapsedMilliseconds < 1_000)
                {
                    Thread.Sleep(20);
                }
                if (identity.ProcessId > 1)
                {
                    KillProcessGroup(identity, "后台任务提交失败清理");
                }
            }
        }
    }

    private string JobStatus(ToolCallContext context)
    {
        var directory = JobDirectory(context.RequireString("jobId"));
        var stdoutOffset = context.GetLong("stdoutOffset") ?? 0;
        var stderrOffset = context.GetLong("stderrOffset") ?? 0;
        if (stdoutOffset < 0 || stderrOffset < 0)
        {
            throw new ArgumentException("stdoutOffset 和 stderrOffset 不能为负数");
        }

        var encodingName = ResolveJobEncoding(directory, context.GetString("encoding"));
        EnsureSupportedEncoding(encodingName);
        var exitPath = Path.Combine(directory, "exit");
        var finished = File.Exists(exitPath);
        var state = DescribeJobState(directory);
        // 极小预算仍保留控制元数据与一个完整 Unicode 字符，不能截掉 nextOffsets。
        const int metadataBudget = 256;
        var characterBudget = (int)Math.Max(4L, (long)_config.MaxOutputCharacters - metadataBudget);
        var stdout = ReadFromOffset(Path.Combine(directory, "out"), stdoutOffset, encodingName,
            characterBudget / 2, finished);
        var stderr = ReadFromOffset(Path.Combine(directory, "err"), stderrOffset, encodingName,
            characterBudget - characterBudget / 2, finished);
        var builder = new StringBuilder();
        builder.AppendLine($"状态: {state}");
        builder.AppendLine("--- 标准输出 ---");
        builder.AppendLine(stdout.Text);
        builder.AppendLine($"nextStdoutOffset: {stdout.NextOffset}");
        builder.AppendLine("--- 标准错误 ---");
        builder.AppendLine(stderr.Text);
        builder.AppendLine($"nextStderrOffset: {stderr.NextOffset}");
        if (stdout.HasMore || stderr.HasMore)
        {
            builder.AppendLine("[输出未读完，请使用上述 nextOffsets 继续读取]");
        }
        // 分页偏移必须与实际展示的内容一致，不能再从响应末尾截断。
        return builder.ToString();
    }

    private static string DescribeJobState(string directory)
    {
        var reason = File.Exists(Path.Combine(directory, "timeout")) ? "已超时终止"
            : File.Exists(Path.Combine(directory, "terminated")) ? "已手动终止" : null;
        var exitPath = Path.Combine(directory, "exit");
        if (File.Exists(exitPath))
        {
            return $"{reason ?? "已结束"}（退出码 {File.ReadAllText(exitPath).Trim()}）";
        }
        return reason ?? "运行中";
    }

    /// <summary>
    /// 任务输出的编码以任务目录里记录的为准，工具参数可以做单次覆盖。
    /// 记录文件是事实来源，MCP 重启后接管遗留任务仍知道该用什么解码。
    /// </summary>
    private static string ResolveJobEncoding(string directory, string? overrideName)
    {
        if (!string.IsNullOrWhiteSpace(overrideName))
        {
            return TextEncodingResolver.Normalize(overrideName);
        }

        var encodingPath = Path.Combine(directory, "encoding");
        if (File.Exists(encodingPath))
        {
            var recorded = File.ReadAllText(encodingPath).Trim();
            if (!string.IsNullOrEmpty(recorded))
            {
                return TextEncodingResolver.Normalize(recorded);
            }
        }

        return TextEncodingResolver.Normalize("utf-8");
    }

    private string JobList(ToolCallContext context)
    {
        var jobRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".remote-fs", "jobs");
        if (!Directory.Exists(jobRoot))
        {
            return "没有任务";
        }

        var limit = Math.Clamp(context.GetInt("limit") ?? 20, 1, 200);
        var includeFinished = context.GetBool("includeFinished", true);
        var entries = new DirectoryInfo(jobRoot).EnumerateDirectories()
            .OrderByDescending(item => item.LastWriteTimeUtc)
            .Where(item => includeFinished || !File.Exists(Path.Combine(item.FullName, "exit")))
            .Take(limit)
            .ToList();
        if (entries.Count == 0)
        {
            return "没有符合条件的任务";
        }

        var builder = new StringBuilder();
        foreach (var entry in entries)
        {
            builder.AppendLine($"{entry.Name}  {DescribeJobState(entry.FullName)}");
        }

        return builder.ToString().TrimEnd();
    }

    private string JobKill(ToolCallContext context)
    {
        var directory = JobDirectory(context.RequireString("jobId"));
        if (!TryReadBackgroundIdentity(directory, out var identity))
        {
            throw new InvalidOperationException("任务没有可用的 pid/starttime 记录");
        }
        if (!IsSameProcessGroup(identity))
        {
            _backgroundJobs.TryRemove(directory, out _);
            return $"任务 {Path.GetFileName(directory)} 已结束或 pid 已复用，未发送信号";
        }
        if (!context.GetBool("force"))
        {
            if (!SignalProcessGroup(identity, 15, "后台任务 TERM"))
            {
                throw new InvalidOperationException("发送 TERM 失败，请检查服务端日志");
            }
            var elapsed = Stopwatch.StartNew();
            while (IsSameProcessGroup(identity) && elapsed.ElapsedMilliseconds < 3_000)
            {
                Thread.Sleep(50);
            }
        }
        if (!KillProcessGroup(identity, "后台任务 KILL"))
        {
            throw new InvalidOperationException("发送 KILL 失败，请检查服务端日志");
        }
        File.WriteAllText(Path.Combine(directory, "terminated"), DateTime.UtcNow.ToString("O"), new UTF8Encoding(false));
        _backgroundJobs.TryRemove(directory, out _);
        AuditLogger.Info($"备用通道任务已终止 job={Path.GetFileName(directory)} pgid={identity.ProcessId}");
        return $"已终止任务 {Path.GetFileName(directory)}";
    }

    private void CopyFile(string source, string destination)
    {
        var parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var snapshot = AgentFileOwnership.Capture(source);
        File.Copy(source, destination, overwrite: true);
        AgentFileOwnership.Restore(destination, snapshot);
    }

    private void CopyDirectory(string source, string destination, int depth)
    {
        if (depth > 64)
        {
            throw new InvalidOperationException("目录层级过深");
        }

        Directory.CreateDirectory(destination);
        AgentFileOwnership.Restore(destination, AgentFileOwnership.Capture(source));
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            var name = Path.GetFileName(entry);
            var target = Path.Combine(destination, name);
            if (IsSymlink(entry))
            {
                continue;
            }

            if (Directory.Exists(entry))
            {
                CopyDirectory(entry, target, depth + 1);
            }
            else
            {
                CopyFile(entry, target);
            }
        }
    }

    private void AppendTree(string path, StringBuilder builder, int level, int depth, ref int count)
    {
        if (level > depth || count >= _config.MaxListEntries || !Directory.Exists(path))
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(path).OrderBy(item => item, StringComparer.Ordinal))
        {
            if (count >= _config.MaxListEntries)
            {
                return;
            }

            count++;
            var name = Path.GetFileName(entry);
            builder.AppendLine($"{new string(' ', level * 2)}{name}{(Directory.Exists(entry) ? "/" : string.Empty)}");
            if (Directory.Exists(entry) && !IsSymlink(entry))
            {
                AppendTree(entry, builder, level + 1, depth, ref count);
            }
        }
    }

    private IEnumerable<string> EnumerateFiles(string path, bool recursive, string? filePattern)
    {
        if (File.Exists(path) && !Directory.Exists(path))
        {
            yield return path;
            yield break;
        }

        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        foreach (var file in Directory.EnumerateFiles(path, "*", option))
        {
            if (IsSymlink(file))
            {
                continue;
            }

            if (filePattern is not null
                && !System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(filePattern, Path.GetFileName(file)))
            {
                continue;
            }

            yield return file;
        }
    }

    private static string JobDirectory(string jobId)
    {
        if (jobId.Length == 0 || jobId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            throw new ArgumentException("任务编号不合法");
        }

        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".remote-fs",
            "jobs",
            jobId);
        if (!Directory.Exists(directory))
        {
            throw new InvalidOperationException($"找不到任务 {jobId}");
        }

        return directory;
    }

    /// <summary>
    /// 从指定字节偏移读取输出，并按任务记录的编码解码。
    /// 返回的偏移按实际消耗的字节数推进，与 SSH 路径的语义一致，
    /// 否则 GBK 输出会算错位置导致重复读取或漏读。
    /// </summary>
    private (string Text, long NextOffset, bool HasMore) ReadFromOffset(
        string path, long offset, string encodingName, int characterBudget, bool finished)
    {
        if (!File.Exists(path))
        {
            return (string.Empty, offset, false);
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (offset >= stream.Length)
        {
            return (string.Empty, offset, false);
        }

        Span<byte> header = stackalloc byte[4];
        var headerLength = stream.Read(header);
        var bom = TextEncodingResolver.DetectBom(header[..headerLength]);
        var encoding = TextEncodingResolver.ResolveForWrite(bom.EncodingName ?? encodingName);
        var byteBudget = Math.Max(1, _config.MaxReadBytes);
        var content = new byte[(int)Math.Min(byteBudget, stream.Length - offset)];
        stream.Position = offset;
        var count = stream.ReadAtLeast(content, content.Length, throwOnEndOfStream: false);
        if (offset == 0 && count < bom.PreambleLength)
        {
            throw new InvalidOperationException($"MaxReadBytes={byteBudget} 不足以读取 {path} 的完整 BOM");
        }
        var preambleLength = offset == 0 ? bom.PreambleLength : 0;
        var moreExpected = !finished || offset + count < stream.Length;
        try
        {
            var text = DecodeCompletePrefix(content.AsSpan(preambleLength, count - preambleLength),
                encoding, characterBudget, moreExpected, out var consumed);
            if (consumed == 0 && count > preambleLength && offset + count < stream.Length)
            {
                throw new InvalidOperationException($"MaxReadBytes={byteBudget} 不足以读取一个完整字符 path={path} offset={offset}");
            }
            var nextOffset = offset + preambleLength + consumed;
            return (text, nextOffset, nextOffset < stream.Length);
        }
        catch (DecoderFallbackException exception)
        {
            AuditLogger.Warn($"备用任务日志解码失败 path={path} offset={offset} encoding={encodingName}: {exception.Message}");
            return ($"[无法按 {encodingName} 解码，{count} 字节]", offset + count, offset + count < stream.Length);
        }
    }

    private static bool Exists(string path)
    {
        return File.Exists(path) || Directory.Exists(path) || IsSymlink(path);
    }
}
