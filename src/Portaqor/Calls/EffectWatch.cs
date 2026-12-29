namespace Portaqor.Calls;

/// <summary>What one part of a call has sent. Safe for concurrent use.</summary>
internal sealed class EffectWatch
{
    private readonly Lock _lock = new();
    private readonly List<Exception> _failures = [];
    private int _open;

    public void Begin()
    {
        lock (_lock) _open++;
    }

    public void Refused()
    {
        lock (_lock) _open--;
    }

    public void Failed(Exception exception)
    {
        lock (_lock) _failures.Add(exception);
    }

    /// <summary>
    /// True when the exception came from a client of Portaqor and no change has left, or when the code says so itself. An unknown exception proves
    /// nothing, because the code can use other clients.
    /// </summary>
    public bool ProvesNothingHappened(Exception exception)
    {
        lock (_lock)
        {
            for (var cause = exception; cause is not null; cause = cause.InnerException)
            {
                if (cause is PortaqorException { NothingHappened: true }) return true;
                if (_open <= 0 && _failures.Contains(cause)) return true;
            }

            return false;
        }
    }
}
