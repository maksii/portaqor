using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>New rows whose ID the handler chose: a row of the same job counts as created, and any other is a conflict.</summary>
public sealed class ChosenIdTests(PostgresFixture postgres)
{
    private const string Secret = "The title of somebody else";
    private static readonly Guid Ada = Guid.CreateVersion7();
    private static readonly Guid Ben = Guid.CreateVersion7();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>What the handler does before it creates, and after it with the result. Both can throw.</summary>
    private Func<CreateJobContext, Task> _before = _ => Task.CompletedTask;
    private Func<CreateJobContext, Task> _after = _ => Task.CompletedTask;
    private Func<CreateJobContext, IReadOnlyList<Guid>>? _ids;
    private string _database = "";

    /// <summary>The ways to create.</summary>
    public static TheoryData<string, bool, bool> Ways()
    {
        var ways = new TheoryData<string, bool, bool>();
        foreach (var site in (string[])["Standard", "PortalUser"])
            foreach (var asApplication in (bool[])[false, true])
                foreach (var many in (bool[])[false, true]) ways.Add(site, asApplication, many);
        return ways;
    }

    private void Register(PortaqorBuilder p)
    {
        p.Job<Plan, Made>("case.import").OnCreate("smp_case").Allow(Rule.Baseline()).Writes("smp_title").Lookup("smp_contactid", "contact").ChangesAccess("smp_contactid").StartableByPages().Handle(async (context, input, cancel) =>
        {
            var ids = _ids?.Invoke(context) ?? [.. Enumerable.Range(0, input.Many ? 3 : 1).Select(i => context.StepId($"case-{i}"))];
            return await context.StepAsync("create", async (_, stop) =>
            {
                await _before(context);
                var made = await CreateAsync(context.NewRecords, context.AsApplication("test"), input, ids, stop);
                await _after(context);
                return made;
            }, cancel);
        });
        p.Operation<Chosen, Made>("case.create").OnCreate("smp_case").Allow(Rule.Baseline()).Writes("smp_title").Lookup("smp_contactid", "contact").ChangesAccess("smp_contactid").Handle((context, input, cancel) =>
            CreateAsync(context.NewRecords, context.AsApplication("test"), new Plan(input.AsApplication, input.Many), input.Ids, cancel));
    }

    private static async Task<Made> CreateAsync(INewRecords rows, IDataverse dataverse, Plan plan, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        try
        {
            if (!plan.Many)
            {
                var values = new { smp_title = "row 0" };
                var id = plan.AsApplication ? await dataverse.CreateAsync("smp_case", ids[0], values, cancellationToken) : await rows.CreateAsync(ids[0], values, cancellationToken);
                return new Made([id], []);
            }

            RowCreate[] creates = [.. ids.Select((id, i) => new RowCreate(id, new { smp_title = $"row {i}" }))];
            var result = await (plan.AsApplication ? dataverse.CreateManyAsync("smp_case", creates, cancellationToken) : rows.CreateManyAsync(creates, cancellationToken));
            return new Made(result.Ids, [.. result.Failures.Select(failure => $"{failure.Index} {failure.Reason}")]);
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Conflict)
        {
            return new Made([null], [$"0 conflict {exception.Message}"]);
        }
    }

    private async Task<World> StartAsync(string site)
    {
        var dataverse = await new FakeDataverse("main").StartAsync();
        var portal = await new FakePortal().StartAsync();
        dataverse.Table("smp_Case", table => table.Lookup("smp_ContactId", "contact", "smp_contact_smp_case"), name: "smp_Title");
        foreach (var (id, name) in new[] { (Ada, "Ada"), (Ben, "Ben") }) dataverse.Add("contact", id, new { fullname = name });
        var acts = site is "PortalUser";
        var website = dataverse.Site("customers", acts ? DataModel.Enhanced : DataModel.Standard);
        if (acts) website.SetEnhancedAuthorization(3);
        var role = website.Role("Agent");
        website.Permission("own", "smp_case", Scope.Contact, Rights.All, [role], "smp_contact_smp_case");
        website.Permission("me", "contact", Scope.Self, Rights.All, [role]);
        foreach (var contact in new[] { Ada, Ben })
        {
            website.Assign(contact, role);
            if (acts) website.MapUser(contact);
        }

        var product = await Product.StartAsync(postgres, Register, new ProductOptions
        {
            Sites = [new ProductSite("customers", dataverse, website, portal, acts ? "Enhanced" : "Standard", acts ? "PortalUser" : null)],
            // A lost worker is found at once.
            Services = services => services.AddSingleton(new EngineTimes { PollEvery = TimeSpan.FromSeconds(0.2), SweepEvery = TimeSpan.FromSeconds(0.2), SweepAfterConnected = TimeSpan.FromSeconds(1) }),
        });
        _database = product.Database;
        return new World(product, dataverse, portal);
    }

    private sealed record World(Product Product, FakeDataverse Dataverse, FakePortal Portal) : IAsyncDisposable
    {
        public IReadOnlyList<Portaqor.Testing.DataverseRequest> Creates => [.. Dataverse.Requests.Writes.Where(write => write.Method == "POST" && write.Table == "smp_case")];

        public async Task<Guid> StartJobAsync(bool asApplication, bool many, Guid? contact = null)
        {
            var answer = await CallAsync("jobs/case.import", new { asApplication, many }, contact);
            Assert.True(answer.Status == 202, answer.Text);
            return answer.Json.GetProperty("id").GetGuid();
        }

        public Task<PageAnswer> CallAsync(string path, object input, Guid? contact = null) =>
            new PageCall(Product.Url, Product.Site.Name, Portal.Url, Portal.Token(contact ?? Ada), path, input).SendAsync();

        /// <summary>Waits for the end. A job that is queued again does not wait for its delay.</summary>
        public async Task<(List<Guid?> Ids, string Failures, int Attempt)> EndAsync(Guid job)
        {
            await Eventually.TrueAsync(async () =>
            {
                await ScalarAsync(Product.Database, "UPDATE portaqor.job SET run_after = now() WHERE id = $1 AND state = 'queued' AND attempt > 0", job);
                return await ScalarAsync(Product.Database, "SELECT state FROM portaqor.job WHERE id = $1", job) is "succeeded" or "failed";
            }, TimeSpan.FromSeconds(60));
            Assert.Equal("succeeded", await ScalarAsync(Product.Database, "SELECT state FROM portaqor.job WHERE id = $1", job));
            var ids = (string[])(await ScalarAsync(Product.Database, "SELECT ARRAY(SELECT coalesce(value, '-') FROM portaqor.job, jsonb_array_elements_text(result->'ids') WHERE id = $1)", job))!;
            return ([.. ids.Select(id => id == "-" ? (Guid?)null : Guid.Parse(id))],
                (string)(await ScalarAsync(Product.Database, "SELECT coalesce((SELECT string_agg(value, ', ') FROM jsonb_array_elements_text(result->'failures')), '') FROM portaqor.job WHERE id = $1", job))!,
                (int)(await ScalarAsync(Product.Database, "SELECT attempt FROM portaqor.job WHERE id = $1", job))!);
        }

        public async ValueTask DisposeAsync()
        {
            await Product.DisposeAsync();
            await Portal.DisposeAsync();
            await Dataverse.DisposeAsync();
        }
    }

    private static async Task<object?> ScalarAsync(string database, string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await command.ExecuteScalarAsync(Token);
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_single_chosen_row_goes_directly_to_its_entity_set(string site, bool asApplication, bool many)
    {
        await using var world = await StartAsync(site);
        _ids = _ => [Guid.NewGuid()];
        var (ids, failures, _) = await world.EndAsync(await world.StartJobAsync(asApplication, many));
        Assert.Empty(failures);
        Assert.Single(ids);
        var request = Assert.Single(world.Dataverse.Requests.All, IsCreate);
        Assert.Empty(request.Parts);
        Assert.Equal("smp_case", request.Table);
        Assert.Contains("smp_cases?", request.DecodedAddress, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(site == "PortalUser" && !asApplication, request.Headers.Keys.Contains("MSCRMCallerID", StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The worker is lost: its lease is over, and what it stores from now on is refused.</summary>
    private async Task LoseWorkerAsync(Guid job)
    {
        // The engine of this process still lives and can renew the lease in between.
        await Eventually.TrueAsync(async () =>
        {
            await ScalarAsync(_database, "UPDATE portaqor.job SET lease_until = now() - interval '1 minute' WHERE id = $1 AND state = 'running' AND attempt = 1", job);
            return await ScalarAsync(_database, "SELECT state <> 'running' OR attempt > 1 FROM portaqor.job WHERE id = $1", job) is true;
        }, TimeSpan.FromSeconds(60));
    }

    /// <summary>Dataverse has stored the rows, and the worker is gone before it saved the step.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_worker_lost_after_the_rows_were_stored_leaves_each_row_once_and_the_step_returns_their_ids(string site, bool asApplication, bool many)
    {
        await using var world = await StartAsync(site);
        IReadOnlyList<Guid> first = [];
        _after = async context =>
        {
            if (context.Attempt > 1) return;
            first = [.. world.Dataverse.Rows("smp_case").Select(row => row.Id)];
            await LoseWorkerAsync(context.JobId);
        };

        var job = await world.StartJobAsync(asApplication, many);
        var (ids, failures, attempt) = await world.EndAsync(job);

        Assert.Equal((many ? 3 : 1, "", 2), (ids.Count, failures, attempt));
        Assert.Equal(1L, await ScalarAsync(_database, "SELECT count(*) FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'worker_lost'", job));
        Assert.Equal(ids.Order(), world.Dataverse.Rows("smp_case").Select(row => (Guid?)row.Id).Order());
        Assert.Equal(ids.Order(), first.Select(id => (Guid?)id).Order());
        Assert.Equal(Enumerable.Range(0, ids.Count).Select(i => $"row {i}"), ids.Select(id => (string?)world.Dataverse.Find("smp_case", id!.Value)!["smp_title"]));
        Assert.Equal((long)ids.Count, await ScalarAsync(_database, "SELECT count(*) FROM portaqor.created_row WHERE job_id = $1 AND environment = 'main' AND row_table = 'smp_case'", job));
        // On a site that acts for its contacts the rows are from the user of the contact.
        if (!asApplication) Assert.All(world.Creates, create => Assert.Equal(site is "PortalUser", create.Headers.Keys.Contains("MSCRMCallerID", StringComparer.OrdinalIgnoreCase)));
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_foreign_row_with_the_id_is_a_conflict_that_tells_nothing_about_it(string site, bool asApplication, bool many)
    {
        await using var world = await StartAsync(site);
        var foreign = world.Dataverse.Add("smp_case", new { smp_title = Secret, smp_contactid = Ben });
        var before = world.Dataverse.Find("smp_case", foreign)!.ETag;
        Guid[] chosen = many ? [Guid.NewGuid(), foreign, Guid.NewGuid()] : [foreign];
        _ids = _ => chosen;

        var job = await world.StartJobAsync(asApplication, many);
        var (ids, failures, _) = await world.EndAsync(job);
        // Outside a job no row is from the same job.
        var answer = await world.CallAsync("operations/case.create", new { asApplication, many, ids = many ? [Guid.NewGuid(), foreign, Guid.NewGuid()] : chosen });

        Assert.True(answer.Status == 200, answer.Text);
        Assert.Equal(many ? new Guid?[] { chosen[0], null, chosen[2] } : [null], ids);
        Assert.StartsWith(many ? "1 conflict" : "0 conflict", failures, StringComparison.Ordinal);
        Assert.StartsWith(many ? "1 conflict" : "0 conflict", answer.Json.GetProperty("failures")[0].GetString(), StringComparison.Ordinal);
        Assert.Equal(1, answer.Json.GetProperty("failures").GetArrayLength());
        Assert.Equal(before, world.Dataverse.Find("smp_case", foreign)!.ETag);
        Assert.Equal(many ? 5 : 1, world.Dataverse.Rows("smp_case").Count);
        foreach (var text in new[] { failures, answer.Text, world.Product.Logs.ToString(), await Product.StoredAsync(_database) })
        {
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
            Assert.DoesNotContain($"{Ben}", text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(many ? 2L : 0L, await ScalarAsync(_database, "SELECT count(*) FROM portaqor.created_row"));
    }

    /// <summary>The row of somebody else arrives between the question and the create. No later attempt may take it for its own.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_foreign_row_that_is_faster_stays_a_conflict_in_the_next_attempt(bool many)
    {
        await using var world = await StartAsync("Standard");
        var ids = many ? new[] { Guid.NewGuid(), Guid.NewGuid() } : [Guid.NewGuid()];
        _ids = _ => ids;
        BeforeFirstCreate(world, () => world.Dataverse.Add("smp_case", ids[0], new { smp_title = Secret, smp_contactid = Ben }));
        _after = context => context.Attempt == 1 ? throw new PortaqorException(ErrorCode.Unavailable, "As asked.") : Task.CompletedTask;

        var (made, failures, attempt) = await world.EndAsync(await world.StartJobAsync(false, many));

        Assert.Equal(2, attempt);
        Assert.Equal(many ? new Guid?[] { null, ids[1] } : [null], made);
        Assert.StartsWith("0 conflict", failures, StringComparison.Ordinal);
        Assert.Equal(Secret, world.Dataverse.Find("smp_case", ids[0])!["smp_title"]);
    }

    /// <summary>The first attempt knows that Dataverse did not take its row. So what is there later is not from this job.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_foreign_row_after_a_refused_create_is_a_conflict(bool many)
    {
        await using var world = await StartAsync("Standard");
        var id = Guid.NewGuid();
        _ids = _ => [id];
        world.Dataverse.Faults.Add(Fault.Error(400, "0x80040203", "Refused by a plug-in."), IsCreate, 1);
        _before = async context =>
        {
            if (context.Attempt > 1) return;
            await Assert.ThrowsAsync<PortaqorException>(() => context.NewRecords.CreateAsync(id, new { smp_title = "refused" }, Token));
            world.Dataverse.Add("smp_case", id, new { smp_title = Secret, smp_contactid = Ben });
            throw new PortaqorException(ErrorCode.Unavailable, "As asked.");
        };

        var (made, failures, attempt) = await world.EndAsync(await world.StartJobAsync(false, many));

        Assert.Equal((2, null), (attempt, made.Single()));
        Assert.StartsWith("0 conflict", failures, StringComparison.Ordinal);
    }

    /// <summary>The request of the lost worker reaches Dataverse only after the next attempt has asked for the row.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_row_of_an_earlier_attempt_that_arrives_late_counts_as_created(bool many)
    {
        await using var world = await StartAsync("Standard");
        var ids = many ? new[] { Guid.NewGuid(), Guid.NewGuid() } : [Guid.NewGuid()];
        _ids = _ => ids;
        // The first request is lost on its way, as far as the job can know.
        world.Dataverse.Faults.Add(Fault.DropBefore(), IsCreate, 1);
        _before = context =>
        {
            if (context.Attempt == 2) BeforeFirstCreate(world, () => world.Dataverse.Add("smp_case", ids[0], new { smp_title = "row 0", smp_contactid = Ada }));
            return Task.CompletedTask;
        };

        var (made, failures, attempt) = await world.EndAsync(await world.StartJobAsync(false, many));

        Assert.Equal((2, ""), (attempt, failures));
        Assert.Equal(ids.Select(id => (Guid?)id), made);
        Assert.Equal(ids.Length, world.Dataverse.Rows("smp_case").Count);
    }

    [Fact]
    public async Task Another_job_gets_an_id_only_when_its_job_is_finished_and_left_no_row()
    {
        await using var world = await StartAsync("Standard");
        var id = Guid.NewGuid();
        _ids = _ => [id];
        // The first job never learns whether its row arrived, and waits before it ends.
        world.Dataverse.Faults.Add(Fault.DropBefore(), IsCreate, 1);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lost = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var isFirst = 0;
        _before = async context =>
        {
            if (Interlocked.Exchange(ref isFirst, 1) != 0) return;
            await Assert.ThrowsAsync<PortaqorException>(() => context.NewRecords.CreateAsync(id, new { smp_title = "lost" }, Token));
            lost.SetResult(context.JobId);
            await go.Task;
            throw new PermanentJobException("As asked.");
        };

        var first = await world.StartJobAsync(false, false);
        Assert.Equal(first, await lost.Task.WaitAsync(TimeSpan.FromSeconds(30), Token));
        var (_, during, _) = await world.EndAsync(await world.StartJobAsync(false, false, Ben));
        go.SetResult();
        await Eventually.TrueAsync(async () => await ScalarAsync(_database, "SELECT state FROM portaqor.job WHERE id = $1", first) is "failed");
        var (made, after, _) = await world.EndAsync(await world.StartJobAsync(false, false, Ben));
        // Now there is a row, and that its job is finished makes it nobody else's.
        var (_, last, _) = await world.EndAsync(await world.StartJobAsync(false, false, Ben));

        Assert.StartsWith("0 conflict", during, StringComparison.Ordinal);
        Assert.Equal((id, ""), (made.Single(), after));
        Assert.StartsWith("0 conflict", last, StringComparison.Ordinal);
        Assert.Single(world.Dataverse.Rows("smp_case"));
    }

    [Fact]
    public async Task A_row_that_the_rule_refuses_is_neither_asked_for_nor_claimed()
    {
        await using var world = await StartAsync("Standard");
        var foreign = world.Dataverse.Add("smp_case", new { smp_title = Secret, smp_contactid = Ben });
        var refused = new List<ErrorCode>();
        _before = async context =>
        {
            foreach (var id in new[] { foreign, Guid.NewGuid() })
                refused.Add((await Assert.ThrowsAsync<PortaqorException>(() => context.NewRecords.CreateAsync(id, new { smp_contactid = Ben }, Token))).Code);
            await Assert.ThrowsAsync<ArgumentException>(() => context.NewRecords.CreateAsync(Guid.Empty, new { smp_title = "x" }, Token));
            await Assert.ThrowsAsync<ArgumentException>(() => context.AsApplication("test").CreateManyAsync("smp_case", [new RowCreate(foreign, new { }), new RowCreate(foreign, new { })], Token));
            Assert.Empty((await context.NewRecords.CreateManyAsync(Array.Empty<RowCreate>(), Token)).Ids);
        };

        var (ids, _, _) = await world.EndAsync(await world.StartJobAsync(false, false));

        // Whether the ID is taken makes no difference to somebody who may not create the row.
        Assert.Equal([ErrorCode.Denied, ErrorCode.Denied], refused);
        Assert.Equal(1L, await ScalarAsync(_database, "SELECT count(*) FROM portaqor.created_row"));
        Assert.NotNull(world.Dataverse.Find("smp_case", ids.Single()!.Value));
    }

    [Fact]
    public async Task A_step_id_is_the_same_in_every_attempt_and_different_for_each_name_part_and_job()
    {
        await using var world = await StartAsync("Standard");
        var seen = new Dictionary<(Guid Job, int Attempt), Guid[]>();
        _before = context =>
        {
            Guid[] ids = [context.StepId("a"), context.StepId("a"), context.StepId("b"), context.StepId("A")];
            context.Call.Run.BeginPart("part");
            lock (seen) seen[(context.JobId, context.Attempt)] = [.. ids, context.StepId("a")];
            Assert.Throws<ArgumentException>(() => context.StepId(" "));
            Assert.Throws<ArgumentException>(() => context.StepId(new string('a', 201)));
            Assert.Throws<ArgumentException>(() => context.StepId("a\nb"));
            return context.Attempt == 1 ? throw new PortaqorException(ErrorCode.Unavailable, "As asked.") : Task.CompletedTask;
        };

        var (first, second) = (await world.StartJobAsync(false, false), await world.StartJobAsync(false, false, Ben));
        await world.EndAsync(first);
        await world.EndAsync(second);

        Assert.Equal(seen[(first, 1)], seen[(first, 2)]);
        Assert.Equal(seen[(first, 1)][0], seen[(first, 1)][1]);
        Assert.Equal(8, seen[(first, 1)].Concat(seen[(second, 1)]).Distinct().Count());
        Assert.All(seen[(first, 1)], id => Assert.Equal('8', id.ToString("D", CultureInfo.InvariantCulture)[14]));
    }

    private static bool IsCreate(Portaqor.Testing.DataverseRequest request) =>
        request.Method == "POST" && (request.Table == "smp_case" || request.Parts.Any(part => part.Method == "POST" && part.Table == "smp_case"));

    /// <summary>Adds a row when the next create is on its way, before Dataverse looks at it.</summary>
    private static void BeforeFirstCreate(World world, Action add)
    {
        var added = 0;
        world.Dataverse.Faults.Add(Fault.Delay(TimeSpan.Zero), request =>
        {
            if (!IsCreate(request) || Interlocked.Exchange(ref added, 1) != 0) return false;
            add();
            return true;
        }, 1);
    }

    public sealed record Plan(bool AsApplication, bool Many);

    public sealed record Chosen(bool AsApplication, bool Many, IReadOnlyList<Guid> Ids);

    public sealed record Made(IReadOnlyList<Guid?> Ids, IReadOnlyList<string> Failures);
}
