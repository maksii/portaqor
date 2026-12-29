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

    [Fact]
    public async Task The_last_waiter_leaving_before_dispatch_discards_the_group_and_allows_a_new_one()
    {
        var site = Assert.Single(TestModel.Create().Sites.Sites);
        var time = new FakeTimeProvider();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new ConcurrentQueue<ContactKey[]>();
        var batches = new ContactBatches(new Source(site), time, async (keys, _, token) =>
        {
            sent.Enqueue([.. keys]);
            await gate.Task.WaitAsync(token);
            return keys.ToDictionary(key => key, _ => new Fact<ContactFacts>(ContactFacts.Inactive));
        });
        Task Read(ContactKey key, CancellationToken token) => batches.ReadAsync([key], DataversePurpose.Pages, token);
        var leading = Read(new(site, Guid.NewGuid()), Token);
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var retry = new ContactKey(site, Guid.NewGuid());
        var first = Read(retry, leaving.Token);
        var last = Read(new(site, Guid.NewGuid()), leaving.Token);
        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => last);

        var other = new ContactKey(site, Guid.NewGuid());
        var again = Read(retry, Token);
        var next = Read(other, Token);
        Assert.Single(sent);
        time.Advance(TimeSpan.FromMilliseconds(2));
        gate.SetResult();
        await Task.WhenAll(leading, again, next).WaitAsync(Soon, Token);
        Assert.Equal(2, sent.Count);
        Assert.Equal(new[] { retry, other }.OrderBy(key => key.ContactId), sent.Last().OrderBy(key => key.ContactId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dense_enhanced_contacts_keep_their_own_roles_and_only_a_failed_group_needs_a_retry(bool failGroup)
    {
        var settings = TestModel.Short();
        settings["Portaqor:Site:PermissionModel"] = "Enhanced";
        var model = TestModel.Create(settings: settings).Require();
        var site = Assert.Single(model.Sites.Sites);
        var data = new EnhancedContacts(site) { FailGroup = failGroup };
        var source = new Source(site) { Enhanced = data, Held = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var time = new FakeTimeProvider();
        using var facts = new AccessFacts(source, source, source, model.Registrations, model.Sites, new Notices(NullLogger<Notices>.Instance), time);
        var portal = (await facts.SiteAsync(site, Minute, DataversePurpose.Pages, Token)).Value;
        Assert.Null(portal.Refusal);
        var keys = data.People.Keys.Select(id => new ContactKey(site, id)).ToArray();
        Task<Known<ContactFacts>> Ask(ContactKey key) => facts.ContactAsync(key, Minute, DataversePurpose.Pages, Token).AsTask();

        // One immediate read, a full group, and two more contacts while the group still waits for the timer.
        var first = keys.Select(Ask).ToArray();
        await Eventually.TrueAsync(() => source.Queued == keys.Length);
        await UntilAsync(time, () => source.Sizes.Sum() == keys.Length);
        Assert.Equal([1, 1, 1, 400], source.Sizes.Order());
        source.Held.SetResult();

        var failed = new List<ContactKey>();
        foreach (var (key, request) in keys.Zip(first))
        {
            try
            {
                data.Check(portal, key.ContactId, (await request.WaitAsync(Soon, Token)).Value);
            }
            catch (PortaqorException exception) when (failGroup && exception.Code == ErrorCode.Unavailable)
            {
                failed.Add(key);
            }
        }

        Assert.Equal(failGroup ? 400 : 0, failed.Count);
        Assert.Equal(data.Failed.Order(), failed.Select(key => key.ContactId).Order());
        data.FailGroup = false;
        data.Reads.Clear();

        // The same positive-age check must reuse the successful answers and reread every failed key.
        source.Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = keys.Select(Ask).ToArray();
        await Eventually.TrueAsync(() => source.Queued == keys.Length + failed.Count);
        await UntilAsync(time, () => source.Sizes.Sum() == keys.Length + failed.Count);
        source.Held.SetResult();
        foreach (var (key, request) in keys.Zip(next)) data.Check(portal, key.ContactId, (await request.WaitAsync(Soon, Token)).Value);
        Assert.Equal(failGroup ? [1, 1, 1, 1, 399, 400] : [1, 1, 1, 400], source.Sizes.Order());
        Assert.Equal(data.Failed.Order(), data.Reads.SelectMany(ids => ids).Order());
    }

    private sealed class EnhancedContacts(SiteRuntime site)
    {
        private readonly Guid _otherSite = Guid.NewGuid();
        private const int RolesPerPerson = 14;
        private const int Inactive = 0, AnotherSite = 1, Disabled = 2, Shared = 3;

        internal sealed class Person(int number)
        {
            public int Number { get; } = number;
            public Guid Account { get; } = Guid.NewGuid();
            public Guid WebRole { get; } = Guid.NewGuid();
            public Guid User { get; } = Guid.NewGuid();
            public Guid Mapping { get; } = Guid.NewGuid();
            public Guid[] Roles { get; } = [.. Enumerable.Range(0, RolesPerPerson).Select(_ => Guid.NewGuid())];
        }

        public Dictionary<Guid, Person> People { get; } = Enumerable.Range(0, 403).ToDictionary(_ => Guid.NewGuid(), number => new Person(number));
        public ConcurrentQueue<Guid[]> Reads { get; } = new();
        public bool FailGroup { get; set; }
        public Guid[] Failed { get; private set; } = [];

        public IReadOnlyList<IReadOnlyList<Row>> Website()
        {
            var website = new Row("powerpagesite", site.WebsiteId, new Dictionary<string, object?> { ["enhancedauthorization"] = 3 });
            return [[website], [.. People.Values.Select(person => new Row("powerpagecomponent", person.WebRole, new Dictionary<string, object?>
            {
                ["name"] = $"Role {person.Number}", ["statecode"] = 0, ["powerpagecomponenttype"] = 11,
                ["content"] = $$"""{"securityrole":"{{person.Roles[0]}}"}""",
            }))], [website]];
        }

        public IReadOnlyList<IReadOnlyList<Row>> Answer(Guid[] ids, IReadOnlyList<FetchQuery> queries)
        {
            Assert.Equal(["contact", "powerpagecomponent_mspp_webrole_contact", "powerpagesusermapping"], queries.Select(query => query.Root.Name));
            var link = Assert.Single(queries[1].Root.Links);
            var website = Assert.Single(Assert.Single(link.Filters).Conditions);
            Assert.Equal("powerpagesiteid", website.Column);
            Assert.Equal(site.WebsiteId, Guid.Parse(Assert.Single(website.Values)));
            foreach (var query in queries.Skip(1))
                Assert.Equal(ids.Order(), query.Root.Filters.SelectMany(filter => filter.Conditions)
                    .Single(condition => condition.Column is "contactid" or "contact").Values.Select(Guid.Parse).Order());
            Reads.Enqueue(ids);
            var active = ids.Where(id => People[id].Number != Inactive).Reverse().Select(id => new Row("contact", id,
                new Dictionary<string, object?> { ["parentcustomerid"] = new RowReference("account", People[id].Account) })).ToArray();
            var links = ids.Select(id => new Row("powerpagecomponent_mspp_webrole_contact", Guid.NewGuid(),
                new Dictionary<string, object?> { ["contactid"] = id, ["powerpagecomponentid"] = People[id].WebRole })).ToArray();
            // Interleave contacts across more than one page of mapping rows. The provider returns all three answers or throws.
            var mappings = new List<Row>();
            for (var role = 0; role < RolesPerPerson; role++)
            {
                foreach (var id in ids)
                {
                    var person = People[id];
                    mappings.Add(new Row("powerpagesusermapping", person.Mapping, new Dictionary<string, object?>
                    {
                        ["contact"] = id, ["siteid"] = person.Number == AnotherSite ? _otherSite : site.WebsiteId, ["systemuser"] = person.User,
                        ["u.isdisabled"] = person.Number == Disabled, ["u.systemmanagedusertype"] = 1,
                        ["o.contact"] = person.Number == Shared && role == RolesPerPerson - 1 ? new RowReference("contact", People.Keys.First()) : id,
                        ["r.roleid"] = new RowReference("role", person.Roles[role]),
                    }));
                }
                if (FailGroup && mappings.Count > DataverseReader.FullPage)
                {
                    Failed = ids;
                    throw new PortaqorException(ErrorCode.Unavailable, "The rest of the mappings could not be read.");
                }
            }
            return [active, links, mappings];
        }

        public void Check(SiteModel portal, Guid id, ContactFacts answer)
        {
            var person = People[id];
            var (mapping, user, refusal) = MappedUserDirectory.Find(portal, id, answer);
            if (person.Number == Inactive) Assert.Same(ContactFacts.Inactive, answer);
            else
            {
                Assert.True(answer.IsActive);
                Assert.Equal(person.Account, answer.ParentAccount);
                Assert.Equal(person.WebRole, Assert.Single(answer.AssignedRoles));
                Assert.Equal(person.WebRole, Assert.Single(portal.RolesOf(answer.AssignedRoles)));
                var own = Assert.Single(answer.Mappings);
                Assert.Equal(person.User, own.User);
                Assert.Equal(person.Number == AnotherSite ? _otherSite : site.WebsiteId, own.Website);
                Assert.Equal(person.Number != Disabled, own.IsUsable);
                Assert.Equal(person.Number == Shared, own.IsShared);
                Assert.Equal(person.Roles.Order(), own.SecurityRoles.Order());
            }
            if (person.Number is Inactive or AnotherSite or Disabled or Shared)
            {
                Assert.Null(user);
                Assert.Null(mapping);
                Assert.NotNull(refusal);
            }
            else
            {
                Assert.Null(refusal);
                Assert.Equal(person.User, user!.Id);
                Assert.Contains(portal.Roles[person.WebRole].SecurityRole!.Value, mapping!.SecurityRoles);
            }
        }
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
        public EnhancedContacts? Enhanced { get; init; }

        public TaskCompletionSource? Held { get; set; }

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
            new(Enhanced is null
                ? table == "adx_website" ? AfterImageTests.Table(table) : null
                : table == "powerpagesite" ? AfterImageTests.Table(table, ("enhancedauthorization", ColumnKind.Choice, [])) : null);

        public async Task<IReadOnlyList<IReadOnlyList<Row>>> QueryManyAsync(
            EnvironmentRuntime environment, IReadOnlyList<FetchQuery> queries, DataversePurpose purpose, CancellationToken cancellationToken)
        {
            if (queries[0].Root.Name == "adx_website") return [[new Row("adx_website", site.WebsiteId, new Dictionary<string, object?>())], [], [], []];
            if (queries[0].Root.Name == "powerpagesite") return Enhanced!.Website();
            var ids = queries[0].Root.Filters[0].Conditions[0].Values.Select(Guid.Parse).ToArray();
            var skipped = Inactive;
            Sizes.Enqueue(ids.Length);
            if (Held is not null) await Held.Task.WaitAsync(cancellationToken);
            if (Fails) throw new PortaqorException(ErrorCode.Unavailable, "Away.");
            if (Enhanced is not null) return Enhanced.Answer(ids, queries);
            return [
                [.. ids.Where(id => id != skipped).Reverse().Select(id => new Row("contact", id, new Dictionary<string, object?> { ["parentcustomerid"] = new RowReference("account", id) }))],
                [.. ids.Select(id => new Row("adx_webrole_contact", id, new Dictionary<string, object?> { ["contactid"] = id, ["adx_webroleid"] = id }))],
            ];
        }

        public Task<IReadOnlyList<Row>> QueryAsync(EnvironmentRuntime environment, FetchQuery query, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Row>?> FindRowsAsync(
            EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>?> FindIdsAsync(EnvironmentRuntime environment, string table, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Guid> ReadOrganizationAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>?> FindWithDescendantsAsync(
            EnvironmentRuntime environment, string table, IReadOnlyCollection<Guid> roots, int most, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RolePrivilege>> ReadRolePrivilegesAsync(EnvironmentRuntime environment, Guid roleId, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> HasEnabledUserAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> FindRootRolesAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ChangePage> ReadChangesAsync(EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, string? marker, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ApplicationIdentity> WhoAmIAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
