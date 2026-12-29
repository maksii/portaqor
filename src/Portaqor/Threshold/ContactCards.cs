using System.Collections.Concurrent;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// The registered columns of contacts, read as the application and kept in memory only, a limited number for each environment. Whatever clears the
/// cached permissions of a contact, on any instance, removes its card too, and so do changes of these columns and the erasure of the contact. Singleton.
/// </summary>
internal sealed class ContactCards : IDisposable
{
    /// <summary>Contacts of one call.</summary>
    public const int Most = 5_000;

    private readonly IApplicationConnection _dataverse;
    private readonly IChangeSignal _signal;
    private readonly SiteRegistry _sites;
    private readonly TimeProvider _time;
    private readonly ContactCardDefinition? _definition;
    private readonly ConcurrentDictionary<EnvironmentRuntime, FactCache<Guid, Row?>> _cards = new();
    private readonly IDisposable[] _subscriptions;

    public ContactCards(IApplicationConnection dataverse, IChangeSignal signal, SiteRegistry sites, Registrations registrations, TimeProvider time)
    {
        (_dataverse, _signal, _sites, _time, _definition) = (dataverse, signal, sites, time, registrations.ContactCards);
        // After every connect everything is forgotten, because hints from before are lost.
        _subscriptions = _definition is null ? [] : [signal.Subscribe(Hints.Access, AccessCleared, ForgetAll), signal.Subscribe(Hints.Card, Forget)];
    }

    public async Task<IReadOnlyDictionary<Guid, Row>> DescribeAsync(CallState call, IEnumerable<Guid> ids, TimeSpan? maxAge, CancellationToken cancellationToken)
    {
        var asked = Check(_definition, ids);
        var age = Age(_definition!, maxAge);
        await call.Gate.PassAsync(cancellationToken);
        if (asked.Count == 0) return new Dictionary<Guid, Row>();
        using (call.Timings.Measure(CallPart.Dataverse))
        {
            var cards = await Of(call.Site.Environment).GetManyAsync(asked, _definition!.Options.BatchSize, age, DataverseSender.PurposeOf(call.Kind), cancellationToken);
            // This batch belongs to us. Negative results stay in the cache but need no second copy of all the hits.
            foreach (var (id, row) in cards)
                if (row is null) cards.Remove(id);
            return cards!;
        }
    }

    internal static TimeSpan Age(ContactCardDefinition definition, TimeSpan? maxAge)
    {
        if (maxAge is { } limit) ArgumentOutOfRangeException.ThrowIfLessThan(limit, TimeSpan.Zero, nameof(maxAge));
        return maxAge is { } age && age < definition.MaxAge ? age : definition.MaxAge;
    }

    /// <returns>Each contact once.</returns>
    public static HashSet<Guid> Check(ContactCardDefinition? definition, IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (definition is null) throw new InvalidOperationException("Register the columns that contacts are described with, with ContactCards.");
        var asked = ids.ToHashSet();
        if (asked.Contains(Guid.Empty)) throw new ArgumentException("An empty ID is no contact.", nameof(ids));
        if (asked.Count > definition.Options.MaxContacts) throw new ArgumentException($"One call describes at most {definition.Options.MaxContacts} contacts.", nameof(ids));
        return asked;
    }

    /// <summary>A change that this instance has made or heard of. Without names the row was created or deleted.</summary>
    public void Changed(EnvironmentRuntime environment, string table, Guid? id, IReadOnlyCollection<string>? names)
    {
        if (_definition is null || table != "contact") return;
        // A state change can add or remove a card, even when the registration does not expose statecode.
        if (names is not null && !names.Contains("statecode") && !names.Any(_definition.Columns.Contains)) return;
        var hint = $"{environment.Name}/{id:D}";
        Forget(hint);
        _signal.Ring(Hints.Card + hint);
    }

    public void Forget(EnvironmentRuntime environment, Guid contactId)
    {
        if (_cards.TryGetValue(environment, out var cards)) cards.Forget(contactId);
    }

    public void ForgetAll()
    {
        foreach (var cards in _cards.Values) cards.ForgetAll();
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions) subscription.Dispose();
    }

    private FactCache<Guid, Row?> Of(EnvironmentRuntime environment) => _cards.GetOrAdd(environment, _ => new(
        _time, _definition!.Options.Capacity, row => 1 + ((row?.Values.Values.Sum(value => value is string text ? text.Length : 0) ?? 0) / 500), async (ids, purpose, cancellationToken) =>
        {
            var query = FetchQuery.From("contact").Select([.. _definition!.Columns]).Where("contactid", Comparison.In, [.. ids.Select(id => (object)id)]);
            if (!_definition.Options.IncludeInactive) query = query.Where("statecode", Comparison.Equal, 0);
            var found = (await _dataverse.QueryAsync(environment, query, purpose, cancellationToken)).ToDictionary(row => row.Id);
            // A contact that does not exist is remembered as well, or everybody would ask for it again.
            return ids.ToDictionary(id => id, id => new Fact<Row?>(found.GetValueOrDefault(id), Keep: _definition.Options.Cache));
        }));

    /// <summary>See <see cref="Hints.Access"/>. A path is no reason, because it is about rows.</summary>
    private void AccessCleared(string hint)
    {
        switch (hint.Split('/'))
        {
            case ["contact", var environment, var id]:
                Forget($"{environment}/{id}");
                break;
            case ["site", var environment, _]:
                Forget($"{environment}/");
                break;
        }
    }

    private void Forget(string hint)
    {
        if (hint.Split('/') is not [var name, var id] || _sites.FindEnvironment(name) is not { } environment || !_cards.TryGetValue(environment, out var cards)) return;
        if (Guid.TryParseExact(id, "D", out var contact)) cards.Forget(contact);
        else if (id.Length == 0) cards.ForgetAll();
    }
}
