using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Portaqor.Definitions;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Pipeline;
using Portaqor.Storage;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.PageWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>Operations of signed-in contacts.</summary>
public sealed class OperationTests(PostgresFixture postgres)
{
    private static readonly Guid Case = Guid.Parse("0a000000-0000-4000-8000-000000000001");

    private readonly Cases _cases = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<PageWorld> StartAsync(int instances = 1, int sites = 1, string? database = null, bool isNew = true, Dictionary<string, string?>? settings = null)
    {
        var world = await PageWorld.StartAsync(postgres, _cases.Register, settings, instances: instances, sites: sites, database: database);
        world.Access.Rows[Case] = "v1";
        if (isNew) await Cases.CreateTableAsync(world);
        return world;
    }

    private static Task<long> EffectsAsync(PageWorld world) => world.QueryAsync<long>("SELECT count(*) FROM public.effect");

    private static Task<string> KeyStateAsync(PageWorld world) => world.QueryAsync<string>("SELECT coalesce(string_agg(state, ','), 'none') FROM portaqor.request_key");

    [Fact]
    public async Task The_request_key_protects_both_digests()
    {
        await using var world = await StartAsync(instances: 2);
        var input = new Question("yes");
        var key = NewKey();
        var file = ("a.txt", "short"u8.ToArray());
        Assert.Equal("200", (await world.RunAsync(Ada, "upload", input, key, file: file)).Outcome);
        Assert.Equal("200", (await world.RunAsync(Ada, "upload", input, key, on: world.Second, file: file)).Outcome);
        Assert.Equal("422 key_reused", (await world.RunAsync(Ada, "upload", new Question("no"), key, file: file)).Outcome);
        Assert.Equal("422 key_reused", (await world.RunAsync(Ada, "upload", input, key, file: ("a.txt", "other"u8.ToArray()))).Outcome);
        Assert.Equal("200", (await world.RunAsync(Ada, "upload", input, NewKey(), file: file)).Outcome);
        Assert.Equal(2, _cases.Runs);
        Assert.Equal(2L, await world.QueryAsync<long>("SELECT count(DISTINCT content_hash) FROM portaqor.request_key"));
        Assert.Equal(2L, await world.QueryAsync<long>("SELECT count(DISTINCT file_hash) FROM portaqor.request_key"));
    }

    [Fact]
    public async Task An_older_instance_can_still_finish_its_claim()
    {
        await using var world = await StartAsync(instances: 2);
        var input = new Save(Case, "yes");
        var key = NewKey();
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _cases.Work = async (_, value, _) => { await go.Task; return value.Text; };
        var first = world.RunAsync(Ada, "case.save", input, key);
        try
        {
            await Eventually.TrueAsync(() => _cases.Runs == 1);
            // Put the pre-upgrade digest on the still running claim.
            var old = KeyHash.Of("operation case.save"u8.ToArray(), new InputContract(typeof(Save)).Hash(input));
            await world.QueryAsync<Guid>($"UPDATE portaqor.request_key SET content_hash = decode('{Convert.ToHexString(old)}', 'hex') RETURNING owner");
            Assert.Equal("409 in_progress", (await world.RunAsync(Ada, "case.save", input, key, on: world.Second)).Outcome);
            Assert.Equal("422 key_reused", (await world.RunAsync(Ada, "case.save", input with { Text = "no" }, key, on: world.Second)).Outcome);
        }
        finally
        {
            go.SetResult();
        }

        Assert.Equal("200", (await first).Outcome);
        Assert.Equal("200", (await world.RunAsync(Ada, "case.save", input, key, on: world.Second)).Outcome);
        Assert.Equal(1, _cases.Runs);
    }

    [Fact]
    public async Task A_double_click_on_two_instances_does_the_work_once()
    {
        await using var world = await StartAsync(instances: 2);
        var go = new TaskCompletionSource();
        _cases.Work = async (_, input, _) =>
        {
            await go.Task;
            return input.Text;
        };
        var key = NewKey();
        var first = world.RunAsync(Ada, "case.save", new Save(Case, "one"), key);
        await Eventually.TrueAsync(() => _cases.Runs == 1);

        // While the first one runs, on the other instance and on the same.
        Assert.Equal("409 in_progress", (await world.RunAsync(Ada, "case.save", new Save(Case, "one"), key, on: world.Second)).Outcome);
        Assert.Equal("409 in_progress", (await world.RunAsync(Ada, "case.save", new Save(Case, "one"), key)).Outcome);
        Assert.Equal("422 key_reused", (await world.RunAsync(Ada, "case.save", new Save(Case, "two"), key, on: world.Second)).Outcome);
        go.SetResult();
        var answer = await first;
        var repeated = await world.RunAsync(Ada, "case.save", new Save(Case, "one"), key, on: world.Second);

        Assert.Equal(("200", """{"text":"one","run":1}"""), (answer.Outcome, answer.Text));
        Assert.Equal(("200", 1), (repeated.Outcome, repeated.Json.GetProperty("run").GetInt32()));
        Assert.Equal("422 key_reused", (await world.RunAsync(Ada, "case.save", new Save(Case, "two"), key)).Outcome);
        Assert.Equal((1, 1, 1L), (_cases.Runs, _cases.Writes, await EffectsAsync(world)));
    }

    [Fact]
    public async Task Of_many_simultaneous_calls_with_one_key_one_runs()
    {
        await using var world = await StartAsync(instances: 2);
        for (var round = 0; round < 10; round++)
        {
            var key = NewKey();
            var input = new Save(Case, $"round {round}");
            var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => world.RunAsync(Ada, "case.save", input, key, on: i % 2 == 0 ? world.First : world.Second)));

            Assert.Contains(answers, answer => answer.Status == 200);
            Assert.All(answers, answer => Assert.Contains(answer.Outcome, (string[])["200", "409 in_progress"]));
            Assert.Single(answers.Where(answer => answer.Status == 200).Select(answer => answer.Json.GetProperty("run").GetInt32()).Distinct());
        }

        Assert.Equal((10, 10L), (_cases.Runs, await EffectsAsync(world)));
    }

    [Fact]
    public async Task A_page_that_lost_its_connection_gets_the_first_answer()
    {
        await using var world = await StartAsync();
        var go = new TaskCompletionSource();
        var wasStopped = false;
        _cases.Work = async (_, input, cancellationToken) =>
        {
            await go.Task;
            wasStopped = cancellationToken.IsCancellationRequested;
            return input.Text;
        };
        var key = NewKey();
        using var page = new CancellationTokenSource();
        var first = world.RunAsync(Ada, "case.save", new Save(Case, "one"), key, aborted: page.Token);
        await Eventually.TrueAsync(() => _cases.Runs == 1);
        await page.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        // The server notices it now, and the handler still works.
        await Task.Delay(200, Token);
        go.SetResult();
        await Eventually.TrueAsync(async () => await KeyStateAsync(world) == "done");

        var second = await world.RunAsync(Ada, "case.save", new Save(Case, "one"), key);

        Assert.False(wasStopped);
        Assert.Equal(("200", 1), (second.Outcome, second.Json.GetProperty("run").GetInt32()));
        Assert.Equal((1, 1L), (_cases.Runs, await EffectsAsync(world)));
    }

    [Fact]
    public async Task Permission_is_checked_before_a_stored_answer()
    {
        await using var world = await StartAsync();
        var (saved, deleted) = (NewKey(), NewKey());
        Assert.Equal("200", (await world.RunAsync(Ada, "case.save", new Save(Case, "secret answer"), saved)).Outcome);
        Assert.Equal("200", (await world.RunAsync(Ada, "case.delete", new Save(Case, "x"), deleted)).Outcome);
        world.Access.Rows.TryRemove(Case, out _);

        // The row is gone because of the first call, so nobody can pass its check. That is no refusal.
        var again = await world.RunAsync(Ada, "case.delete", new Save(Case, "x"), deleted);
        Assert.Equal(("200 already_done", 1), (again.Outcome, _cases.Writes - 1));
        Assert.Equal(["type", "title", "status", "code", "reference"], again.Json.EnumerateObject().Select(member => member.Name));
        // For everything else it is like a row that never existed.
        Assert.Equal("403 denied", (await world.RunAsync(Ada, "case.delete", new Save(Case, "y"), deleted)).Outcome);
        Assert.Equal("403 denied", (await world.RunAsync(Ada, "case.delete", new Save(Case, "x"))).Outcome);
        Assert.Equal("403 denied", (await world.RunAsync(Ben, "case.delete", new Save(Case, "x"), deleted)).Outcome);
        Assert.Equal("403 denied", (await world.RunAsync(Ada, "case.save", new Save(Case, "secret answer"), saved)).Outcome);

        // Without the role nothing is told, not even that the work was done.
        world.Access.Refused[Ada] = true;
        Assert.Equal("403 denied", (await world.RunAsync(Ada, "case.delete", new Save(Case, "x"), deleted)).Outcome);
        world.Access.Rows[Case] = "v2";
        var refused = await world.RunAsync(Ada, "case.save", new Save(Case, "secret answer"), saved);
        Assert.Equal("403 denied", refused.Outcome);
        Assert.DoesNotContain("secret answer", refused.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repeated_save_with_the_old_version_is_no_conflict_with_itself()
    {
        await using var world = await StartAsync();
        _cases.Work = (_, input, _) =>
        {
            world.Access.Rows[Case] = "v2";
            return Task.FromResult(input.Text);
        };
        var key = NewKey();
        var first = await world.RunAsync(Ada, "case.save", new Save(Case, "one", "v1"), key);
        var repeated = await world.RunAsync(Ada, "case.save", new Save(Case, "one", "v1"), key);
        var late = NewKey();
        var other = await world.RunAsync(Ben, "case.save", new Save(Case, "two", "v1"), late);

        Assert.Equal(("200", "200", "409 conflict"), (first.Outcome, repeated.Outcome, other.Outcome));
        Assert.Equal(1, repeated.Json.GetProperty("run").GetInt32());
        // The conflict changed nothing, so the key is free again.
        world.Access.Rows[Case] = "v1";
        Assert.Equal("200", (await world.RunAsync(Ben, "case.save", new Save(Case, "two", "v1"), late)).Outcome);
        // Without a version nothing is compared.
        Assert.Equal("200", (await world.RunAsync(Ben, "case.save", new Save(Case, "three", ""))).Outcome);
        Assert.Equal(3, _cases.Runs);
    }

    [Fact]
    public async Task A_key_counts_for_one_content_contact_site_and_operation()
    {
        await using var world = await StartAsync(instances: 1, sites: 3);
        var key = NewKey();
        Assert.Equal(1, await RunOfAsync(Ada, "case.save", $$"""{"id":"{{Case}}","text":"one"}"""));
        // The same content in another form.
        Assert.Equal(1, await RunOfAsync(Ada, "case.save", $$"""  { "text" : "\u006fne", "version":null, "id":"{{Case}}" }  """));
        // The same key in another place.
        Assert.Equal(2, await RunOfAsync(Ben, "case.save", $$"""{"id":"{{Case}}","text":"one"}"""));
        Assert.Equal(3, await RunOfAsync(Ada, "case.audited", $$"""{"id":"{{Case}}","text":"one"}"""));
        Assert.Equal(4, await RunOfAsync(Ada, "case.save", $$"""{"id":"{{Case}}","text":"one"}""", "partners"));
        Assert.Equal(5, await RunOfAsync(Ada, "case.save", $$"""{"id":"{{Case}}","text":"one"}""", "shop"));

        Assert.Equal(0L, await world.QueryAsync<long>($"SELECT count(*) FROM portaqor.request_key k WHERE k::text LIKE '%{key}%' OR k.content_hash = decode('{Convert.ToHexString(Encoding.UTF8.GetBytes(key))}', 'hex')"));
        foreach (var wrong in new[] { null, "", "0123456789abcde", "0123456789abcdef!", new string('a', 129) })
        {
            var refused = await world.RunAsync(Ada, "case.save", new Save(Case, "one"), change: request =>
            {
                request.Headers.Remove("Idempotency-Key");
                if (wrong is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", wrong);
            });
            Assert.True(refused.Outcome == "400 invalid", $"{wrong}: {refused.Outcome}");
            Assert.True(refused.Json.GetProperty("errors").TryGetProperty("Idempotency-Key", out _));
        }

        Assert.Equal(5, _cases.Runs);

        async Task<int> RunOfAsync(Guid contact, string operation, string json, string site = "customers") =>
            (await world.RunAsync(contact, operation, json, key, site: site)).Json.GetProperty("run").GetInt32();
    }

    [Fact]
    public async Task A_discarded_result_is_nowhere_in_the_database_and_a_repeated_call_only_hears_of_the_success()
    {
        await using var world = await StartAsync(instances: 2);
        _cases.Work = (_, _, _) => Task.FromResult("Invented Person");
        var (discarded, kept) = (NewKey(), NewKey());

        var first = await world.RunAsync(Ada, "case.peek", new Save(Case, "one"), discarded);
        Assert.Equal(("200", "Invented Person"), (first.Outcome, first.Json.GetProperty("text").GetString()));
        Assert.Equal("done|200|", await world.QueryAsync<string>("SELECT concat_ws('|', state, status, coalesce(result::text, '')) FROM portaqor.request_key"));
        Assert.Equal(0L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.audit_entry a WHERE a::text LIKE '%Invented%'"));

        foreach (var instance in new[] { world.First, world.Second })
        {
            var again = await world.RunAsync(Ada, "case.peek", new Save(Case, "one"), discarded, on: instance);
            Assert.Equal("200 already_done", again.Outcome);
            Assert.DoesNotContain("Invented", again.Text, StringComparison.Ordinal);
        }

        Assert.Equal((1, 1, 1L), (_cases.Runs, _cases.Writes, await EffectsAsync(world)));
        Assert.Equal("422 key_reused", (await world.RunAsync(Ada, "case.peek", new Save(Case, "two"), discarded)).Outcome);
        world.Access.Refused[Ada] = true;
        Assert.Equal("403 denied", (await world.RunAsync(Ada, "case.peek", new Save(Case, "one"), discarded)).Outcome);
        world.Access.Refused.Clear();

        // Without the option nothing has changed.
        await world.RunAsync(Ada, "case.save", new Save(Case, "one"), kept);
        Assert.Contains("Invented Person", (await world.RunAsync(Ada, "case.save", new Save(Case, "one"), kept)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_result_that_an_older_version_stored_is_not_repeated_once_the_operation_discards_it()
    {
        await using var world = await StartAsync();
        var key = NewKey();
        await world.RunAsync(Ada, "case.peek", new Save(Case, "one"), key);
        await world.QueryAsync<string>("""UPDATE portaqor.request_key SET result = '{"text":"Invented Person","run":1}' RETURNING state""");

        var again = await world.RunAsync(Ada, "case.peek", new Save(Case, "one"), key);
        Assert.Equal(("200 already_done", 1), (again.Outcome, _cases.Runs));
        Assert.DoesNotContain("Invented", again.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_field_that_a_handler_refuses_reaches_the_page()
    {
        await using var world = await StartAsync();
        _cases.Work = (_, _, _) => throw PortaqorException.InvalidFields(new Dictionary<string, string[]> { ["from"] = ["Choose a date."], ["to"] = ["Too late.", "Not a workday."] });

        var answer = await world.RunAsync(Ada, "case.save", new Save(Case, "one"), NewKey());

        Assert.Equal("400 invalid", answer.Outcome);
        Assert.Equal("""{"from":["Choose a date."],"to":["Too late.","Not a workday."]}""", answer.Json.GetProperty("errors").GetRawText());
    }

    [Theory]
    [InlineData(FailureDisclosure.CodeOnly)]
    [InlineData(FailureDisclosure.ReasonOnly)]
    public async Task A_call_can_limit_disclosure_of_handler_failures(FailureDisclosure policy)
    {
        await using var world = await PageWorld.StartAsync(postgres, p => p.Operation<Save, None>("private").WithoutRecord("test")
            .Allow(Rule.SignedIn()).FailureDisclosure(policy).Handle((_, input, _) => throw input.Text switch
            {
                "invalid" => PortaqorException.InvalidField("name", "private text"),
                _ => new PortaqorException(ErrorCode.Conflict, "private text") { Reason = "closed", Details = new { Secret = "private text" } },
            }));
        foreach (var kind in new[] { "invalid", "conflict" })
        {
            var answer = await world.RunAsync(Ada, "private", new Save(Case, kind), NewKey());
            Assert.Equal(kind, answer.Code);
            Assert.Equal(kind == "conflict" && policy == FailureDisclosure.ReasonOnly, answer.Json.TryGetProperty("reason", out _));
            Assert.DoesNotContain("private text", answer.Text, StringComparison.Ordinal);
            Assert.False(answer.Json.TryGetProperty("errors", out _));
        }
    }

    [Fact]
    public async Task The_reason_and_details_of_a_handler_reach_the_page_beside_the_code()
    {
        await using var world = await StartAsync();
        _cases.Work = (_, input, _) => throw new PortaqorException(ErrorCode.Conflict, "server42 said no")
        {
            Reason = "lines_closed",
            Details = new { LineIds = new[] { 1, 2 }, Text = new string('x', input.Text == "large" ? 5000 : 1) },
        };

        var answer = await world.RunAsync(Ada, "case.save", new Save(Case, "one"), NewKey());

        Assert.Equal(("409 conflict", "lines_closed"), (answer.Outcome, answer.Json.GetProperty("reason").GetString()));
        Assert.Equal("""{"lineIds":[1,2],"text":"x"}""", answer.Json.GetProperty("details").GetRawText());
        Assert.DoesNotContain("server42", answer.Text, StringComparison.Ordinal);

        var large = await world.RunAsync(Ada, "case.save", new Save(Case, "large"), NewKey());
        Assert.Equal("lines_closed", large.Json.GetProperty("reason").GetString());
        Assert.True(large.Json.GetProperty("detailsOmitted").GetBoolean());
        Assert.False(large.Json.TryGetProperty("details", out _));
    }

    [Theory]
    [InlineData(ErrorCode.Failed, "500 failed")]
    [InlineData(ErrorCode.Unavailable, "503 unavailable")]
    public async Task A_server_failure_keeps_the_handlers_data_out_of_problem_details(ErrorCode code, string outcome)
    {
        await using var world = await StartAsync();
        _cases.Work = (_, _, _) => throw new PortaqorException(code, "server42")
        {
            Reason = "internal",
            Details = new { Host = "server42" },
        };

        var answer = await world.RunAsync(Ada, "case.save", new Save(Case, "one"), NewKey());

        Assert.Equal(outcome, answer.Outcome);
        Assert.DoesNotContain("internal", answer.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("server42", answer.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_result_over_64_KB_is_not_repeated()
    {
        await using var world = await StartAsync();
        foreach (var (length, repeated) in new[] { (65_536, "200"), (65_537, "200 already_done") })
        {
            _cases.Work = (_, _, _) => Task.FromResult(new string('x', length - """{"text":"","run":1}""".Length));
            var key = NewKey();
            var first = await world.RunAsync(Ada, "case.save", new Save(Case, "one"), key);
            var second = await world.RunAsync(Ada, "case.save", new Save(Case, "one"), key);

            Assert.Equal((length, repeated), (first.Content.Length, second.Outcome));
            if (repeated == "200") Assert.Equal(first.Json.GetProperty("text").GetString(), second.Json.GetProperty("text").GetString());
        }

        Assert.Equal(2, _cases.Runs);
    }

    [Fact]
    public async Task A_failure_frees_the_key_only_when_nothing_can_have_happened()
    {
        await using var world = await StartAsync();
        (string Name, Exception Error, string Outcome)[] failures =
        [
            ("mistake", new InvalidOperationException("MARKED-TEXT"), "500 failed"),
            ("denied", new PortaqorException(ErrorCode.Denied, "MARKED-TEXT"), "403 denied"),
            ("conflict", new PortaqorException(ErrorCode.Conflict, "MARKED-TEXT"), "409 conflict"),
            ("field", PortaqorException.InvalidField("text", "Too short."), "400 invalid"),
            ("away", new PortaqorException(ErrorCode.Unavailable, "MARKED-TEXT"), "503 unavailable"),
            ("cancelled by itself", new OperationCanceledException("MARKED-TEXT"), "500 failed"),
        ];
        foreach (var doesWrite in new[] { false, true })
        {
            _cases.DoesWrite = doesWrite;
            foreach (var (name, error, outcome) in failures)
            {
                var key = NewKey();
                _cases.Work = (_, _, _) => throw error;
                var failed = await world.RunAsync(Ada, "case.save", new Save(Case, name), key);
                _cases.Work = (_, input, _) => Task.FromResult(input.Text);
                var again = await world.RunAsync(Ada, "case.save", new Save(Case, name), key);

                Assert.True((outcome, doesWrite ? "409 outcome_unknown" : "200") == (failed.Outcome, again.Outcome), $"{name}, {doesWrite}: {failed.Outcome}, {again.Outcome}");
                Assert.DoesNotContain("MARKED-TEXT", failed.Text, StringComparison.Ordinal);
                // The page repeats a call only when it is told when, and it must not do that after a change.
                Assert.Equal(name == "away" && !doesWrite, failed.RetryAfter is not null);
                Assert.Contains(world.Journal.Calls, call => call.Call.Reference == failed.Reference && call.Status == failed.Status && call.Code == failed.Code && call.Error == error);
            }
        }

        // Nothing of the failed calls is stored, and each change that nobody can take back is in the audit.
        Assert.Equal(failures.Length, await EffectsAsync(world));
        Assert.Equal(failures.Length, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE outcome = 'failed'"));
        Assert.Equal(failures.Length, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE outcome = 'succeeded'"));
    }

    [Fact]
    public async Task After_the_time_limit_the_answer_does_not_wait_for_the_handler()
    {
        await using var world = await StartAsync();
        Task? forgotten = null;
        _cases.Work = async (context, _, _) =>
        {
            // Ignores the signal to stop, and writes long after its time.
            forgotten = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(4), CancellationToken.None);
                await context.Call.SaveAsync("effect", work => work.Add(WorkPhase.Write, "INSERT INTO public.effect VALUES ('late')", []), CancellationToken.None);
            }, CancellationToken.None);
            await forgotten;
            return "late";
        };
        _cases.Ask = async (_, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None);
            return "late";
        };
        var key = NewKey();
        var started = DateTime.UtcNow;
        var saving = world.RunAsync(Ada, "case.quick", new Save(Case, "one"), key);
        var asking = world.RunAsync(Ada, "ask", new Question("x"));
        var (saved, asked) = (await saving, await asking);

        Assert.InRange((DateTime.UtcNow - started).TotalSeconds, 2.5, 3.9);
        Assert.Equal(("409 outcome_unknown", "503 unavailable"), (saved.Outcome, asked.Outcome));
        Assert.True(asked.RetryAfter > 0);
        Assert.Null(saved.RetryAfter);
        Assert.Equal("409 outcome_unknown", (await world.RunAsync(Ada, "case.quick", new Save(Case, "one"), key)).Outcome);
        // The context of the forgotten handler is closed.
        await Assert.ThrowsAsync<InvalidOperationException>(() => forgotten!);
        Assert.Equal(0, await EffectsAsync(world));

        // Without a write before its end nobody knows either what a forgotten handler does. One that has ended has changed nothing.
        _cases.DoesWrite = false;
        var (forgottenKey, endedKey) = (NewKey(), NewKey());
        _cases.Work = async (_, _, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), _cases.Runs % 2 == 0 ? CancellationToken.None : cancellationToken);
            return "late";
        };
        var evenFirst = _cases.Runs % 2 != 0;
        foreach (var quickKey in evenFirst ? new[] { forgottenKey, endedKey } : [endedKey, forgottenKey])
            Assert.Equal("409 outcome_unknown", (await world.RunAsync(Ada, "case.quick", new Save(Case, "two"), quickKey)).Outcome);
        _cases.Work = static (_, input, _) => Task.FromResult(input.Text);
        Assert.Equal("409 outcome_unknown", (await world.RunAsync(Ada, "case.quick", new Save(Case, "two"), forgottenKey)).Outcome);
        Assert.Equal("200", (await world.RunAsync(Ada, "case.quick", new Save(Case, "two"), endedKey)).Outcome);

        // A handler that ends when it is told to costs no more time than its limit.
        _cases.Ask = async (_, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return "late";
        };
        started = DateTime.UtcNow;
        Assert.Equal("503 unavailable", (await world.RunAsync(Ada, "ask", new Question("x"))).Outcome);
        Assert.InRange((DateTime.UtcNow - started).TotalSeconds, 0.9, 2);
    }

    [Fact]
    public async Task Input_is_refused_by_field_before_anybody_asks_dataverse()
    {
        await using var world = await StartAsync();
        foreach (var (json, field) in new[]
        {
            ("""{"id":"0a000000-0000-4000-8000-000000000001"}""", "text"),
            ("""{"text":"x"}""", "id"),
            ("""{"id":7,"text":"x"}""", "id"),
            ("""{"id":"{0a000000-0000-4000-8000-000000000001}","text":"x"}""", "id"),
            ("""{"id":"00000000-0000-0000-0000-000000000000","text":"x"}""", "id"),
            ("""{"id":"0a000000-0000-4000-8000-000000000001","text":"x","other":1}""", "other"),
            ("""{"id":"0a000000-0000-4000-8000-000000000001","text":"x","te\u0078t":"y"}""", "text"),
            ("""{"id":"0a000000-0000-4000-8000-000000000001","Text":"x"}""", "Text"),
            ($$"""{"id":"0a000000-0000-4000-8000-000000000001","text":"{{new string('x', 101)}}"}""", "text"),
            ("""{"id":"0a000000-0000-4000-8000-000000000001","text":"a\u0000b"}""", "$"),
            ("null", "$"),
            ("", "$"),
            ("[]", "$"),
            ("""{"id":"0a000000-0000-4000-8000-000000000001","text":"x"} x""", "$"),
        })
        {
            var refused = await world.RunAsync(Ada, "case.save", json);
            Assert.True(refused.Outcome == "400 invalid", $"{json}: {refused.Outcome}");
            Assert.True(refused.Json.GetProperty("errors").TryGetProperty(field, out _), $"{json}: {refused.Text}");
            Assert.DoesNotContain("System.", refused.Text, StringComparison.Ordinal);
        }

        Assert.Equal((0, 0), (world.Access.Questions, _cases.Runs));
    }

    [Fact]
    public async Task A_file_is_part_of_the_content()
    {
        await using var world = await StartAsync();
        var key = NewKey();
        var hello = Encoding.UTF8.GetBytes("hello");
        Assert.Equal("200", (await world.RunAsync(Ada, "upload", new Question("x"), key, file: ("a.txt", hello))).Outcome);
        // The browser writes another border every time.
        Assert.Equal("200", (await world.RunAsync(Ada, "upload", new Question("x"), key, file: ("a.txt", hello))).Outcome);
        // A streamed operation keeps the hash of the bytes. A new name alone cannot start a second upload.
        Assert.Equal("200", (await world.RunAsync(Ada, "upload", new Question("x"), key, file: ("renamed.txt", hello))).Outcome);
        Assert.Equal("422 key_reused", (await world.RunAsync(Ada, "upload", new Question("x"), key, file: ("a.txt", Encoding.UTF8.GetBytes("hellO")))).Outcome);
        Assert.Equal("422 key_reused", (await world.RunAsync(Ada, "upload", new Question("y"), key, file: ("a.txt", hello))).Outcome);
        Assert.Equal(["hello"], _cases.Received);

        // Without permission nobody looks at the file.
        world.Access.Refused[Ben] = true;
        Assert.Equal("403 denied", (await world.RunAsync(Ben, "upload", new Question("x"), file: ("a.exe", hello))).Outcome);

        const string Json = """{"text":"x"}""";
        const string Input = $"--b\r\nContent-Disposition: form-data; name=\"input\"\r\nContent-Type: application/json\r\n\r\n{Json}\r\n";
        const string File = "--b\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\n\r\nhello\r\n";
        const string End = "--b--\r\n";
        foreach (var (name, body, outcome) in new[]
        {
            ("well formed", $"{Input}{File}{End}", "200"),
            ("swapped", $"{File}{Input}{End}", "400 invalid"),
            ("no input", $"{File}{End}", "400 invalid"),
            ("no file", $"{Input}{End}", "400 invalid"),
            ("input twice", $"{Input}{Input}{File}{End}", "400 invalid"),
            ("two files", $"{Input}{File}{File}{End}", "400 invalid"),
            ("something behind the file", $"{Input}{File}{Input}{End}", "400 invalid"),
            ("no end", $"{Input}{File}", "400 invalid"),
            ("nothing", "", "400 invalid"),
            ("other name", $"{Input}{File.Replace("\"file\"", "\"File\"", StringComparison.Ordinal)}{End}", "400 invalid"),
            ("file without a name", $"{Input}{File.Replace("; filename=\"a.txt\"", "", StringComparison.Ordinal)}{End}", "400 invalid"),
            ("transfer encoding", $"{Input}{File.Replace("\r\n\r\nhello", "\r\nContent-Transfer-Encoding: base64\r\n\r\nhello", StringComparison.Ordinal)}{End}", "400 invalid"),
            ("input is a text field", $"{Input.Replace("Content-Type: application/json\r\n", "", StringComparison.Ordinal)}{File}{End}", "415 wrong_type"),
            ("too many headers", $"{Input}{File.Replace("\r\n\r\nhello", string.Concat(Enumerable.Range(0, 20).Select(i => $"\r\nX-{i}: 1")) + "\r\n\r\nhello", StringComparison.Ordinal)}{End}", "400 invalid"),
            ("long header", $"{Input}{File.Replace("\r\n\r\nhello", $"\r\nX-Long: {new string('a', 9000)}\r\n\r\nhello", StringComparison.Ordinal)}{End}", "400 invalid"),
        })
        {
            var answer = await world.RunAsync(Guid.NewGuid(), "upload", body, change: request =>
            {
                request.Content!.Headers.Remove("Content-Type");
                request.Content.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=b");
            });
            Assert.True(answer.Outcome == outcome, $"{name}: {answer.Outcome}");
        }

        // Too long borders, and a body that is no multipart although a file is expected.
        Assert.Equal("415 wrong_type", (await world.RunAsync(Ada, "upload", "", change: request =>
        {
            request.Content!.Headers.Remove("Content-Type");
            request.Content.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={new string('b', 71)}");
        })).Outcome);
        Assert.Equal("400 invalid", (await world.RunAsync(Ada, "upload", new Question("x"))).Outcome);
        Assert.Equal("413 too_large", (await world.RunAsync(Ada, "upload", new Question("x"), file: ("a.txt", Encoding.UTF8.GetBytes(new string('a', (1024 * 1024) + 1))))).Outcome);
    }

    [Fact]
    public async Task A_returned_file_is_always_a_download()
    {
        await using var world = await StartAsync();

        var plain = await world.RunAsync(Ada, "download", new Question("report.html"));
        var strange = await world.RunAsync(Ada, "download", new Question("Rechnung \"5\";\r\nX-Evil: 1 – ü.pdf"));

        Assert.Equal("<script>alert(1)</script>", plain.Text);
        Assert.Equal(("text/html", "attachment", "report.html"), (plain.ContentHeaders.ContentType!.ToString(), plain.ContentHeaders.ContentDisposition!.DispositionType, plain.ContentHeaders.ContentDisposition.FileNameStar));
        Assert.Equal(25, plain.ContentHeaders.ContentLength);
        Assert.Equal("no-store", plain.Headers.CacheControl!.ToString());
        Assert.False(strange.Headers.Contains("X-Evil") || strange.ContentHeaders.Contains("X-Evil"));
        Assert.EndsWith("ü.pdf", strange.ContentHeaders.ContentDisposition!.FileNameStar, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_required_audit_comes_before_the_work()
    {
        await using var world = await StartAsync();
        var seen = "";
        _cases.Work = async (_, input, _) =>
        {
            seen = await world.QueryAsync<string>("SELECT coalesce(string_agg(operation || ' ' || coalesce(outcome, 'open'), ','), 'none') FROM portaqor.audit_entry");
            return input.Text;
        };
        var key = NewKey();
        await world.RunAsync(Ada, "case.audited", new Save(Case, "one"), key);
        Assert.Equal("operation case.audited open", seen);
        await world.RunAsync(Ada, "case.audited", new Save(Case, "one"), key);
        await world.RunAsync(Ada, "ask.audited", new Question("x"));
        _cases.Ask = (_, _) => throw new InvalidOperationException();
        await world.RunAsync(Ada, "ask.audited", new Question("x"));

        Assert.Equal(
            "operation ask.audited failed,operation ask.audited succeeded,operation case.audited succeeded",
            await world.QueryAsync<string>("SELECT string_agg(operation || ' ' || outcome, ',' ORDER BY operation, outcome) FROM portaqor.audit_entry"));
    }

    [Fact]
    public async Task Without_postgresql_only_questions_are_answered()
    {
        var database = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres)) { Timeout = 2 };
        await using var cut = new CutConnection(database.Port);
        database.Port = cut.Port;
        await using var world = await StartAsync(database: database.ConnectionString);
        cut.IsDown = true;

        for (var i = 0; i < 3; i++) Assert.Equal("200", (await world.RunAsync(Ada, "ask", new Question("x"))).Outcome);
        var runs = _cases.Runs;
        foreach (var operation in new[] { "case.save", "case.audited" })
        {
            var refused = await world.RunAsync(Ada, operation, new Save(Case, "one"));
            Assert.Equal("503 unavailable", refused.Outcome);
            Assert.True(refused.RetryAfter > 0);
        }

        Assert.Equal("503 unavailable", (await world.RunAsync(Ada, "ask.audited", new Question("x"))).Outcome);
        Assert.Equal((runs, 0), (_cases.Runs, _cases.Writes));

        cut.IsDown = false;
        await Eventually.TrueAsync(async () => (await world.RunAsync(Ada, "case.save", new Save(Case, "one"))).Status == 200, TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task With_cut_connections_to_postgresql_the_work_is_done_once()
    {
        var database = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres)) { Timeout = 5 };
        await using var cut = new CutConnection(database.Port);
        database.Port = cut.Port;
        await using var world = await StartAsync(instances: 2, database: database.ConnectionString);
        var random = new Random(11);
        var calls = 0;
        Action[] cuts = [() => cut.CutAnswers(1), () => cut.CutRequests(1), () => cut.DropClients(1), () => cut.CutAnswers(2), () => { }];
        foreach (var atCommit in new[] { false, true })
        {
            foreach (var damage in cuts)
            {
                for (var i = 0; i < 3; i++)
                {
                    // Before the claim of the key, or after the handler and before its commit.
                    if (atCommit) _cases.Work = (_, input, _) =>
                    {
                        damage();
                        return Task.FromResult(input.Text);
                    };
                    else
                    {
                        _cases.Work = (_, input, _) => Task.FromResult(input.Text);
                        damage();
                    }

                    var key = NewKey();
                    var input = new Save(Case, $"call {calls++}");
                    var outcomes = new List<string>();
                    for (var attempt = 0; attempt < 20; attempt++)
                    {
                        // The page repeats what it may repeat, on any instance.
                        var answer = await world.RunAsync(Ada, "case.save", input, key, on: random.Next(2) == 0 ? world.First : world.Second);
                        outcomes.Add(answer.Outcome);
                        if (answer.Status == 200) break;
                        Assert.Contains(answer.Outcome, (string[])["503 unavailable", "409 in_progress"]);
                        await Task.Delay(100, Token);
                    }

                    cut.CutAnswers(0);
                    cut.CutRequests(0);
                    cut.DropClients(0);
                    Assert.True(outcomes[^1] == "200", string.Join(", ", outcomes));
                    Assert.Equal(1L, await world.QueryAsync<long>($"SELECT count(*) FROM public.effect WHERE text = 'call {calls - 1}'"));
                }
            }
        }

        Assert.Equal((calls, calls), (_cases.Writes, _cases.Runs));
        Assert.Equal(calls, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE outcome = 'succeeded'"));
    }

    [Theory]
    [InlineData(true, "200")]
    [InlineData(false, "409 in_progress")]
    public async Task A_claim_that_nobody_confirmed_does_not_block_the_repeated_call(bool isBackInTime, string repeated)
    {
        var database = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres));
        var direct = database.ConnectionString;
        await using var cut = new CutConnection(database.Port);
        database.Port = cut.Port;
        // Only the request keys use the connection that is cut. Everything else in the product would take the faults away from them.
        using var ofKeys = new KeyDatabase(database.ConnectionString);
        await using var world = await PageWorld.StartAsync(postgres, _cases.Register, database: direct, services: services =>
            services.AddSingleton<IRequestKeys>(provider => new RequestKeys(
                ofKeys, new WorkUnits(ofKeys, provider.GetRequiredService<IChangeSignal>(), NullLogger<UnitOfWork>.Instance), NullLogger<RequestKeys>.Instance)));
        world.Access.Rows[Case] = "v1";
        await Cases.CreateTableAsync(world);
        Assert.Equal("200", (await world.RunAsync(Ada, "case.save", new Save(Case, "opens the connection"))).Outcome);

        // The claim is stored, but its answer is lost, and nobody can be asked three times. Then PostgreSQL is back, or not yet.
        var key = NewKey();
        ofKeys.Plan(true, false, false, false, isBackInTime);
        cut.CutAnswers(1);
        var first = await world.RunAsync(Ada, "case.save", new Save(Case, "one"), key);

        Assert.Equal(("503 unavailable", 1), (first.Outcome, _cases.Runs));
        Assert.NotNull(first.RetryAfter);
        Assert.Equal(isBackInTime ? 1L : 2L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.request_key"));
        Assert.Equal(repeated, (await world.RunAsync(Ada, "case.save", new Save(Case, "one"), key)).Outcome);
    }

    [Fact]
    public async Task A_call_that_has_lost_its_key_stores_nothing()
    {
        await using var world = await StartAsync();
        foreach (var loss in new[] { "UPDATE portaqor.request_key SET owner = gen_random_uuid() RETURNING owner", "DELETE FROM portaqor.request_key RETURNING owner" })
        {
            _cases.Work = async (_, input, _) =>
            {
                await world.QueryAsync<Guid>(loss);
                return input.Text;
            };
            Assert.Equal("409 outcome_unknown", (await world.RunAsync(Ada, "case.save", new Save(Case, "one"))).Outcome);
        }

        Assert.Equal(0, await EffectsAsync(world));
        // The writes to Dataverse stay, and the audit says that these calls failed.
        Assert.Equal(2L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE outcome = 'failed'"));
    }

    [Fact]
    public async Task A_key_whose_server_is_gone_becomes_unknown_and_never_runs_again()
    {
        await using var world = await StartAsync(instances: 2);
        var never = new TaskCompletionSource<string>();
        _cases.Work = (_, _, _) => never.Task;
        var key = NewKey();
        var first = world.RunAsync(Ada, "case.save", new Save(Case, "one"), key);
        await Eventually.TrueAsync(() => _cases.Runs == 1);
        Assert.Equal("409 in_progress", (await world.RunAsync(Ada, "case.save", new Save(Case, "one"), key, on: world.Second)).Outcome);
        // The time limit of 30 seconds and 15 more.
        var deadline = await world.QueryAsync<double>("SELECT extract(epoch FROM deadline_at - created_at)::float8 FROM portaqor.request_key");
        Assert.Equal(45, deadline, 1.0);

        // As if that time had passed without the server.
        await world.QueryAsync<Guid>("UPDATE portaqor.request_key SET deadline_at = now() - interval '1 second' RETURNING owner");
        var late = await world.RunAsync(Ada, "case.save", new Save(Case, "one"), key, on: world.Second);
        Assert.Equal("409 outcome_unknown", late.Outcome);
        Assert.Equal(1, _cases.Runs);
        never.SetResult("one");
        await first;
    }

    [Fact]
    public async Task Details_of_the_input_are_logged_only_for_the_contact_and_the_fields_that_were_chosen()
    {
        await using var world = await StartAsync();
        world.Switches.Detailed = Ada;

        await world.RunAsync(Ada, "case.save", new Save(Case, "private words of Ada"));
        await world.RunAsync(Ben, "case.save", new Save(Case, "private words of Ben"));

        var line = Assert.Single(world.First.Logs.Entries, entry => entry.Contains("Input of operation case.save", StringComparison.Ordinal));
        Assert.Contains($"\"id\":\"{Case}\"", line, StringComparison.Ordinal);
        Assert.Contains($"contact:{Ada:D}", line, StringComparison.Ordinal);
        Assert.DoesNotContain("private words", world.Logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Before_the_environment_is_checked_calls_are_told_to_come_back()
    {
        await using var world = await StartAsync();
        var state = world.First.Services.GetRequiredService<Hosting.StartupState>();
        var sites = world.First.Services.GetRequiredService<Configuration.SiteRegistry>();
        state.Complete(sites.Environments);

        var answer = await world.RunAsync(Ada, "ask", new Question("x"));

        Assert.Equal("503 unavailable", answer.Outcome);
        Assert.Equal("5", answer.RetryAfter?.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(0, world.Access.Questions);
    }
}
