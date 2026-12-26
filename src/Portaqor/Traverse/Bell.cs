namespace Portaqor.Traverse;

/// <summary>Wakes one waiting loop. A ring while nobody waits is remembered, so whoever looks for work after waiting misses nothing.</summary>
internal sealed class Bell(TimeProvider time)
{
    private volatile TaskCompletionSource _rung = Create();

    public void Ring() => _rung.TrySetResult();

    /// <summary>Returns after a ring, at the latest after the time.</summary>
    public async Task WaitAsync(TimeSpan atMost, CancellationToken cancellationToken)
    {
        try
        {
            await _rung.Task.WaitAsync(atMost, time, cancellationToken);
            _rung = Create();
        }
        catch (TimeoutException)
        {
            // Nobody rang.
        }
    }

    private static TaskCompletionSource Create() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
