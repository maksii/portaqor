using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Tether;
using Portaqor.Threshold;

namespace Portaqor.Tests.Threshold;

public sealed class ColdContactTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Cold_contacts_are_read_by_key_in_bounded_groups()
    {
        var model = TestModel.Create().Require();
        var site = Assert.Single(model.Sites.Sites);
        var source = new Source(site) { Held = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var time = new FakeTimeProvider();
        using var facts = new AccessFacts(source, source, source, model.Registrations, model.Sites, new Notices(NullLogger<Notices>.Instance), time);
        var keys = Enumerable.Range(0, 401).Select(_ => new ContactKey(site, Guid.NewGuid())).ToArray();
        source.Inactive = keys[50].ContactId;
        await facts.SiteAsync(site, Minute, DataversePurpose.Pages, Token);
        var requests = keys.Select(key => facts.ContactAsync(key, Minute, DataversePurpose.Pages, Token).AsTask()).ToArray();
        await Eventually.TrueAsync(() => source.Queued == keys.Length);
        await Eventually.TrueAsync(() => !source.Sizes.IsEmpty);
        Assert.Equal([1], source.Sizes);
        await UntilAsync(time, () => source.Sizes.Sum() == keys.Length);
        source.Held.SetResult();
        var answers = await Task.WhenAll(requests).WaitAsync(Soon, Token);
        for (var i = 0; i < keys.Length; i++)
        {
            var contact = keys[i].ContactId;
            if (contact == source.Inactive) Assert.Same(ContactFacts.Inactive, answers[i].Value);
            else
            {
                Assert.True(answers[i].Value.IsActive);
                Assert.Equal(contact, answers[i].Value.ParentAccount);
                Assert.Equal(contact, Assert.Single(answers[i].Value.AssignedRoles));
            }
        }

        Assert.Equal(keys.Length, source.Sizes.Sum());
        Assert.InRange(source.Sizes.Max(), 1, ContactReader.Most);
        Assert.Equal([1, ContactReader.Most], source.Sizes.Order());
    }

    [Fact]
    public async Task Without_a_queue_a_cold_read_needs_no_timer_and_a_refresh_keeps_its_batch()
    {
        var model = TestModel.Create().Require();
        var site = Assert.Single(model.Sites.Sites);
        var source = new Source(site) { Waiting = false };
        var time = new FakeTimeProvider();
        using var facts = new AccessFacts(source, source, source, model.Registrations, model.Sites, new Notices(NullLogger<Notices>.Instance), time);
        ContactKey[] keys = [new(site, Guid.NewGuid()), new(site, Guid.NewGuid())];
        foreach (var key in keys) await facts.ContactAsync(key, Minute, DataversePurpose.Pages, Token).AsTask().WaitAsync(Soon, Token);
        source.Waiting = true;
        await facts.ContactAsync(new(site, Guid.NewGuid()), Minute, DataversePurpose.Pages, Token).AsTask().WaitAsync(Soon, Token);
        await facts.RefreshContactsAsync(keys, Token).WaitAsync(Soon, Token);
        Assert.Equal([1, 1, 1, 2], source.Sizes);
    }

    [Fact]
    public async Task Only_distinct_keys_of_one_site_and_purpose_share_a_request()
    {
        var sites = TestModel.Create(settings: TestModel.Named()).Require().Sites.Sites;
        var time = new FakeTimeProvider();
        var seen = new ConcurrentQueue<(SiteRuntime Site, DataversePurpose Purpose, int Count)>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = new ContactBatches(new Source(sites[0]), time, async (keys, purpose, token) =>
        {
            var site = Assert.Single(keys.Select(key => key.Site).Distinct());
            seen.Enqueue((site, purpose, keys.Count));
            await gate.Task.WaitAsync(token);
            return keys.ToDictionary(key => key, _ => new Fact<ContactFacts>(ContactFacts.Inactive));
        });
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var requests = new List<Task>();
        foreach (var site in sites)
        {
            foreach (var purpose in new[] { DataversePurpose.Pages, DataversePurpose.Jobs })
            {
                requests.Add(batches.ReadAsync([new(site, Guid.NewGuid())], purpose, Token));
                requests.Add(batches.ReadAsync([new(site, first)], purpose, Token));
                requests.Add(batches.ReadAsync([new(site, second)], purpose, Token));
                requests.Add(batches.ReadAsync([new(site, first)], purpose, Token));
            }
        }

        time.Advance(TimeSpan.FromMilliseconds(2));
        gate.SetResult();
        await Task.WhenAll(requests).WaitAsync(Soon, Token);
        Assert.Equal(12, seen.Count(item => item.Count == 1));
        Assert.Equal(6, seen.Count(item => item.Count == 2));
        Assert.Equal(6, seen.DistinctBy(item => (item.Site, item.Purpose)).Count());
    }

    [Fact]
    public async Task Cancelling_one_key_leaves_the_rest_and_cancelling_the_last_stops_the_request()
    {
        var site = Assert.Single(TestModel.Create().Sites.Sites);
        var time = new FakeTimeProvider();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = new ContactBatches(new Source(site), time, async (keys, _, token) =>
        {
            if (keys.Count != 1)
            {
                Assert.Equal(2, keys.Count);
                started.SetResult(token);
            }
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        });
        using var early = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var one = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var two = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var leading = batches.ReadAsync([new(site, Guid.NewGuid())], DataversePurpose.Pages, early.Token);
        var before = batches.ReadAsync([new(site, Guid.NewGuid())], DataversePurpose.Pages, early.Token);
        var first = batches.ReadAsync([new(site, Guid.NewGuid())], DataversePurpose.Pages, one.Token);
        var second = batches.ReadAsync([new(site, Guid.NewGuid())], DataversePurpose.Pages, two.Token);
        await early.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => before);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leading);
        time.Advance(TimeSpan.FromMilliseconds(2));
        var load = await started.Task.WaitAsync(Soon, Token);
        await one.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(load.IsCancellationRequested);
        await two.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.True(load.IsCancellationRequested);
    }

    [Fact]
    public async Task A_change_during_a_batch_rechecks_only_the_changed_key_and_age_includes_waiting()
    {
        var model = TestModel.Create().Require();
        var site = Assert.Single(model.Sites.Sites);
        var source = new Source(site) { Held = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var time = new FakeTimeProvider();
        using var facts = new AccessFacts(source, source, source, model.Registrations, model.Sites, new Notices(NullLogger<Notices>.Instance), time);
        var leading = facts.ContactAsync(new(site, Guid.NewGuid()), Minute, DataversePurpose.Pages, Token).AsTask();
        await Eventually.TrueAsync(() => !source.Sizes.IsEmpty);
        var one = new ContactKey(site, Guid.NewGuid());
        var two = new ContactKey(site, Guid.NewGuid());
        var start = time.GetTimestamp();
        var first = facts.ContactAsync(one, Minute, DataversePurpose.Pages, Token).AsTask();
        var duplicate = facts.ContactAsync(one, Minute, DataversePurpose.Pages, Token).AsTask();
        var other = facts.ContactAsync(two, Minute, DataversePurpose.Pages, Token).AsTask();
        await Eventually.TrueAsync(() => source.Queued == 3);
        await UntilAsync(time, () => source.Sizes.Count == 2);
        source.Waiting = false;
        source.Inactive = one.ContactId;
        facts.ClearContact(site.Environment, one.ContactId);
        source.Held.SetResult();
        await leading.WaitAsync(Soon, Token);
        Assert.False((await first.WaitAsync(Soon, Token)).Value.IsActive);
        Assert.False((await duplicate.WaitAsync(Soon, Token)).Value.IsActive);
        Assert.True((await other.WaitAsync(Soon, Token)).Value.IsActive);
        Assert.Equal(start, (await other).AsOf);
        Assert.Equal([1, 2, 1], source.Sizes);

        source.Inactive = two.ContactId;
        time.Advance(Minute);
        Assert.False((await facts.ContactAsync(two, Minute, DataversePurpose.Pages, Token)).Value.IsActive);
        Assert.Equal([1, 2, 1, 1], source.Sizes);
    }

    [Fact]
    public async Task A_failed_batch_never_grants_or_poisons_a_retry_and_zero_age_still_asks_twice()
    {
        var model = TestModel.Create().Require();
        var site = Assert.Single(model.Sites.Sites);
        var source = new Source(site) { Fails = true, Held = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var time = new FakeTimeProvider();
        using var facts = new AccessFacts(source, source, source, model.Registrations, model.Sites, new Notices(NullLogger<Notices>.Instance), time);
        var leading = facts.ContactAsync(new(site, Guid.NewGuid()), Minute, DataversePurpose.Pages, Token).AsTask();
        await Eventually.TrueAsync(() => !source.Sizes.IsEmpty);
        var key = new ContactKey(site, Guid.NewGuid());
        var first = facts.ContactAsync(key, Minute, DataversePurpose.Pages, Token).AsTask();
        var other = facts.ContactAsync(new(site, Guid.NewGuid()), Minute, DataversePurpose.Pages, Token).AsTask();
        await Eventually.TrueAsync(() => source.Queued == 3);
        await UntilAsync(time, () => source.Sizes.Count == 2);
        source.Held.SetResult();
        foreach (var task in new[] { leading, first, other })
            Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => task)).Code);

        source.Fails = false;
        var again = facts.ContactAsync(key, TimeSpan.Zero, DataversePurpose.Pages, Token).AsTask();
        var fresh = facts.ContactAsync(key, TimeSpan.Zero, DataversePurpose.Pages, Token).AsTask();
        await Eventually.TrueAsync(() => source.Queued == 5);
        await UntilAsync(time, () => again.IsCompleted && fresh.IsCompleted);
        Assert.True((await again).Value.IsActive);
        Assert.True((await fresh).Value.IsActive);
        Assert.Equal([1, 2, 1, 1], source.Sizes);
    }

    private static Task UntilAsync(FakeTimeProvider time, Func<bool> done) => Eventually.TrueAsync(() =>
    {
        time.Advance(TimeSpan.FromMilliseconds(2));
        return done();
    });

    private sealed class Source(SiteRuntime site) : IApplicationConnection, ITableCatalog, IChangeSignal
    {
        public ConcurrentQueue<int> Sizes { get; } = new();

        public bool Waiting { get; set; } = true;

        public TaskCompletionSource? Held { get; init; }

        public bool Fails { get; set; }

        // Each cache miss runs in its own execution context. Count it only when the worker yields after
        // joining the batch. Advancing the fake clock inside HasQueue could race a worker still entering it.
        private readonly AsyncLocal<Action?> _onYield = new(change =>
        {
            if (change.ThreadContextChanged) change.PreviousValue?.Invoke();
        });

        private int _queued;

        public int Queued => Volatile.Read(ref _queued);

        public bool HasQueue(EnvironmentRuntime environment, DataversePurpose purpose)
        {
            var counted = 0;
            _onYield.Value = () =>
            {
                if (Interlocked.Exchange(ref counted, 1) == 0) Interlocked.Increment(ref _queued);
            };
            return Waiting;
        }

        public Guid Inactive { get; set; }

        public void Ring(string hint) { }

        public IDisposable Subscribe(string prefix, Action<string> receive, Action? connected = null) => throw new NotSupportedException();

        public ValueTask<TableInfo?> FindAsync(EnvironmentRuntime environment, string table, CancellationToken cancellationToken) =>
            new(table == "adx_website" ? AfterImageTests.Table(table) : null);

        public async Task<IReadOnlyList<IReadOnlyList<Row>>> QueryManyAsync(
            EnvironmentRuntime environment, IReadOnlyList<FetchQuery> queries, DataversePurpose purpose, CancellationToken cancellationToken)
        {
            if (queries[0].Root.Name == "adx_website") return [[new Row("adx_website", site.WebsiteId, new Dictionary<string, object?>())], [], [], []];
            var ids = queries[0].Root.Filters[0].Conditions[0].Values.Select(Guid.Parse).ToArray();
            var skipped = Inactive;
            Sizes.Enqueue(ids.Length);
            if (Held is not null) await Held.Task.WaitAsync(cancellationToken);
            if (Fails) throw new PortaqorException(ErrorCode.Unavailable, "Away.");
            return [
                [.. ids.Where(id => id != skipped).Reverse().Select(id => new Row("contact", id, new Dictionary<string, object?> { ["parentcustomerid"] = new RowReference("account", id) }))],
                [.. ids.Select(id => new Row("adx_webrole_contact", id, new Dictionary<string, object?> { ["contactid"] = id, ["adx_webroleid"] = id }))],
            ];
        }

        public Task<IReadOnlyList<Row>> QueryAsync(EnvironmentRuntime environment, FetchQuery query, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>?> FindIdsAsync(EnvironmentRuntime environment, string table, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Guid> ReadOrganizationAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>?> FindWithDescendantsAsync(
            EnvironmentRuntime environment, string table, IReadOnlyCollection<Guid> roots, int most, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RolePrivilege>> ReadRolePrivilegesAsync(EnvironmentRuntime environment, Guid roleId, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> FindRootRolesAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ChangePage> ReadChangesAsync(EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, string? marker, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ApplicationIdentity> WhoAmIAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
