using RemoteFs.Common;
using RemoteFs.Config;
using Renci.SshNet;

namespace RemoteFs.Ssh;

/// <summary>
/// SFTP 连接池：按主机复用已建立的连接，避免每次工具调用都重新握手。
/// 每个租约独占客户端；并发调用使用独立连接，退役连接在租约归还后释放。
/// </summary>
public sealed class SftpConnectionPool : IDisposable
{
    private readonly SshConnectionFactory _factory;
    private readonly SshConnectionStore<SftpClient> _connections;

    public SftpConnectionPool(SshConnectionFactory factory, AppConfig config)
    {
        _factory = factory;
        _connections = new SshConnectionStore<SftpClient>(config, "SFTP");
    }

    /// <summary>取出一条独占连接，握手不占用池的全局锁。</summary>
    public SftpLease Acquire(HostProfile profile)
    {
        if (_connections.TryAcquire(profile.Name, out var entry, out var generation))
        {
            return new SftpLease(this, entry!);
        }
        AuditLogger.Info($"建立 SFTP 连接 [{profile.Name}]");
        var client = _factory.CreateSftpClient(profile);
        return new SftpLease(this, _connections.Publish(profile.Name, client, string.Empty, generation));
    }

    /// <summary>仅连接阶段的传输失败才触发原有备用通道策略。</summary>
    public SftpLease AcquireWithFallback(HostProfile profile)
    {
        Agent.SshRouteCache.ThrowIfSkipped(profile);
        try
        {
            var lease = Acquire(profile);
            Agent.SshRouteCache.MarkAvailable(profile.Name);
            return lease;
        }
        catch (Exception exception) when (exception is not Agent.SshUnavailableException
                                         && Agent.SshUnavailableException.IsTransportDown(exception))
        {
            Agent.SshRouteCache.MarkDown(profile);
            throw new Agent.SshUnavailableException(profile, exception);
        }
    }

    internal void Release(SshConnectionStore<SftpClient>.Entry entry) => _connections.Return(entry);

    /// <summary>退役当前连接；已有租约仍可使用到归还时。</summary>
    public void Invalidate(string hostName) => _connections.Invalidate(hostName);

    /// <summary>配置变更时退役全部连接，不关闭正在使用的租约。</summary>
    public int InvalidateAll() => _connections.InvalidateAll();

    public void Dispose() => _connections.Dispose();
}

/// <summary>
/// SFTP 连接租约：Dispose 时把连接交回池，发现连接已断则触发回收
/// </summary>
public sealed class SftpLease : IDisposable
{
    private readonly SftpConnectionPool _pool;
    private readonly SshConnectionStore<SftpClient>.Entry _entry;
    private int _disposed;

    internal SftpLease(SftpConnectionPool pool, SshConnectionStore<SftpClient>.Entry entry)
    {
        _pool = pool;
        _entry = entry;
    }

    public SftpClient Client => _entry.Client;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _pool.Release(_entry);
        }
    }
}