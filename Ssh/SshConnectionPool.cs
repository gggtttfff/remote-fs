using RemoteFs.Common;
using RemoteFs.Config;
using Renci.SshNet;

namespace RemoteFs.Ssh;

/// <summary>
/// SSH 连接池：按主机复用已建立的会话。
/// SSH.NET 的 CreateCommand 是在已有 Session 上开新通道，一条 TCP 连接可以连续跑多条命令，
/// 所以复用会话之后，remote_exec 与属性恢复不再每次都付一次完整握手。
/// </summary>
public sealed class SshConnectionPool : IDisposable
{
    private readonly SshConnectionFactory _factory;
    private readonly SshConnectionStore<SshClient> _connections;

    public SshConnectionPool(SshConnectionFactory factory, AppConfig config)
    {
        _factory = factory;
        _connections = new SshConnectionStore<SshClient>(config, "SSH");
    }

    /// <summary>取出一条独占会话，握手不占用池的全局锁。</summary>
    public SshLease Acquire(
        HostProfile profile, out string fingerprint, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Agent.SshRouteCache.ThrowIfSkipped(profile);
        if (!_connections.TryAcquire(profile.Name, out var entry, out var generation))
        {
            AuditLogger.Info($"建立 SSH 连接 [{profile.Name}]");
            var client = _factory.CreateSshClient(profile, out var actualFingerprint, cancellationToken);
            entry = _connections.Publish(profile.Name, client, actualFingerprint, generation);
        }
        if (cancellationToken.IsCancellationRequested)
        {
            _connections.Return(entry!);
            cancellationToken.ThrowIfCancellationRequested();
        }
        fingerprint = entry!.Fingerprint;
        return new SshLease(this, entry);
    }

    internal void Release(SshConnectionStore<SshClient>.Entry entry) => _connections.Return(entry);

    /// <summary>退役当前会话；已有租约仍可使用到归还时。</summary>
    public void Invalidate(string hostName) => _connections.Invalidate(hostName);

    /// <summary>配置变更时退役全部会话，不关闭正在使用的租约。</summary>
    public int InvalidateAll() => _connections.InvalidateAll();

    public void Dispose() => _connections.Dispose();
}

/// <summary>
/// SSH 会话租约：Dispose 时把会话交回池，发现连接已断则触发回收
/// </summary>
public sealed class SshLease : IDisposable
{
    private readonly SshConnectionPool _pool;
    private readonly SshConnectionStore<SshClient>.Entry _entry;
    private int _disposed;

    internal SshLease(SshConnectionPool pool, SshConnectionStore<SshClient>.Entry entry)
    {
        _pool = pool;
        _entry = entry;
    }

    public SshClient Client => _entry.Client;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _pool.Release(_entry);
        }
    }
}
