using RemoteFs.Common;
using RemoteFs.Config;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace RemoteFs.Ssh;

/// <summary>
/// SSH 连接工厂：按主机配置建立 SSH 与 SFTP 连接
/// </summary>
public sealed class SshConnectionFactory
{
    /// <summary>SFTP 单次读写的缓冲区上限。SSH 通道单包最大 64KB，再大没有意义。</summary>
    private const uint SftpBufferSizeBytes = 64 * 1024;

    private readonly AppConfig _config;

    public SshConnectionFactory(AppConfig config)
    {
        _config = config;
    }

    /// <summary>
    /// 一次 SSH 建连尝试的结果。失败时保留原始异常，由调用方分层判定，
    /// 不在此处包装成面向用户的异常。
    /// </summary>
    internal sealed record SshConnectAttempt(
        SshClient? Client,
        string? Fingerprint,
        string? ServerVersion,
        Exception? Failure);

    /// <summary>
    /// 创建并连接 SSH 客户端，指纹通过 <paramref name="fingerprint"/> 返回
    /// </summary>
    public SshClient CreateSshClient(
        HostProfile profile, out string fingerprint, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var client = new SshClient(BuildConnectionInfo(profile));
        var capture = new HostKeyCapture();
        AttachHostKeyCheck(profile, client, capture);

        try
        {
            if (cancellationToken.CanBeCanceled)
            {
                client.ConnectAsync(cancellationToken).GetAwaiter().GetResult();
            }
            else
            {
                client.Connect();
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception)
        {
            client.Dispose();
            if (cancellationToken.IsCancellationRequested)
            {
                AuditLogger.Debug($"已取消主机 {profile.Name} 的 SSH 连接 ({profile.Host}:{profile.Port})");
                throw new OperationCanceledException($"已取消主机 {profile.Name} 的 SSH 连接", exception, cancellationToken);
            }
            throw BuildConnectionFailure(profile, capture, exception);
        }

        fingerprint = FormatFingerprint(capture.Fingerprint);
        AuditLogger.Info($"已连接 {profile.Name} ({profile.Username}@{profile.Host}:{profile.Port}) 指纹 {fingerprint}");
        return client;
    }

    /// <summary>
    /// 创建并连接 SFTP 客户端
    /// </summary>
    public SftpClient CreateSftpClient(HostProfile profile)
    {
        var client = new SftpClient(BuildConnectionInfo(profile));
        client.OperationTimeout = TimeSpan.FromMilliseconds(_config.SftpOperationTimeoutMilliseconds);

        // 缓冲区默认 32KB，10 毫秒往返下传输上限约 3.2MB/s。
        // SSH 通道单包最大 64KB，用满它能接近翻倍
        client.BufferSize = SftpBufferSizeBytes;

        var capture = new HostKeyCapture();
        AttachHostKeyCheck(profile, client, capture);

        try
        {
            client.Connect();
        }
        catch (Exception exception)
        {
            client.Dispose();
            throw BuildConnectionFailure(profile, capture, exception);
        }

        return client;
    }

    /// <summary>
    /// 诊断用：尝试建立 SSH 连接，失败时返回原始异常而不是抛出，
    /// 便于上层判断失败落在哪一层。指纹与服务器版本在握手成功时一并返回。
    /// </summary>
    internal SshConnectAttempt TryCreateSshClient(HostProfile profile)
    {
        var capture = new HostKeyCapture();
        SshClient? client = null;

        try
        {
            client = new SshClient(BuildConnectionInfo(profile));
            AttachHostKeyCheck(profile, client, capture);
            client.Connect();
        }
        catch (Exception exception)
        {
            client?.Dispose();
            return new SshConnectAttempt(null, capture.Fingerprint, null, exception);
        }

        return new SshConnectAttempt(client, capture.Fingerprint, client.ConnectionInfo.ServerVersion, null);
    }

    /// <summary>
    /// 构造连接信息，按配置组装认证方式（先密钥后密码）
    /// </summary>
    private ConnectionInfo BuildConnectionInfo(HostProfile profile)
    {
        var authenticationMethods = new List<AuthenticationMethod>();

        var keyFile = LoadPrivateKey(profile);
        if (keyFile is not null)
        {
            authenticationMethods.Add(new PrivateKeyAuthenticationMethod(profile.Username, keyFile));
        }

        if (profile.Auth is AuthMethod.Password or AuthMethod.Auto)
        {
            var password = profile.ResolvePassword();
            if (!string.IsNullOrEmpty(password))
            {
                authenticationMethods.Add(new PasswordAuthenticationMethod(profile.Username, password));
            }
        }

        if (authenticationMethods.Count == 0)
        {
            throw new UnauthorizedAccessException(
                $"主机 {profile.Name} 未配置可用凭据：请提供私钥文件或密码。");
        }

        var connectionInfo = new ConnectionInfo(
            profile.Host, profile.Port, profile.Username, authenticationMethods.ToArray())
        {
            Timeout = TimeSpan.FromMilliseconds(_config.ConnectionTimeoutMilliseconds)
        };

        return connectionInfo;
    }

    /// <summary>
    /// 挂载主机密钥校验：指纹不匹配或未固化指纹时置 CanTrust=false，握手阶段即拒绝
    /// </summary>
    private static void AttachHostKeyCheck(HostProfile profile, BaseClient client, HostKeyCapture capture)
    {
        client.HostKeyReceived += (_, eventArgs) =>
        {
            capture.Fingerprint = eventArgs.FingerPrintSHA256;

            // 1.1 未配置期望指纹
            if (string.IsNullOrWhiteSpace(profile.KnownHostKeyFingerprint))
            {
                if (profile.StrictHostKeyChecking)
                {
                    // 开了强校验却没固化指纹，拒绝放行，避免出现「以为校验了其实没有」
                    capture.RejectionReason = "missing-fingerprint";
                    eventArgs.CanTrust = false;
                    return;
                }

                // 关闭强校验时按首次连接信任（TOFU），仅供内网或临时排障使用
                AuditLogger.Warn(
                    $"主机 {profile.Name} 未启用指纹校验，已按首次连接信任实际指纹 {eventArgs.FingerPrintSHA256}");
                eventArgs.CanTrust = true;
                return;
            }

            // 1.2 比对已固化的指纹（两种写法都兼容：带 SHA256: 前缀或不带）
            var matched = string.Equals(
                NormalizeFingerprint(profile.KnownHostKeyFingerprint),
                NormalizeFingerprint(eventArgs.FingerPrintSHA256),
                StringComparison.Ordinal);
            if (!matched)
            {
                capture.RejectionReason = "fingerprint-mismatch";
            }
            eventArgs.CanTrust = matched;
        };
    }

    /// <summary>
    /// 构造可读的连接失败异常：按失败落在哪一层给出对应的处置建议。
    /// 认证失败与指纹不匹配异常本身已能定位层次，不再额外拨一次 TCP；
    /// 只有连接阶段失败才做 DNS 与 TCP 探测。
    /// </summary>
    private static Exception BuildConnectionFailure(
        HostProfile profile, HostKeyCapture capture, Exception inner)
    {
        var actual = FormatFingerprint(capture.Fingerprint);

        // 1.1 认证失败：异常本身已经定位到层次，不再做 DNS/TCP 探测
        if (ConnectionDiagnostics.IsAuthenticationFailure(inner))
        {
            return new InvalidOperationException(
                ConnectionDiagnostics.FormatFailureMessage(
                    profile,
                    DiagnosticStage.Authentication,
                    inner.Message,
                    ConnectionDiagnostics.BuildAuthenticationAdvice(profile, inner),
                    $"执行 remote-fs hosts fingerprint {profile.Name} 可核对服务器指纹。"),
                inner);
        }

        // 1.2 指纹与固化值不一致
        if (capture.RejectionReason == "fingerprint-mismatch")
        {
            return new InvalidOperationException(
                ConnectionDiagnostics.FormatFailureMessage(
                    profile,
                    DiagnosticStage.HostKey,
                    $"指纹不匹配，期望 {profile.KnownHostKeyFingerprint}，实际 {actual}",
                    "服务器可能重装过或被中间人劫持，确认无误后再更新配置",
                    $"若服务器已重装，请执行 remote-fs hosts fingerprint {profile.Name} 更新配置"),
                inner);
        }

        // 1.3 开了强校验但还没固化指纹
        if (capture.RejectionReason == "missing-fingerprint")
        {
            return new InvalidOperationException(
                ConnectionDiagnostics.FormatFailureMessage(
                    profile,
                    DiagnosticStage.HostKey,
                    $"已启用 strictHostKeyChecking 但未配置 knownHostKeyFingerprint，本次握手实际指纹 {actual}",
                    "把实际指纹固化到配置里，或把该主机的 strictHostKeyChecking 设为 false",
                    $"请执行 remote-fs hosts fingerprint {profile.Name} 取到指纹填入配置后重试"),
                inner);
        }

        // 1.4 连接阶段失败：这时才做 DNS 与 3 秒 TCP 探测，把结果拼进消息
        if (ConnectionDiagnostics.IsConnectStageFailure(inner))
        {
            var finding = ConnectionDiagnostics.DiagnoseConnectStage(profile, inner);
            return new InvalidOperationException(
                ConnectionDiagnostics.FormatFailureMessage(profile, finding),
                inner);
        }

        // 1.5 无法归类
        return new InvalidOperationException(
            ConnectionDiagnostics.FormatFailureMessage(
                profile,
                DiagnosticStage.Unknown,
                inner.Message,
                "异常本身无法定位到具体层次，请结合服务端日志排查",
                null),
            inner);
    }

    /// <summary>
    /// 加载私钥，支持无口令与有口令两种情况
    /// </summary>
    private static PrivateKeyFile? LoadPrivateKey(HostProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.PrivateKeyPath))
        {
            return null;
        }

        var path = Path.GetFullPath(ExpandHome(profile.PrivateKeyPath));
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"私钥文件不存在: {path}", path);
        }

        try
        {
            return string.IsNullOrWhiteSpace(profile.PrivateKeyPassphrase)
                ? new PrivateKeyFile(path)
                : new PrivateKeyFile(path, profile.PrivateKeyPassphrase);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"私钥加载失败 ({path}): {exception.Message}。若私钥带口令，请配置 privateKeyPassphrase。", exception);
        }
    }

    /// <summary>
    /// 归一化指纹：SSH.NET 返回的是裸 base64，而 ssh-keygen 显示带 SHA256: 前缀，
    /// 比较时统一去掉前缀与补位等号，两种写法都认。
    /// </summary>
    public static string NormalizeFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return string.Empty;
        }

        var value = fingerprint.Trim();
        if (value.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            value = value["SHA256:".Length..];
        }
        return value.TrimEnd('=').Trim();
    }

    /// <summary>
    /// 归一化并以 ssh-keygen 的格式展示，方便和服务器控制台核对
    /// </summary>
    public static string FormatFingerprint(string? fingerprint)
    {
        var normalized = NormalizeFingerprint(fingerprint);
        return normalized.Length == 0 ? "未知" : "SHA256:" + normalized;
    }

    /// <summary>
    /// 展开路径中的 ~ 与环境变量
    /// </summary>
    public static string ExpandHome(string path)
    {
        var result = Environment.ExpandEnvironmentVariables(path);
        if (result.StartsWith('~'))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            result = Path.Combine(home, result.TrimStart('~', '/', '\\'));
        }
        return result;
    }

    /// <summary>
    /// 握手期间捕获的主机密钥指纹与拒绝原因
    /// </summary>
    private sealed class HostKeyCapture
    {
        public string? Fingerprint { get; set; }

        public string? RejectionReason { get; set; }
    }
}
