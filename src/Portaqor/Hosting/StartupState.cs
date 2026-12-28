using System.Collections.Frozen;
using Portaqor.Configuration;

namespace Portaqor.Hosting;

/// <summary>How far the start is. Singleton, safe for concurrent use.</summary>
internal sealed class StartupState
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile FrozenSet<EnvironmentRuntime>? _unchecked;

    /// <summary>
    /// True when the checks have succeeded once. It stays true when PostgreSQL or Dataverse go away later: a restart would not help.
    /// </summary>
    public bool IsReady => _unchecked is not null;

    /// <summary>True when <see cref="IsReady"/> and no environment waits for its check.</summary>
    public bool IsAllChecked => _unchecked is { Count: 0 };

    /// <summary>The environments that wait for their check, by name. Null before <see cref="IsReady"/>.</summary>
    public IReadOnlyList<EnvironmentRuntime>? Unchecked => _unchecked is { } open ? [.. open.OrderBy(environment => environment.Name, StringComparer.Ordinal)] : null;

    /// <summary>
    /// Ends when <see cref="IsReady"/> becomes true. Every background loop waits for it first: a hosted service starts also when PostgreSQL does
    /// not answer yet, and then nobody has looked at the version of its schema.
    /// </summary>
    public Task WaitUntilReadyAsync(CancellationToken cancellationToken) => _ready.Task.WaitAsync(cancellationToken);

    /// <summary>False: calls to this environment answer 503, and its jobs, schedules and events wait, because its tables and permissions were never checked.</summary>
    public bool IsChecked(EnvironmentRuntime environment) => _unchecked is { } open && !open.Contains(environment);

    /// <summary>Called by <see cref="StartupService"/> and by tests.</summary>
    internal void Complete(IEnumerable<EnvironmentRuntime> notChecked)
    {
        _unchecked = notChecked.ToFrozenSet();
        _ready.TrySetResult();
    }
}
