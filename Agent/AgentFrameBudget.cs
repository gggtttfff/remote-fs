using System.Threading;

namespace RemoteFs.Agent;

/// <summary>所有在途请求共享原始帧预算，直到请求处理与回包结束才归还。</summary>
internal sealed class AgentFrameBudget
{
    private readonly object _gate = new();
    private readonly int _capacity;
    private int _available;
    private TaskCompletionSource _changed = NewSignal();

    public AgentFrameBudget(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _available = capacity;
    }

    public async Task<Reservation> ReserveAsync(int length, CancellationToken cancellationToken)
    {
        if (length <= 0 || length > _capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task changed;
            lock (_gate)
            {
                if (length <= _available)
                {
                    _available -= length;
                    return new Reservation(this, length);
                }

                changed = _changed.Task;
            }

            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void Release(int length)
    {
        TaskCompletionSource changed;
        lock (_gate)
        {
            _available += length;
            changed = _changed;
            _changed = NewSignal();
        }

        changed.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal sealed class Reservation : IDisposable
    {
        private AgentFrameBudget? _owner;
        private readonly int _length;

        public Reservation(AgentFrameBudget owner, int length)
        {
            _owner = owner;
            _length = length;
        }

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_length);
    }
}

internal sealed class AgentRequestFrame : IDisposable
{
    private readonly AgentFrameBudget.Reservation _reservation;
    public string Json { get; private set; }

    public AgentRequestFrame(string json, AgentFrameBudget.Reservation reservation)
    {
        Json = json;
        _reservation = reservation;
    }

    public void Dispose()
    {
        // 1.1 空闲连接不再持有上一条请求的正文。
        Json = string.Empty;
        _reservation.Dispose();
    }
}
