using Npgsql;
using Portaqor.IntegrationTests.Files;
using Portaqor.Pipeline;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Vestige;

namespace Portaqor.IntegrationTests.Vestige;

public sealed class AuditTrailTests(PostgresFixture postgres) : IAsyncLifetime
{
    // The columns and conditions of the staff page's audit list that decide what staff see.
    private const string ForStaff = """
        SELECT originator_kind, contact_id, originator_name, operation, record_table, record_id, rule, roles, reference, job_id, outcome,
               outcome IS NULL AND due_at < now() AS unknown, detail::text
          FROM portaqor.audit_entry WHERE id = $1
        """;

    private readonly AuditTrail _audit = new(new TestRedactor());
    private TestDatabase _database = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await TestDatabase.CreateAsync(postgres);

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task An_intention_gets_its_outcome_once()
    {
        var entry = Entry() with { Due = TimeSpan.FromSeconds(45) };
        await StoreAsync(work => _audit.AddIntention(work, entry));

        var open = await ReadAsync(entry.Id);
        Assert.Equal(
            ("contact", entry.ContactId, "operation case.update", new RowReference("smp_case", entry.Record!.Value.Id), "Baseline", "Reader,Approver", "REF0-0001"),
            (open.Kind, open.Contact, open.Work, open.Record, open.Rule, string.Join(',', open.Roles), open.Reference));
        Assert.Null(open.Outcome);
        Assert.False(open.IsUnknown);
        Assert.Equal(45, await _database.ScalarAsync<double>("SELECT extract(epoch FROM due_at - intended_at)::float8 FROM portaqor.audit_entry"), 1.0);

        await StoreAsync(work => _audit.AddOutcome(work, entry.Id, AuditOutcome.Succeeded, []));
        await StoreAsync(work => _audit.AddOutcome(work, entry.Id, AuditOutcome.Failed, ["late"]));

        var done = await ReadAsync(entry.Id);
        Assert.Equal((AuditOutcome.Succeeded, null), (done.Outcome, done.Detail));
    }

    [Fact]
    public async Task An_outcome_after_erasure_cannot_restore_the_contacts_notes()
    {
        var entry = Entry();
        await StoreAsync(work => _audit.AddIntention(work, entry));
        await _database.ExecuteAsync("UPDATE portaqor.audit_entry SET erased_at = now(), contact_id = NULL, record_id = NULL, detail = NULL");

        await StoreAsync(work => _audit.AddOutcome(work, entry.Id, AuditOutcome.Succeeded, ["personal note"]));

        Assert.Equal(AuditOutcome.Succeeded, await _database.ScalarAsync<string>("SELECT outcome FROM portaqor.audit_entry"));
        Assert.Null(await _database.ScalarAsync<string>("SELECT detail::text FROM portaqor.audit_entry"));
    }

    [Fact]
    public async Task An_intention_without_outcome_is_unknown_after_its_time()
    {
        var entry = Entry() with { Due = TimeSpan.FromSeconds(-1) };
        await StoreAsync(work => _audit.AddIntention(work, entry));

        Assert.True((await ReadAsync(entry.Id)).IsUnknown);
    }

    [Fact]
    public async Task Only_the_call_that_owns_the_key_leaves_an_intention()
    {
        var key = new RequestKey(new byte[32], new byte[32], Guid.CreateVersion7(), new byte[32]);
        await _database.ExecuteAsync(
            """
            INSERT INTO portaqor.request_key (key_hash, environment, site, operation, content_hash, owner, reference, deadline_at)
            VALUES ($1, 'main', 'customers', 'case.update', $2, $3, 'REF0-0001', now() + interval '1 minute')
            """,
            key.Hash, key.Content, key.Owner);
        var (mine, repeated) = (Entry(), Entry());

        // The claim is sent again after a lost answer.
        for (var i = 0; i < 2; i++) await StoreAsync(work => _audit.AddIntention(work, mine, key));
        await StoreAsync(work => _audit.AddIntention(work, repeated, key with { Owner = Guid.CreateVersion7() }));

        Assert.Equal(mine.Id, await _database.ScalarAsync<Guid>("SELECT id FROM portaqor.audit_entry"));
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Nothing_is_stored_with_an_intention_that_cannot_be_stored()
    {
        await _database.ExecuteAsync("ALTER TABLE portaqor.audit_entry ADD CONSTRAINT broken CHECK (reference <> 'REF0-0001')");
        var work = _database.Units.Begin();
        work.Add(WorkPhase.Write, "INSERT INTO portaqor.refusal_count (hour, environment, site, reason, calls) VALUES (now(), 'main', 'customers', 'claim', 1)", []);
        _audit.AddIntention(work, Entry());

        await Assert.ThrowsAsync<PostgresException>(() => work.CommitAsync(Token));

        Assert.Equal(0, await _database.ScalarAsync<long>("SELECT count(*) FROM portaqor.refusal_count"));
    }

    [Fact]
    public async Task Notes_are_kept_after_redaction_and_nothing_else_is()
    {
        var entry = Entry() with { Roles = ["Reader hunter2"] };
        await StoreAsync(work => _audit.AddComplete(work, entry, AuditOutcome.Succeeded, ["password hunter2", "a\0b", "half \ud83d", "<b>\"quoted\"</b>"]));

        var stored = await ReadAsync(entry.Id);
        Assert.Equal((AuditOutcome.Succeeded, false, "Reader ***"), (stored.Outcome, stored.IsUnknown, Assert.Single(stored.Roles)));
        Assert.Equal(
            "password ***|a\uFFFDb|half \uFFFD|<b>\"quoted\"</b>",
            await _database.ScalarAsync<string>("SELECT string_agg(note, '|') FROM portaqor.audit_entry, jsonb_array_elements_text(detail->'notes') AS note"));
        // A new column needs a decision about personal data.
        Assert.Equal(
            "contact_id,detail,due_at,environment,erased_at,id,intended_at,is_start,job_id,operation,originator_kind,originator_name,outcome,outcome_at,record_id,record_table,reference,roles,rule,site",
            await _database.ScalarAsync<string>(
                "SELECT string_agg(column_name, ',' ORDER BY column_name COLLATE \"C\") FROM information_schema.columns WHERE table_schema = 'portaqor' AND table_name = 'audit_entry'"));
    }

    [Fact]
    public async Task An_action_of_staff_names_the_object_id_and_can_concern_no_site()
    {
        var staff = Guid.NewGuid().ToString("D");
        var entry = new AuditEntry
        {
            Id = Guid.CreateVersion7(), Environment = "main", Site = null, OriginatorKind = "staff", OriginatorName = staff, Work = "staff log.detail", Reference = "REF0-0002",
        };
        await StoreAsync(work => _audit.AddIntention(work, entry));
        await StoreAsync(work => _audit.AddOutcome(work, entry.Id, AuditOutcome.Denied, ["viewer"]));

        var stored = await ReadAsync(entry.Id);
        Assert.Equal(("staff", staff, null, null, AuditOutcome.Denied), (stored.Kind, stored.Name, stored.Contact, stored.Record, stored.Outcome));
        Assert.Equal("""{"notes": ["viewer"]}""", stored.Detail);
        Assert.Null(await _database.ScalarAsync<string>("SELECT site FROM portaqor.audit_entry"));
    }

    [Fact]
    public async Task A_complete_entry_is_stored_once()
    {
        var entry = Entry() with { JobId = Guid.CreateVersion7() };
        for (var i = 0; i < 2; i++) await StoreAsync(work => _audit.AddComplete(work, entry, AuditOutcome.Failed, []));

        Assert.Equal(1, await CountAsync());
        var stored = await ReadAsync(entry.Id);
        Assert.Equal((entry.JobId, AuditOutcome.Failed, false), (stored.Job, stored.Outcome, stored.IsUnknown));
    }

    private static AuditEntry Entry() => new()
    {
        Id = Guid.CreateVersion7(),
        Environment = "main",
        Site = "customers",
        OriginatorKind = "contact",
        ContactId = Guid.NewGuid(),
        Work = "operation case.update",
        Record = new RowReference("smp_case", Guid.NewGuid()),
        Rule = "Baseline",
        Roles = ["Reader", "Approver"],
        Reference = "REF0-0001",
    };

    private async Task StoreAsync(Action<UnitOfWork> add)
    {
        var work = _database.Units.Begin();
        add(work);
        await work.CommitAsync(Token);
    }

    private Task<long> CountAsync() => _database.ScalarAsync<long>("SELECT count(*) FROM portaqor.audit_entry");

    private async Task<Stored> ReadAsync(Guid id)
    {
        await using var command = _database.Source.CreateCommand(ForStaff);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        return new Stored(
            reader.GetString(0), Null<Guid?>(1), Null<string>(2), reader.GetString(3), Null<string>(4) is { } table ? new RowReference(table, reader.GetGuid(5)) : (RowReference?)null,
            Null<string>(6), Null<string[]>(7) ?? [], reader.GetString(8), Null<Guid?>(9), Null<string>(10), reader.GetBoolean(11), Null<string>(12));

        T? Null<T>(int column) => reader.IsDBNull(column) ? default : (T)reader.GetValue(column);
    }

    private sealed record Stored(
        string Kind, Guid? Contact, string? Name, string Work, RowReference? Record, string? Rule, string[] Roles, string Reference, Guid? Job, string? Outcome, bool IsUnknown,
        string? Detail);
}
