using Portaqor.Configuration;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// While a Dataverse lane is already waiting, combine new contact checks of one site for a short time.
/// The cache owns each key separately, including its generation, age, cancellation and retry.
/// </summary>
internal sealed class ContactBatches(
    IApplicationConnection dataverse,
    TimeProvider time,
    Func<IReadOnlyList<ContactKey>, DataversePurpose, CancellationToken, Task<IReadOnlyDictionary<ContactKey, Fact<ContactFacts>>>> read)
{
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(2);

    private readonly Lock _lock = new();
    private readonly HashSet<(SiteRuntime Site, DataversePurpose Purpose)> _reading = [];
    private readonly Dictionary<(SiteRuntime Site, DataversePurpose Purpose), Batch> _pending = [];

    public Task<IReadOnlyDictionary<ContactKey, Fact<ContactFacts>>> ReadAsync(IReadOnlyList<ContactKey> keys, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        if (keys.Count != 1 || !dataverse.HasQueue(keys[0].Site.Environment, purpose)) return read(keys, purpose, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var key = keys[0];
        var group = (key.Site, purpose);
        Batch? batch;
        lock (_lock)
        {
            if (_pending.TryGetValue(group, out batch))
            {
                // One collecting batch per group. A further load of the same key (such as a zero-age check) must ask separately.
                if (batch.Keys.Count < ContactReader.Most && batch.Keys.Add(key)) return WaitAsync(group, batch, key, cancellationToken);
            }
            else if (!_reading.Add(group))
            {
                _pending[group] = batch = new Batch();
                batch.Keys.Add(key);
                batch.Answer = SendAsync(group, batch);
                return WaitAsync(group, batch, key, cancellationToken);
            }
        }

        return batch is null ? FirstAsync(group, keys, cancellationToken) : read(keys, purpose, cancellationToken);
    }

    // Another site may be busy. The first check on this site always starts at once.
    private async Task<IReadOnlyDictionary<ContactKey, Fact<ContactFacts>>> FirstAsync(
        (SiteRuntime Site, DataversePurpose Purpose) group, IReadOnlyList<ContactKey> keys, CancellationToken cancellationToken)
    {
        try
        {
            return await read(keys, group.Purpose, cancellationToken);
        }
        finally
        {
            lock (_lock) _reading.Remove(group);
        }
    }

    private async Task<IReadOnlyDictionary<ContactKey, Fact<ContactFacts>>> SendAsync((SiteRuntime Site, DataversePurpose Purpose) group, Batch batch)
    {
        using var end = batch.End;
        await Task.Delay(Window, time, end.Token);
        ContactKey[] keys;
        lock (_lock)
        {
            if (_pending.GetValueOrDefault(group) == batch) _pending.Remove(group);
            keys = [.. batch.Keys];
        }

        if (keys.Length == 0) return new Dictionary<ContactKey, Fact<ContactFacts>>();
        return await read(keys, group.Purpose, end.Token);
    }

    private async Task<IReadOnlyDictionary<ContactKey, Fact<ContactFacts>>> WaitAsync(
        (SiteRuntime Site, DataversePurpose Purpose) group, Batch batch, ContactKey key, CancellationToken cancellationToken)
    {
        try
        {
            return await batch.Answer.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            bool stop;
            lock (_lock)
            {
                batch.Keys.Remove(key);
                stop = batch.Keys.Count == 0;
                if (stop && _pending.GetValueOrDefault(group) == batch) _pending.Remove(group);
            }

            if (stop)
            {
                // A failure after everybody has left must still be observed.
                _ = batch.Answer.ContinueWith(static failed => failed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                try
                {
                    await batch.End.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    // The answer arrived at the same moment.
                }
            }

            throw;
        }
    }

    private sealed class Batch
    {
        public HashSet<ContactKey> Keys { get; } = [];

        public CancellationTokenSource End { get; } = new();

        public Task<IReadOnlyDictionary<ContactKey, Fact<ContactFacts>>> Answer { get; set; } = null!;
    }
}
