namespace Portaqor.Hosting;

/// <summary>
/// Answers for <c>/health/dependencies</c>. Anybody may call that address, so all calls of two seconds share one question to each dependency.
/// </summary>
internal sealed class DependencyStates(IEnumerable<IDependencyHealth> dependencies, TimeProvider time)
{
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Shared = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private Task<IReadOnlyDictionary<string, bool>>? _asking;
    private long _askedAt;

    /// <summary>The state of each dependency by name. False: it does not work, or did not answer within 5 seconds.</summary>
    public Task<IReadOnlyDictionary<string, bool>> AskAsync()
    {
        lock (_lock)
        {
            if (_asking is { IsCompleted: false } || (_asking is not null && time.GetElapsedTime(_askedAt) < Shared)) return _asking;
            _askedAt = time.GetTimestamp();
            return _asking = AskAllAsync();
        }
    }

    /// <summary>An exception means no.</summary>
    public static async Task<bool> AskAsync(IDependencyHealth dependency, CancellationToken cancellationToken)
    {
        try
        {
            return await dependency.IsAvailableAsync(cancellationToken).AsTask().WaitAsync(cancellationToken);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<IReadOnlyDictionary<string, bool>> AskAllAsync()
    {
        using var limit = new CancellationTokenSource(Longest, time);
        var answers = await Task.WhenAll(dependencies.Where(dependency => dependency.IsUsed).Select(async dependency => (dependency.Name, Works: await AskAsync(dependency, limit.Token))));
        return new SortedDictionary<string, bool>(
            answers.GroupBy(answer => answer.Name, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.All(answer => answer.Works)), StringComparer.Ordinal);
    }
}
