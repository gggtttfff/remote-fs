using RemoteFs.Common;

namespace RemoteFs.Services;

/// <summary>
/// 远程任务脚本生成器。
/// 所有脚本一律用 \n 拼接并显式写入，绝不用 AppendLine：
/// Windows 上生成的 CRLF 会让远端的 sh 解析失败。
/// </summary>
public static class RemoteJobScripts
{
    /// <summary>
    /// 包装进程保持存活，直到看护进程清理整个独立进程组并写入退出码。
    /// 相对路径仍相对于登录目录，与 remote_exec 的前台语义一致。
    /// </summary>
    public static string BuildRunScript(string jobDirectory, string shellPath, bool useSetsid)
    {
        var job = ShellQuoting.Quote(jobDirectory);
        var shell = ShellQuoting.Quote(shellPath);
        var watchdog = DetachedShell("\"$JOB/watchdog.sh\"", useSetsid);
        var lines = new[]
        {
            "#!/bin/sh",
            "# 由 remote-fs 生成；pid 是独立进程组的存活锚点",
            $"JOB={job}",
            $"SHELL_PATH={shell}",
            "exec >\"$JOB/out\" 2>\"$JOB/err\"",
            "IFS= read -r STAT < /proc/$$/stat || exit 125",
            "set -- ${STAT##*) }",
            "if [ \"$3\" != \"$$\" ]; then echo '无法创建独立任务进程组' >&2; echo 125 > \"$JOB/exit\"; exit 125; fi",
            "shift 19",
            "EXPECTED_READY=\"$$ $1\"",
            "printf '%s\\n' \"$1\" > \"$JOB/starttime\"",
            "printf '%s\\n' \"$$\" > \"$JOB/pid\"",
            "startup_failed() {",
            "  trap '' TERM INT HUP",
            "  printf '%s\\n' '任务看护未就绪，已终止启动' >&2",
            "  printf '%s\\n' \"$1\" > \"$JOB/exit\"",
            "  kill -KILL -\"$$\" 2>/dev/null",
            "  exit \"$1\"",
            "}",
            "trap 'startup_failed 143' TERM HUP",
            "trap 'startup_failed 130' INT",
            $"{watchdog} </dev/null >/dev/null 2>&1 &",
            "READY_ATTEMPTS=0",
            "while :; do",
            "  if IFS= read -r READY 2>/dev/null < \"$JOB/watchdog-ready\" && [ \"$READY\" = \"$EXPECTED_READY\" ]; then break; fi",
            "  [ ! -f \"$JOB/cancelled\" ] || startup_failed 143",
            "  [ ! -f \"$JOB/exit\" ] || startup_failed 125",
            "  [ \"$READY_ATTEMPTS\" -lt 50 ] || startup_failed 125",
            "  READY_ATTEMPTS=$((READY_ATTEMPTS+1))",
            "  sleep 0.1",
            "done",
            "finish() {",
            "  trap '' TERM INT HUP",
            "  [ -s \"$JOB/result\" ] || printf '%s\\n' \"$1\" > \"$JOB/result\"",
            "  exec 1>&- 2>&-",
            "  while :; do sleep 1; done",
            "}",
            "trap 'finish 143' TERM HUP",
            "trap 'finish 130' INT",
            "[ ! -f \"$JOB/cancelled\" ] || finish 143",
            "\"$SHELL_PATH\" \"$JOB/cmd\" &",
            "COMMAND_PID=$!",
            "wait \"$COMMAND_PID\"",
            "finish \"$?\""
        };
        return string.Join("\n", lines) + "\n";
    }

    /// <summary>
    /// 看护进程位于任务组外；正常完成、超时和手动终止都先清理组，再公布退出码。
    /// </summary>
    public static string BuildWatchdogScript(string jobDirectory, int ttlSeconds)
    {
        var job = ShellQuoting.Quote(jobDirectory);
        var deadline = Math.Max(1, ttlSeconds);

        var lines = new[]
        {
            "#!/bin/sh",
            $"JOB={job}",
            $"END=$(( $(date +%s) + {deadline} ))",
            "WATCHED_PID=$(cat \"$JOB/pid\" 2>/dev/null)",
            "EXPECTED_START=$(cat \"$JOB/starttime\" 2>/dev/null)",
            IdentityGuard,
            "IFS= read -r OWN_STAT < /proc/$$/stat || exit 125",
            "set -- ${OWN_STAT##*) }",
            "if [ \"$3\" != \"$$\" ] || [ \"$3\" = \"$WATCHED_PID\" ] || [ \"$4\" != \"$$\" ]; then echo '任务看护未脱离任务进程组' >&2; echo 125 > \"$JOB/exit\"; exit 125; fi",
            "same_process || { [ -f \"$JOB/exit\" ] || echo 137 > \"$JOB/exit\"; exit 0; }",
            "printf '%s %s\\n' \"$WATCHED_PID\" \"$EXPECTED_START\" > \"$JOB/watchdog-ready.tmp\" && mv -f \"$JOB/watchdog-ready.tmp\" \"$JOB/watchdog-ready\" || exit 125",
            "while :; do",
            "  if ! same_process; then",
            "    [ -f \"$JOB/exit\" ] || echo 137 > \"$JOB/exit\"",
            "    exit 0",
            "  fi",
            "  if [ -s \"$JOB/result\" ]; then RESULT=$(cat \"$JOB/result\"); break; fi",
            "  case $WATCHED_STATE in Z|X|gone) RESULT=137; break;; esac",
            "  if [ \"$(date +%s)\" -ge \"$END\" ]; then touch \"$JOB/timeout\"; RESULT=124; break; fi",
            "  sleep 1",
            "done",
            "if same_process; then kill -TERM -\"$WATCHED_PID\" 2>/dev/null || echo \"任务组 TERM 失败 pgid=$WATCHED_PID\" >> \"$JOB/err\"; fi",
            "sleep 0.2",
            "if same_process; then",
            "  if ! kill -KILL -\"$WATCHED_PID\" 2>/dev/null && same_process; then echo \"任务组 KILL 失败 pgid=$WATCHED_PID\" >> \"$JOB/err\"; exit 125; fi",
            "fi",
            "printf '%s\\n' \"$RESULT\" > \"$JOB/exit\""
        };
        return string.Join("\n", lines) + "\n";
    }

    /// <summary>
    /// 启动脚本的 shell 片段：整个任务脱离当前会话，SSH 通道关闭不会波及它
    /// </summary>
    public static string BuildLaunchCommand(string jobDirectory, bool useSetsid)
    {
        var job = ShellQuoting.Quote(jobDirectory);
        var launcher = DetachedShell($"{job}/run.sh", useSetsid);
        return $"mkdir -p {job} && {launcher} </dev/null >/dev/null 2>&1 &";
    }

    /// <summary>
    /// 终止独立任务组；每次发信号前校验记录身份，僵尸组长仍可证明组归属。
    /// </summary>
    public static string BuildKillCommand(int processGroupId, string recordedStartTime, bool force)
    {
        if (processGroupId <= 1)
        {
            throw new ArgumentOutOfRangeException(nameof(processGroupId));
        }
        if (string.IsNullOrEmpty(recordedStartTime) || !recordedStartTime.All(char.IsAsciiDigit))
        {
            throw new ArgumentException("缺少有效的进程启动时间", nameof(recordedStartTime));
        }

        var signal = force ? string.Empty
            : "signal_group TERM || exit 1; sleep 3; ";
        return $"WATCHED_PID={processGroupId}; EXPECTED_START={ShellQuoting.Quote(recordedStartTime)}; "
            + IdentityGuard + "\n"
            + "same_process || { echo '任务组身份已变化，未发送信号' >&2; exit 1; }; "
            + "signal_group() { if same_process; then "
            + "kill -\"$1\" -\"$WATCHED_PID\" 2>/dev/null || { "
            + "if same_process; then echo \"任务组信号失败 pgid=$WATCHED_PID signal=$1\" >&2; return 1; fi; }; fi; }; "
            + signal + "signal_group KILL || exit 1; echo killed";
    }

    /// <summary>
    /// 在服务器上等退出码文件出现，1 次往返拿结果。
    /// 文件一出现就立刻返回，客户端不必再轮询。
    /// </summary>
    public static string BuildWaitForExitCommand(string exitPath)
    {
        var exit = ShellQuoting.Quote(exitPath);
        return $"while [ ! -f {exit} ]; do sleep 0.2; done; cat {exit}";
    }

    /// <summary>
    /// 等待 pid 与看护就绪握手匹配，1 次往返拿到可安全终止的进程组号。
    /// 超时后返回非零退出码，调用方按「没起来」处理。
    /// </summary>
    public static string BuildWaitForPidCommand(string pidPath, int attempts)
    {
        var pid = ShellQuoting.Quote(pidPath);
        var directory = pidPath[..(pidPath.LastIndexOf('/') + 1)];
        var ready = ShellQuoting.Quote(directory + "watchdog-ready");
        var startTime = ShellQuoting.Quote(directory + "starttime");
        var exit = ShellQuoting.Quote(directory + "exit");
        var count = Math.Max(1, attempts);
        return $"i=0; while [ $i -lt {count} ]; do "
            + $"if [ -s {pid} ] && [ -s {ready} ]; then "
            + $"IFS= read -r PID < {pid}; IFS= read -r START < {startTime}; IFS= read -r READY < {ready}; "
            + "if [ \"$READY\" = \"$PID $START\" ]; then printf '%s\\n' \"$PID\"; exit 0; fi; fi; "
            + $"[ ! -f {exit} ] || exit 1; "
            + "i=$((i+1)); sleep 0.1; done; exit 1";
    }

    // 所有启动层都 exec 替换自身；解释器直接 setsid，不能依赖无 TTY 的作业控制。
    private static string DetachedShell(string script, bool useSetsid)
    {
        var isolated = ProcessGroupLauncher.BuildExecCommand("\"$@\"", useSetsid);
        return $"nohup sh -c {ShellQuoting.Quote(isolated)} remote-fs sh {script}";
    }

    private const string IdentityGuard = "same_process() {\n"
        + "  case $WATCHED_PID in ''|*[!0-9]*) return 1;; esac\n"
        + "  case $EXPECTED_START in ''|*[!0-9]*) return 1;; esac\n"
        + "  [ \"$WATCHED_PID\" -gt 1 ] || return 1\n"
        + "  WATCHED_STATE=gone\n"
        + "  if IFS= read -r CURRENT_STAT 2>/dev/null < /proc/\"$WATCHED_PID\"/stat; then\n"
        + "    set -- ${CURRENT_STAT##*) }\n"
        + "    WATCHED_STATE=$1\n"
        + "    [ \"$3\" = \"$WATCHED_PID\" ] && [ \"$4\" = \"$WATCHED_PID\" ] || return 1\n"
        + "    shift 19\n"
        + "    [ \"$1\" = \"$EXPECTED_START\" ] || return 1\n"
        + "    case $WATCHED_STATE in Z|X) ;; *) return 0;; esac\n"
        + "  else\n"
        + "    [ ! -e /proc/\"$WATCHED_PID\"/stat ] || return 1\n"
        + "  fi\n"
        + "  for MEMBER_PATH in /proc/[0-9]*/stat; do\n"
        + "    IFS= read -r MEMBER_STAT 2>/dev/null < \"$MEMBER_PATH\" || continue\n"
        + "    set -- ${MEMBER_STAT##*) }\n"
        + "    [ \"$3\" = \"$WATCHED_PID\" ] && [ \"$4\" = \"$WATCHED_PID\" ] || continue\n"
        + "    case $1 in Z|X) continue;; esac\n"
        + "    shift 19\n"
        + "    [ \"$1\" -ge \"$EXPECTED_START\" ] 2>/dev/null && return 0\n"
        + "  done\n"
        + "  return 1\n"
        + "}";
}

internal static class ProcessGroupLauncher
{
    private const string PythonLauncher = "import os, sys; os.setsid(); os.execvp(sys.argv[1], sys.argv[1:])";
    private const string PerlLauncher = "POSIX::setsid() == $$ or die \"setsid: $!\\n\"; "
        + "exec {$ARGV[0]} @ARGV; die \"exec: $!\\n\";";
    private static readonly string[] Launchers = ["setsid", "python3", "perl"];

    internal static string BuildExecCommand(string command, bool useSetsid = true)
    {
        var firstBranch = useSetsid
            ? $"if command -v setsid >/dev/null 2>&1; then exec setsid {command}; elif"
            : "if";
        return firstBranch
            + $" command -v python3 >/dev/null 2>&1; then exec python3 -c {ShellQuoting.Quote(PythonLauncher)} {command}; "
            + $"elif command -v perl >/dev/null 2>&1; then exec perl -MPOSIX -e {ShellQuoting.Quote(PerlLauncher)} {command}; "
            + "else printf '%s\\n' '未找到可用的 setsid、python3 或 perl，无法安全创建独立进程组' >&2; exit 125; fi";
    }

    internal static void EnsureAvailableLocally()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin";
        var directories = path.Split(Path.PathSeparator);
        foreach (var launcher in Launchers)
        {
            foreach (var directory in directories)
            {
                if (File.Exists(Path.Combine(directory.Length == 0 ? "." : directory, launcher)))
                {
                    return;
                }
            }
        }
        throw new InvalidOperationException("未找到 setsid、python3 或 perl，无法安全创建独立进程组");
    }
}