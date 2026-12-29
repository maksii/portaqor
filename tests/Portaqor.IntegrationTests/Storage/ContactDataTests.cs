using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;
using Portaqor.Vestige;

namespace Portaqor.IntegrationTests.Storage;

public sealed class ContactDataTests(PostgresFixture postgres)
{
    private readonly List<string> _lines = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Erasing_leaves_nothing_of_one_contact_in_one_environment_and_everything_of_the_others()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        var (anna, boris) = (Guid.NewGuid(), Guid.NewGuid());
        await SampleRows.InsertAsync(test, "main", anna, "marker-anna-main");
        await SampleRows.InsertAsync(test, "other", anna, "marker-anna-other");
        var borisJob = await SampleRows.InsertAsync(test, "main", boris, "marker-boris-main");
        await SampleRows.InsertAsync(test, "other", boris, "marker-boris-other");
        // An answer in the job of somebody else.
        await test.ExecuteAsync(
            "INSERT INTO portaqor.job_input (job_id, name, value, originator_kind, contact_id) VALUES ($1, 'approval', '\"marker-anna-main\"', 'contact', $2)", Uuid(borisJob), Uuid(anna));
        // Their job has created the contact.
        await test.ExecuteAsync("UPDATE portaqor.created_row SET job_id = $1 WHERE environment = 'main' AND row_table = 'contact' AND row_id = $2", Uuid(borisJob), Uuid(anna));
        var before = await CountAsync(test, "marker-boris", "marker-anna-other");
        Assert.True(await CountOfAsync(test, "main", anna, "marker-anna-main") > 20);
        var data = Create(test);

        var entry = Entry();
        await data.EraseAsync(entry, anna, _lines.Add, Token);

        Assert.Equal(0, await CountOfAsync(test, "main", anna, "marker-anna-main"));
        Assert.Equal(before, await CountAsync(test, "marker-boris", "marker-anna-other"));
        Assert.Equal(6L, await test.ScalarAsync("SELECT count(*) FROM portaqor.created_row"));
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.created_row WHERE environment = 'main' AND row_id = $1", Uuid(anna)));
        // What stays is that something happened.
        Assert.Equal(2L, await test.ScalarAsync("SELECT count(*) FROM portaqor.audit_entry WHERE erased_at IS NOT NULL AND contact_id IS NULL AND record_id IS NULL AND detail IS NULL"));
        Assert.Equal("erased {}", await test.ScalarAsync("SELECT originator_kind || ' ' || value FROM portaqor.job_input WHERE job_id = $1 AND name = 'approval'", Uuid(borisJob)));
        Assert.Equal(1L, await test.ScalarAsync("SELECT count(*) FROM portaqor.incoming_event WHERE contact_id IS NULL"));
        Assert.Equal(
            "staff command contact.erase succeeded", await test.ScalarAsync("SELECT concat_ws(' ', originator_kind, originator_name, operation, outcome) FROM portaqor.audit_entry WHERE id = $1", Uuid(entry.Id)));
    }

    /// <summary>One statement compared every event with every job of the contact and ran past its time, so the contact could not be erased.</summary>
    [Fact]
    public async Task A_contact_with_many_jobs_is_erased_while_the_event_log_is_busy()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        var contact = Guid.NewGuid();
        await test.ExecuteAsync(
            """
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, state, finished_at, reference, input)
            SELECT gen_random_uuid(), 'main', 'customers', 'export', 1, 'contact', $1, 'succeeded', now(), 'r', '{}' FROM generate_series(1, 20000)
            """, Uuid(contact));
        await test.ExecuteAsync(
            """
            INSERT INTO portaqor.event (environment, site, topic, kind, subject)
            SELECT 'main', 'customers', 'main/customers/job/' || id, 'job', id::text FROM (SELECT gen_random_uuid() AS id FROM generate_series(1, 200000)) other;
            INSERT INTO portaqor.event (environment, site, topic, kind, subject)
            SELECT 'main', 'customers', 'main/customers/job/' || id, 'job', id::text FROM portaqor.job;
            ANALYZE
            """);

        await Create(test).EraseAsync(Entry(), contact, _ => { }, Token);

        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.job"));
        Assert.Equal(200000L, await test.ScalarAsync("SELECT count(*) FROM portaqor.event"));
    }

    [Fact]
    public async Task Unfinished_jobs_are_cancelled_once_and_a_running_one_is_waited_for()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        var contact = Guid.NewGuid();
        await SampleRows.InsertAsync(test, "main", contact, "marker-x");
        await test.ExecuteAsync("UPDATE portaqor.job SET state = 'queued', finished_at = NULL");
        await test.ExecuteAsync("UPDATE portaqor.job SET state = 'running', worker_id = gen_random_uuid(), lease_until = now() + interval '1 hour' WHERE job_type = 'type' AND contact_id IS NOT NULL");
        var control = new JobControlOfTest();

        var erasing = Create(test, control).EraseAsync(Entry(), contact, line =>
        {
            lock (_lines) _lines.Add(line);
        }, Token);
        await Eventually.TrueAsync(async () => (long)(await test.ScalarAsync("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL"))! == 1);
        await Task.Delay(1500, Token);
        Assert.False(erasing.IsCompleted);
        Assert.Equal(4L, await test.ScalarAsync("SELECT count(*) FROM portaqor.job"));

        await test.ExecuteAsync("UPDATE portaqor.job SET state = 'cancelled', finished_at = now(), lease_until = NULL WHERE state = 'running'");
        await erasing;

        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.job"));
        Assert.Equal(4, control.Cancelled.Count);
        Assert.Equal(4, control.Cancelled.Distinct().Count());
        Assert.Contains("Waiting for jobs that still run.", _lines);
    }

    /// <summary>Both the work after the end and a job that can no longer be cancelled get time, so nobody asks them to stop.</summary>
    [Theory]
    [InlineData("cancel_closed_at = now()")]
    [InlineData("ends = gen_random_uuid()")]
    public async Task Work_that_must_not_stop_halfway_gets_time_and_is_erased_after_it(string change)
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        var contact = Guid.NewGuid();
        await SampleRows.InsertAsync(test, "main", contact, "marker-x");
        await test.ExecuteAsync("UPDATE portaqor.job SET state = 'queued', finished_at = NULL");
        await test.ExecuteAsync($"UPDATE portaqor.job SET {change} WHERE job_type = 'type' AND contact_id IS NOT NULL");
        var control = new JobControlOfTest();

        var erasing = Create(test, control).EraseAsync(Entry(), contact, _ => { }, Token);
        await Eventually.TrueAsync(async () => (long)(await test.ScalarAsync("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL"))! == 1);
        await Task.Delay(1500, Token);
        Assert.False(erasing.IsCompleted);
        Assert.Equal(3, control.Cancelled.Count);

        await test.ExecuteAsync("UPDATE portaqor.job SET state = 'succeeded', finished_at = now() WHERE finished_at IS NULL");
        await erasing;
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.job"));
        Assert.Equal(0, await CountOfAsync(test, "main", contact, "marker-x"));
    }

    [Fact]
    public async Task What_a_running_service_adds_meanwhile_is_erased_as_well()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        var contact = Guid.NewGuid();
        var control = new JobControlOfTest();
        var watch = Stopwatch.StartNew();
        var waited = TimeSpan.Zero;
        // Right before everything is erased, the contact starts a job.
        var audit = new AuditOfTest
        {
            Before = async () =>
            {
                waited = watch.Elapsed;
                await SampleRows.InsertAsync(test, "main", contact, "marker-late");
                await test.ExecuteAsync("UPDATE portaqor.job SET state = 'queued', finished_at = NULL");
            },
        };

        await Create(test, control, audit).EraseAsync(Entry(), contact, _ => { }, Token);

        // Instances store what they have logged once a second.
        Assert.True(waited > TimeSpan.FromSeconds(4), $"It waited only for {waited}.");
        Assert.Equal(4, control.Cancelled.Count);
        Assert.Equal(0, await CountOfAsync(test, "main", contact, "marker-late"));
    }

    [Fact]
    public async Task The_export_has_everything_and_only_of_this_contact()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        var (anna, boris) = (Guid.NewGuid(), Guid.NewGuid());
        await SampleRows.InsertAsync(test, "main", anna, "marker-\"anna\"-main");
        await SampleRows.InsertAsync(test, "other", anna, "marker-anna-other");
        await SampleRows.InsertAsync(test, "main", boris, "marker-boris-main");
        // A wait that ended without an answer has no data of anybody.
        await test.ExecuteAsync(
            "INSERT INTO portaqor.job_input (job_id, name, value, originator_kind, used_by) SELECT job_id, 'approval', 'null', 'deadline', 'approval#9' FROM portaqor.job_input");
        await using var output = new StringWriter();

        await Create(test).ExportAsync("main", anna, output, Token);

        using var export = JsonDocument.Parse(output.ToString());
        var counts = export.RootElement.EnumerateObject().ToDictionary(list => list.Name, list => list.Value.GetArrayLength());
        Assert.Equal(
            new Dictionary<string, int>
            {
                ["jobs"] = 4, ["jobSteps"] = 1, ["jobInputs"] = 1, ["jobTimeline"] = 1, ["createdRows"] = 2, ["requests"] = 1, ["events"] = 2, ["sharedState"] = 3, ["incomingEvents"] = 1,
                ["webhookDeliveries"] = 1, ["temporaryFiles"] = 1, ["audit"] = 2, ["requestProblems"] = 2, ["logEntries"] = 2, ["logSwitches"] = 1, ["presence"] = 1, ["presenceDetails"] = 1,
                ["notifications"] = 1, ["notificationReceipts"] = 1, ["exclusiveLocks"] = 1,
            },
            counts);
        Assert.DoesNotContain("boris", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("anna-other", output.ToString(), StringComparison.Ordinal);
        Assert.Equal("marker-\"anna\"-main", export.RootElement.GetProperty("jobs")[0].GetProperty("input").GetString());
    }

    [Theory]
    [InlineData("audience", "notice")]
    [InlineData("notice", "audience")]
    public async Task Audience_exports_hide_other_recipients_and_erasure_removes_the_address(string kind, string subject)
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        var (sender, recipient, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await test.ExecuteAsync("""
            INSERT INTO portaqor.event (environment, site, topic, kind, contact_id, subject, payload)
            VALUES ('main', 'site', 'main/site/scope/form/private-key/audience', $4, $1, $5,
                    jsonb_build_object('contacts', jsonb_build_array($2::uuid, $3::uuid), 'roles', jsonb_build_array('managers'), 'data', '{"note":"hello"}'::jsonb))
            """, Uuid(sender), Uuid(recipient), Uuid(other), new NpgsqlParameter<string> { TypedValue = kind }, new NpgsqlParameter<string> { TypedValue = subject });

        foreach (var contact in new[] { sender, recipient })
        {
            await using var output = new StringWriter();
            await Create(test).ExportAsync("main", contact, output, Token);
            using var export = JsonDocument.Parse(output.ToString());
            var item = Assert.Single(export.RootElement.GetProperty("events").EnumerateArray());
            Assert.Equal(kind, item.GetProperty("kind").GetString());
            if (contact == sender && kind == "audience")
                Assert.Equal("hello", item.GetProperty("payload").GetProperty("note").GetString());
            else
                Assert.Equal(JsonValueKind.Null, item.GetProperty("payload").ValueKind);
            if (contact != sender)
            {
                // A recipient may never have had permission to follow the scope.
                Assert.Equal(JsonValueKind.Null, item.GetProperty("topic").ValueKind);
                Assert.Equal(JsonValueKind.Null, item.GetProperty("subject").ValueKind);
            }
            Assert.DoesNotContain(other.ToString(), output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("managers", output.ToString(), StringComparison.Ordinal);
        }

        await Create(test).EraseAsync(Entry(), recipient, _ => { }, Token);
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.event"));
    }

    [Fact]
    public async Task Notification_exports_protect_the_audience_and_erasure_never_turns_a_private_message_into_a_broadcast()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        var (sender, recipient, other, lease) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await test.ExecuteAsync("""
            INSERT INTO portaqor.notification (id, environment, site, originator_kind, contact_id, message_type, scope, scope_key, roles, contacts, exclude_contact_id, payload)
            VALUES (gen_random_uuid(), 'main', 'site', 'contact', $1, 'pair', 'form', 'private-key', '{}', ARRAY[$2::uuid,$3::uuid], NULL, '{"note":"hello"}'),
                   (gen_random_uuid(), 'main', 'site', 'contact', $1, 'single', NULL, NULL, '{}', ARRAY[$2::uuid], NULL, '{}'),
                   (gen_random_uuid(), 'main', 'site', 'contact', $1, 'mixed', NULL, NULL, '{managers}', ARRAY[$2::uuid], NULL, '{}'),
                   (gen_random_uuid(), 'main', 'site', 'contact', $1, 'except', NULL, NULL, '{}', '{}', $2, '{}'),
                   (gen_random_uuid(), 'main', 'site', 'contact', $1, 'about', 'form', 'person-' || upper($2::uuid::text), '{}', '{}', NULL, '{}'),
                   (gen_random_uuid(), 'main', 'site', 'contact', $1, 'compact', 'form', 'owner_' || upper(replace($2::uuid::text, '-', '')), '{}', '{}', NULL, '{}'),
                   (gen_random_uuid(), 'main', 'site', 'contact', $1, 'all', NULL, NULL, '{}', '{}', NULL, '{}')
            """, Uuid(sender), Uuid(recipient), Uuid(other));
        await test.ExecuteAsync("""
            INSERT INTO portaqor.event (environment, site, topic, kind, contact_id, subject)
            SELECT environment, site, 'main/site/audience/form/' || scope_key, 'notice', contact_id, 'notice'
              FROM portaqor.notification WHERE message_type IN ('about', 'compact')
            """);
        await test.ExecuteAsync("""
            INSERT INTO portaqor.notification_receipt (notification_id, environment, site, contact_id, lease, lease_until, acknowledged_at)
            SELECT id, environment, site, $1::uuid, $3::uuid, now() + interval '30 seconds', NULL FROM portaqor.notification WHERE message_type = 'pair'
            UNION ALL
            SELECT id, environment, site, $1::uuid, NULL, NULL, now() FROM portaqor.notification WHERE message_type = 'all'
            UNION ALL
            SELECT id, environment, site, $2::uuid, NULL, NULL, now() FROM portaqor.notification WHERE message_type = 'pair'
            """, Uuid(recipient), Uuid(other), Uuid(lease));

        var data = Create(test);
        foreach (var contact in new[] { sender, recipient })
        {
            await using var output = new StringWriter();
            await data.ExportAsync("main", contact, output, Token);
            using var export = JsonDocument.Parse(output.ToString());
            var notifications = export.RootElement.GetProperty("notifications").EnumerateArray().ToArray();
            var receipts = export.RootElement.GetProperty("notificationReceipts").EnumerateArray().ToArray();
            Assert.DoesNotContain(other.ToString(), output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(lease.ToString(), output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("managers", output.ToString(), StringComparison.Ordinal);
            if (contact == sender)
            {
                var pair = Assert.Single(notifications, row => row.GetProperty("message_type").GetString() == "pair");
                Assert.Equal("private-key", pair.GetProperty("scope_key").GetString());
                Assert.Equal("hello", pair.GetProperty("payload").GetProperty("note").GetString());
                Assert.Empty(receipts);
            }
            else
            {
                Assert.Equal(6, notifications.Length);
                var hints = export.RootElement.GetProperty("events");
                Assert.Equal(2, hints.GetArrayLength());
                Assert.All(hints.EnumerateArray(), hint => Assert.Equal(JsonValueKind.Null, hint.GetProperty("topic").ValueKind));
                Assert.All(notifications, row =>
                {
                    foreach (var name in (string[])["message_type", "scope", "scope_key", "payload"])
                        Assert.Equal(JsonValueKind.Null, row.GetProperty(name).ValueKind);
                });
                Assert.Equal(2, receipts.Length);
                Assert.Single(receipts, row => row.GetProperty("acknowledged_at").ValueKind == JsonValueKind.String);
                Assert.Single(receipts, row => row.GetProperty("lease_until").ValueKind == JsonValueKind.String);
            }
        }

        await data.EraseAsync(Entry(), recipient, _ => { }, Token);

        Assert.Equal("all,mixed,pair", await test.ScalarAsync("SELECT string_agg(message_type, ',' ORDER BY message_type) FROM portaqor.notification"));
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.event"));
        Assert.Equal(true, await test.ScalarAsync("SELECT contacts = ARRAY[$1::uuid] FROM portaqor.notification WHERE message_type = 'pair'", Uuid(other)));
        Assert.Equal(true, await test.ScalarAsync("SELECT roles = '{managers}' AND contacts = '{}' FROM portaqor.notification WHERE message_type = 'mixed'"));
        Assert.Equal(1L, await test.ScalarAsync("SELECT count(*) FROM portaqor.notification_receipt"));
        Assert.Equal(other, await test.ScalarAsync("SELECT contact_id FROM portaqor.notification_receipt"));
    }

    [Fact]
    public async Task An_old_schema_is_not_touched()
    {
        using var test = new TestDatabase(await postgres.CreateDatabaseAsync());

        var exception = await Assert.ThrowsAsync<PortaqorException>(() => Create(test).EraseAsync(Entry(), Guid.NewGuid(), _ => { }, Token));

        Assert.Equal("The database has no schema for Portaqor. Run the command: upgrade", exception.Message);
    }

    private static NpgsqlParameter<Guid> Uuid(Guid value) => new() { TypedValue = value };

    private static AuditEntry Entry() => AuditEntry.ForCommand("main", null, "contact.erase");

    private static ContactData Create(TestDatabase test, IJobControl? jobs = null, IAuditTrail? audit = null) => new(
        test.Database,
        new WorkUnits(test.Database, new SilentSignal(), NullLogger<UnitOfWork>.Instance),
        jobs ?? new JobControlOfTest(),
        audit ?? new AuditOfTest(),
        [new Sweep(test)],
        Files.TestFiles.Model(new ServiceCollection().BuildServiceProvider(), register: null).Registrations,
        TimeProvider.System);

    /// <summary>Rows of one environment, or without one, that contain the ID or the marker anywhere.</summary>
    private static async Task<long> CountOfAsync(TestDatabase test, string environment, Guid contact, string marker)
    {
        var count = 0L;
        foreach (var (table, hasEnvironment) in await Schema.TablesAsync(test))
        {
            var ofContact = hasEnvironment ? $"environment = '{environment}' AND strpos(t::text, '{contact}') > 0" : "false";
            count += (long)(await test.ScalarAsync($"SELECT count(*) FROM portaqor.{table} t WHERE strpos(t::text, '{marker}') > 0 OR {ofContact}"))!;
        }

        return count;
    }

    private static async Task<Dictionary<string, long>> CountAsync(TestDatabase test, params string[] markers)
    {
        var counts = new Dictionary<string, long>();
        foreach (var (table, _) in await Schema.TablesAsync(test))
        {
            foreach (var marker in markers)
                counts[$"{table} {marker}"] = (long)(await test.ScalarAsync($"SELECT count(*) FROM portaqor.{table} t WHERE strpos(t::text, '{marker}') > 0"))!;
        }

        return counts;
    }

    /// <summary>Ends waiting jobs at once and leaves a running one alone, like the real one.</summary>
    private sealed class JobControlOfTest : IJobControl
    {
        public List<Guid> Cancelled { get; } = [];

        public void Cancel(UnitOfWork work, Guid jobId, string by, bool evenIfTooLate = false)
        {
            Assert.Equal("erase", by);
            Cancelled.Add(jobId);
            work.Add(WorkPhase.JobRow, "UPDATE portaqor.job SET state = 'cancelled', finished_at = now() WHERE id = $1 AND state = 'queued'", [Uuid(jobId)]);
        }

        public void Retry(UnitOfWork work, Guid jobId, string by) => throw new NotSupportedException();

        public void Release(UnitOfWork work, Guid jobId, string by) => throw new NotSupportedException();

        public Task<Guid> ResubmitAsync(UnitOfWork work, Guid jobId, long revision, string by, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task PrepareScheduleAsync(string schedule, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Guid RunSchedule(UnitOfWork work, string schedule, string? snapshot = null) => throw new NotSupportedException();
    }

    private sealed class AuditOfTest : IAuditTrail
    {
        /// <summary>Runs once, between the last question for jobs and the erasure.</summary>
        public Func<Task>? Before { get; set; }

        public void AddIntention(UnitOfWork work, AuditEntry entry, Pipeline.RequestKey? key = null) => throw new NotSupportedException();

        public void AddOutcome(UnitOfWork work, Guid id, string outcome, IReadOnlyList<string> notes) => throw new NotSupportedException();

        public void AddComplete(UnitOfWork work, AuditEntry entry, string outcome, IReadOnlyList<string> notes)
        {
            if (Before is { } before)
            {
                Before = null;
                Task.Run(before).Wait(Token);
            }

            work.Add(
                WorkPhase.Write,
                """
                INSERT INTO portaqor.audit_entry (id, environment, originator_kind, originator_name, operation, reference, due_at, outcome, outcome_at)
                VALUES ($1, $2, $3, $4, $5, $6, now(), $7, now()) ON CONFLICT DO NOTHING
                """,
                [Uuid(entry.Id), Text(entry.Environment), Text(entry.OriginatorKind), Text(entry.OriginatorName!), Text(entry.Work), Text(entry.Reference), Text(outcome)]);
        }

        private static NpgsqlParameter<string> Text(string value) => new() { TypedValue = value };
    }

    /// <summary>The sweep of the module Files, for files without content.</summary>
    private sealed class Sweep(TestDatabase test) : IRetentionTask
    {
        public string Name => "files";

        public int Lock => AdvisoryLocks.FileSweep;

        public TimeSpan Every => TimeSpan.FromSeconds(10);

        public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
        {
            await test.ExecuteAsync("DELETE FROM portaqor.temporary_file WHERE delete_after <= now()");
            return false;
        }
    }

    private sealed class SilentSignal : IChangeSignal
    {
        public void Ring(string hint) { }

        public IDisposable Subscribe(string prefix, Action<string> receive, Action? connected = null) => throw new NotSupportedException();
    }
}
