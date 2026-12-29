using Portaqor.Hosting;

namespace Portaqor.Rift;

/// <summary>What became of the last calls of one named service. Counts and times only.</summary>
internal sealed class ServiceHealth(TimeProvider time)
{
    private const int Minutes = 15;

    private readonly Counts[] _history = new Counts[Minutes];
    private readonly Lock _lock = new();
    private DateTimeOffset? _lastFailure;
    private DateTimeOffset? _lastSuccess;

    /// <param name="began">From <see cref="TimeProvider.GetTimestamp"/>.</param>
    /// <param name="failed">The service could not be reached, was too late answered that it cannot answer, or does not accept the credential of the host.</param>
    public void Record(long began, bool failed)
    {
        var elapsed = time.GetElapsedTime(began).TotalMilliseconds;
        lock (_lock)
        {
            var now = time.GetUtcNow();
            var minute = now.UtcTicks / TimeSpan.TicksPerMinute;
            ref var counts = ref _history[minute % Minutes];
            if (counts.Stamp != minute) counts = new Counts { Stamp = minute };
            counts.Calls++;
            counts.ElapsedMs += elapsed;
            if (failed)
            {
                counts.Failures++;
                _lastFailure = now;
            }
            else _lastSuccess = now;
        }
    }

    /// <summary>Of the last 15 minutes. Null when nobody called the service.</summary>
    public ServiceReport? Read(string name)
    {
        lock (_lock)
        {
            var first = time.GetUtcNow().UtcTicks / TimeSpan.TicksPerMinute - Minutes + 1;
            long calls = 0, failures = 0;
            var elapsed = 0.0;
            foreach (var counts in _history.Where(counts => counts.Stamp >= first))
            {
                calls += counts.Calls;
                failures += counts.Failures;
                elapsed += counts.ElapsedMs;
            }

            return calls == 0 ? null : new ServiceReport(name, calls, failures, (long)elapsed, _lastFailure, _lastSuccess);
        }
    }

    private struct Counts
    {
        public long Stamp, Calls, Failures;
        public double ElapsedMs;
    }
}

/// <summary>The calls of a named service from one instance.</summary>
internal sealed record ServiceReport(string Name, long Calls, long Failures, long ElapsedMs, DateTimeOffset? LastFailure, DateTimeOffset? LastSuccess);

/// <summary>Tells the overview of every instance which services fail.</summary>
internal sealed class ServiceActivity(OutboundFactory outbound) : IInstanceActivity
{
    public string Name => "services";

    public object Read() => outbound.Health();
}
