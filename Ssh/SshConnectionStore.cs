using Timer = System.Threading.Timer;
using System.Diagnostics;
using RemoteFs.Common;
using RemoteFs.Config;
using Renci.SshNet;

namespace RemoteFs.Ssh;

/// <summary>SSH/SFTP 共用的独占租约生命周期；握手由各自的连接池在锁外完成。</summary>
internal sealed class SshConnectionStore<TClient> : IDisposable where TClient : BaseClient
{
    private readonly AppConfig _config;
    private readonly string _protocol;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _cleanupTimer;
    private long _generation;
    private bool _disposed;
    private int _sweeping;

    public SshConnectionStore(AppConfig config, string protocol)
    {
        _config = config;
        _protocol = protocol;
        _cleanupTimer = new Timer(_ => SweepIdle(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public bool TryAcquire(string hostName, out Entry? entry, out long generation)
    {
        Entry? discarded = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            generation = _generation;
            if (_connections.TryGetValue(hostName, out var current) && !current.Leased)
            {
                if (IsUsable(current))
                {
                    current.Leased = true;
                    entry = current;
                    return true;
                }
                RetireLocked(current);
                discarded = current;
            }
            entry = null;
        }
        DisposeEntry(discarded);
        return false;
    }

    public Entry Publish(string hostName, TClient client, string fingerprint, long generation)
    {
        Entry? discarded = null;
        Entry? result = null;
        bool disposed;
        var discardClient = false;
        lock (_gate)
        {
            disposed = _disposed;
            if (!disposed)
            {
                if (generation != _generation)
                {
                    // 配置已失效的在途握手只供原调用使用，不再放回新一代池。
                    result = new Entry(hostName, client, fingerprint) { Retired = true };
                }
                else if (_connections.TryGetValue(hostName, out var current)
                         && !current.Leased && IsUsable(current))
                {
                    current.Leased = true;
                    result = current;
                    discardClient = true;
                }
                else
                {
                    if (current is not null)
                    {
                        RetireLocked(current);
                        if (!current.Leased)
                        {
                            discarded = current;
                        }
                    }
                    result = new Entry(hostName, client, fingerprint);
                    _connections[hostName] = result;
                }
            }
        }
        DisposeEntry(discarded);
        if (disposed || discardClient)
        {
            DisposeClient(hostName, client);
        }
        ObjectDisposedException.ThrowIf(disposed, this);
        return result!;
    }

    public void Return(Entry entry)
    {
        var dispose = false;
        lock (_gate)
        {
            entry.Leased = false;
            entry.LastReleasedTimestamp = Stopwatch.GetTimestamp();
            if (entry.Retired || _disposed || !IsConnected(entry.Client) || _config.ConnectionIdleSeconds <= 0)
            {
                RetireLocked(entry);
                dispose = true;
            }
        }
        if (dispose)
        {
            DisposeEntry(entry);
        }
    }

    public void Invalidate(string hostName)
    {
        Entry? discarded = null;
        lock (_gate)
        {
            _generation++;
            if (_connections.TryGetValue(hostName, out var current))
            {
                RetireLocked(current);
                if (!current.Leased)
                {
                    discarded = current;
                }
                AuditLogger.Warn($"已退役主机 {hostName} 的 {_protocol} 连接，下次调用将重新建立");
            }
        }
        DisposeEntry(discarded);
    }

    public int InvalidateAll()
    {
        List<Entry>? discarded;
        int count;
        lock (_gate)
        {
            _generation++;
            count = _connections.Count;
            discarded = RetireAllLocked();
        }
        DisposeEntries(discarded);
        return count;
    }

    private bool IsUsable(Entry entry) => IsConnected(entry.Client) && !IsIdleExpired(entry);

    private bool IsIdleExpired(Entry entry) =>
        Stopwatch.GetElapsedTime(entry.LastReleasedTimestamp).TotalSeconds >= Math.Max(0, _config.ConnectionIdleSeconds);

    private static bool IsConnected(TClient client)
    {
        try
        {
            return client.IsConnected;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void RetireLocked(Entry entry)
    {
        entry.Retired = true;
        if (_connections.TryGetValue(entry.HostName, out var current) && ReferenceEquals(current, entry))
        {
            _connections.Remove(entry.HostName);
        }
    }

    private List<Entry>? RetireAllLocked()
    {
        List<Entry>? discarded = null;
        foreach (var entry in _connections.Values)
        {
            entry.Retired = true;
            if (!entry.Leased)
            {
                (discarded ??= new List<Entry>()).Add(entry);
            }
            AuditLogger.Debug($"已退役主机 {entry.HostName} 的 {_protocol} 连接");
        }
        _connections.Clear();
        return discarded;
    }

    private void SweepIdle()
    {
        if (Interlocked.Exchange(ref _sweeping, 1) != 0)
        {
            return;
        }
        try
        {
            List<Entry>? discarded = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
                foreach (var entry in _connections.Values)
                {
                    if (!entry.Leased && !IsUsable(entry))
                    {
                        (discarded ??= new List<Entry>()).Add(entry);
                    }
                }
                if (discarded is not null)
                {
                    foreach (var entry in discarded)
                    {
                        RetireLocked(entry);
                    }
                }
            }
            DisposeEntries(discarded);
        }
        finally
        {
            Volatile.Write(ref _sweeping, 0);
        }
    }

    private void DisposeEntries(List<Entry>? entries)
    {
        if (entries is null)
        {
            return;
        }
        foreach (var entry in entries)
        {
            DisposeEntry(entry);
        }
    }

    private void DisposeEntry(Entry? entry)
    {
        if (entry is not null)
        {
            DisposeClient(entry.HostName, entry.Client);
        }
    }

    private void DisposeClient(string hostName, TClient client)
    {
        try
        {
            client.Dispose();
            AuditLogger.Debug($"已释放主机 {hostName} 的 {_protocol} 连接");
        }
        catch (Exception exception)
        {
            AuditLogger.Warn($"释放主机 {hostName} 的 {_protocol} 连接失败: {exception.Message}");
        }
    }

    public void Dispose()
    {
        List<Entry>? discarded;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _generation++;
            discarded = RetireAllLocked();
        }
        _cleanupTimer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        DisposeEntries(discarded);
    }

    internal sealed class Entry
    {
        public Entry(string hostName, TClient client, string fingerprint)
        {
            HostName = hostName;
            Client = client;
            Fingerprint = fingerprint;
        }

        public string HostName { get; }
        public TClient Client { get; }
        public string Fingerprint { get; }
        public bool Leased { get; set; } = true;
        public bool Retired { get; set; }
        public long LastReleasedTimestamp { get; set; } = Stopwatch.GetTimestamp();
    }
}
