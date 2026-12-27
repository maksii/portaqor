using System.Runtime.ExceptionServices;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Calls;

/// <summary>
/// What every member of a context passes before it does anything. It can be held, while nobody knows whether access still exists,
/// and closed for good, when access has ended, a job waits for input, the job belongs to another worker or the
/// call is over. Safe for concurrent use.
/// </summary>
internal sealed class CallGate
{
    private readonly Lock _lock = new();
    private Exception? _closed;
    private TaskCompletionSource? _held;

    /// <summary>
    /// Asked at every pass; an exception closes the gate. For a job whose process was frozen: it must notice the end of its lease before its first
    /// request, and not when a timer comes round.
    /// </summary>
    public Func<Exception?>? Check { get; set; }

    public bool IsClosed => Volatile.Read(ref _closed) is not null;

    /// <summary>Throws the exception the gate was closed with. A held gate does not stop this method.</summary>
    public void ThrowIfClosed()
    {
        if (Check?.Invoke() is { } ended) Close(ended);
        if (Volatile.Read(ref _closed) is { } reason) ExceptionDispatchInfo.Throw(reason);
    }

    /// <summary>Waits while the gate is held. Call it directly before every request that leaves the process.</summary>
    public async ValueTask PassAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            ThrowIfClosed();
            Task held;
            lock (_lock)
            {
                if (_held is null) break;
                held = _held.Task;
            }

            await held.WaitAsync(cancellationToken);
        }

        ThrowIfClosed();
    }

    public void Hold()
    {
        lock (_lock)
        {
            if (!IsClosed) _held ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Ends <see cref="Hold"/>.</summary>
    public void Open()
    {
        TaskCompletionSource? held;
        lock (_lock) (held, _held) = (_held, null);
        held?.TrySetResult();
    }

    /// <summary>The first reason wins. Only <see cref="Suspend"/> can explain a missing lease afterwards.</summary>
    public void Close(Exception reason)
    {
        Interlocked.CompareExchange(ref _closed, reason, null);
        Open();
    }

    /// <summary>
    /// A confirmed wait explains why renewal could not find the lease. The gate stays closed throughout, and a
    /// refusal of access keeps its original reason.
    /// </summary>
    public void Suspend()
    {
        var reason = new JobSuspendedException();
        if (Interlocked.CompareExchange(ref _closed, reason, null) is JobLostException lost)
            Interlocked.CompareExchange(ref _closed, reason, lost);
        Open();
    }
}
