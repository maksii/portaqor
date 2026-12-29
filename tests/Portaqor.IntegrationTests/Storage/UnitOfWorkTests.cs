using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

public sealed class UnitOfWorkTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Insert = "INSERT INTO item (id, value) VALUES ($1, $2)";

    private readonly Signal _signal = new();
    private Database _database = null!;
    private WorkUnits _units = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var connection = await postgres.CreateDatabaseAsync("unit-of-work", async template =>
        {
            await Schema.MigrateAsync(template);
            await using var source = NpgsqlDataSource.Create(template);
            await using var add = source.CreateCommand("CREATE TABLE item (id int PRIMARY KEY, value text NOT NULL); CREATE SEQUENCE tries;");
            await add.ExecuteNonQueryAsync();
        });
        _database = new Database(connection);
        _units = new WorkUnits(_database, _signal, NullLogger<UnitOfWork>.Instance);
    }

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task Everything_is_stored_together_and_hints_follow()
    {
        var work = _units.Begin();
        var order = new List<string>();
        AddItem(work, 1);
        AddItem(work, 2);
        work.OnCommitted(() => order.Add($"action after {_signal.Hints.Count} hints"));
        work.OnCommitted(() => throw new InvalidOperationException("A failed action changes nothing."));
        work.Ring(Hints.Job);
        work.Ring(Hints.Job);
        work.Ring(Hints.Event);
        Assert.Empty(_signal.Hints);

        await work.CommitAsync(Token);

        Assert.Equal(2, await CountAsync());
        Assert.Equal(["action after 0 hints"], order);
        Assert.Equal([Hints.Event, Hints.Job], _signal.Hints.Order(StringComparer.Ordinal));
        Assert.Throws<InvalidOperationException>(() => AddItem(work, 3));
        await Assert.ThrowsAsync<InvalidOperationException>(() => work.CommitAsync(Token));
    }

    [Fact]
    public async Task A_failed_statement_stores_nothing_and_rings_nothing()
    {
        var work = _units.Begin();
        AddItem(work, 1);
        AddItem(work, 1);
        work.Ring(Hints.Job);
        work.OnCommitted(() => Assert.Fail("Nothing was committed."));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, (await Assert.ThrowsAsync<PostgresException>(() => work.CommitAsync(Token))).SqlState);

        Assert.Equal(0, await CountAsync());
        Assert.Empty(_signal.Hints);
    }

    [Fact]
    public async Task Statements_run_in_the_order_of_their_phases_and_see_the_ones_before()
    {
        var work = _units.Begin();
        var counts = new long[2];
        work.Add(WorkPhase.Write, "SELECT count(*) FROM item", [], async (reader, token) => counts[1] = await ReadAsync(reader, token));
        AddItem(work, 1, WorkPhase.RequestKey);
        // Neither a result that nobody reads nor a statement without one may move the others.
        work.Add(WorkPhase.Limit, "SELECT 7", []);
        work.Add(WorkPhase.JobRow, "SELECT count(*) FROM item", [], async (reader, token) => counts[0] = await ReadAsync(reader, token));

        await work.CommitAsync(Token);

        Assert.Equal([0, 1], counts);

        static async Task<long> ReadAsync(System.Data.Common.DbDataReader reader, CancellationToken token) => await reader.ReadAsync(token) ? reader.GetInt64(0) : -1;
    }

    [Theory]
    [InlineData(DatabaseErrors.LimitReached, ErrorCode.Limited)]
    [InlineData(DatabaseErrors.WrongState, ErrorCode.Conflict)]
    public async Task Own_errors_are_translated(string state, ErrorCode code)
    {
        var work = Failing(state);

        Assert.Equal(code, (await Assert.ThrowsAsync<PortaqorException>(() => work.CommitAsync(Token))).Code);
        Assert.Equal(0, await CountAsync());
    }

    [Fact]
    public async Task A_taken_key_has_its_own_exception() =>
        await Assert.ThrowsAsync<KeyTakenException>(() => Failing(DatabaseErrors.KeyTaken).CommitAsync(Token));

    [Fact]
    public async Task A_worker_that_lost_its_job_stores_nothing()
    {
        var lease = await CreateJobAsync();
        var mine = _units.Begin(lease);
        AddItem(mine, 1);
        await mine.CommitAsync(Token);

        foreach (var lost in new[] { lease with { Attempt = 2 }, lease with { InstanceId = Guid.CreateVersion7() }, lease with { JobId = Guid.CreateVersion7() } })
        {
            var late = _units.Begin(lost);
            AddItem(late, 2);
            await Assert.ThrowsAsync<JobLostException>(() => late.CommitAsync(Token));
        }

        await ExecuteAsync("UPDATE portaqor.job SET state = 'queued', worker_id = NULL, lease_until = NULL");
        var ended = _units.Begin(lease);
        AddItem(ended, 2);
        await Assert.ThrowsAsync<JobLostException>(() => ended.CommitAsync(Token));
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task A_deadlock_is_repeated_and_both_are_stored()
    {
        await ExecuteAsync("INSERT INTO item VALUES (1, 'a'), (2, 'b')");
        var (first, second) = (Update(1, 2), Update(2, 1));

        await Task.WhenAll(first.CommitAsync(Token), second.CommitAsync(Token));

        Assert.Equal(["xx", "xx"], await ValuesAsync());

        UnitOfWork Update(int one, int two)
        {
            var work = _units.Begin();
            work.Add(WorkPhase.Write, "UPDATE item SET value = CASE WHEN value LIKE 'x%' THEN value || 'x' ELSE 'x' END WHERE id = $1", [Int(one)]);
            work.Add(WorkPhase.Write, "SELECT pg_sleep(0.3)", []);
            work.Add(WorkPhase.Write, "UPDATE item SET value = CASE WHEN value LIKE 'x%' THEN value || 'x' ELSE 'x' END WHERE id = $1", [Int(two)]);
            return work;
        }
    }

    [Fact]
    public async Task A_conflict_that_stays_is_reported_as_unavailable()
    {
        var work = Failing(PostgresErrorCodes.SerializationFailure);
        work.Add(WorkPhase.JobRow, "SELECT nextval('tries')", []);

        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => work.CommitAsync(Token))).Code);

        // The first time and three repetitions.
        Assert.Equal(4L, await ScalarAsync("SELECT last_value FROM tries"));
    }

    [Fact]
    public async Task A_lost_answer_is_verified_and_the_work_is_not_repeated()
    {
        await using var proxy = await UseProxyAsync();
        var work = _units.Begin();
        work.Add(WorkPhase.Write, "SELECT nextval('tries')", []);
        AddItem(work, 1);
        work.Ring(Hints.Job);
        work.VerifyWith((connection, token) => ExistsAsync(connection, 1, token));
        proxy.CutAnswers(1);

        await work.CommitAsync(Token);

        Assert.Equal(1, await CountAsync());
        Assert.Equal(1L, await ScalarAsync("SELECT last_value FROM tries"));
        Assert.Equal([Hints.Job], _signal.Hints);
    }

    [Fact]
    public async Task A_first_question_that_came_too_early_is_asked_again_when_the_repetition_is_refused()
    {
        await using var proxy = await UseProxyAsync();
        var work = Guarded();
        var asked = 0;
        // The first answer is that of a server that is still busy with the commit.
        work.VerifyWith(async (connection, token) => Interlocked.Increment(ref asked) > 1 && await ExistsAsync(connection, 1, token));
        work.Ring(Hints.Job);
        proxy.CutAnswers(1);

        await work.CommitAsync(Token);

        Assert.Equal((2, 1L), (asked, await CountAsync()));
        Assert.Equal([Hints.Job], _signal.Hints);
    }

    [Fact]
    public async Task A_batch_that_still_runs_when_the_client_is_cut_off_counts()
    {
        await using var proxy = await UseProxyAsync();
        await ExecuteAsync("INSERT INTO item VALUES (7, 'lock')");
        var work = _units.Begin();
        // The repetition waits here for the first batch.
        work.Add(WorkPhase.JobRow, "SELECT 1 FROM item WHERE id = 7 FOR UPDATE", []);
        work.Add(WorkPhase.RequestKey, "SELECT portaqor.require(NOT EXISTS (SELECT 1 FROM item WHERE id = 1), 'PQ003')", []);
        AddItem(work, 1);
        work.Add(WorkPhase.Write, "SELECT pg_sleep(1)", []);
        work.VerifyWith((connection, token) => ExistsAsync(connection, 1, token));
        proxy.DropClients(1);

        await work.CommitAsync(Token);

        Assert.Equal(2, await CountAsync());
    }

    [Fact]
    public async Task A_refusal_after_a_lost_answer_is_reported_when_nothing_is_stored()
    {
        await using var proxy = await UseProxyAsync();
        await ExecuteAsync("INSERT INTO item VALUES (1, 'somebody else')");
        var work = Guarded();
        work.VerifyWith((_, _) => Task.FromResult(false));
        proxy.CutRequests(1);

        await Assert.ThrowsAsync<KeyTakenException>(() => work.CommitAsync(Token));
    }

    [Fact]
    public async Task Final_work_survives_an_outage_of_some_seconds()
    {
        await using var proxy = await UseProxyAsync();
        var (quick, final) = (_units.Begin(), _units.Begin());
        AddItem(quick, 1);
        AddItem(final, 2);
        // One of the two finds an open connection that breaks, and later ones are refused.
        final.VerifyWith((connection, token) => ExistsAsync(connection, 2, token));
        proxy.IsDown = true;

        var storing = final.CommitFinalAsync();
        await Task.Delay(TimeSpan.FromSeconds(2.5), Token);
        Assert.False(storing.IsCompleted);
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => quick.CommitAsync(Token))).Code);
        proxy.IsDown = false;
        await storing;

        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Final_work_gives_up_after_ten_seconds()
    {
        await using var gone = new Database($"Host=127.0.0.1;Port={FreePort.Next()};Username=x;Password=x;Timeout=2");
        var work = new WorkUnits(gone, _signal, NullLogger<UnitOfWork>.Instance).Begin();
        AddItem(work, 1);
        var started = TimeProvider.System.GetTimestamp();

        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(work.CommitFinalAsync)).Code);

        Assert.InRange(TimeProvider.System.GetElapsedTime(started), TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_cancellation_is_harmless_only_before_anything_was_sent()
    {
        using var early = new CancellationTokenSource();
        await early.CancelAsync();
        var never = _units.Begin();
        AddItem(never, 1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => never.CommitAsync(early.Token));

        using var late = new CancellationTokenSource();
        var work = _units.Begin();
        AddItem(work, 1);
        work.Add(WorkPhase.Write, "SELECT pg_sleep(20)", []);
        var committing = work.CommitAsync(late.Token);
        await Eventually.TrueAsync(async () => await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'PgSleep'") is 1L);
        await late.CancelAsync();
        await Assert.ThrowsAsync<CommitUnknownException>(() => committing);
    }

    [Fact]
    public async Task A_request_that_never_arrived_is_sent_again()
    {
        await using var proxy = await UseProxyAsync();
        var work = _units.Begin();
        AddItem(work, 1);
        work.VerifyWith((connection, token) => ExistsAsync(connection, 1, token));
        proxy.CutRequests(1);

        await work.CommitAsync(Token);

        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Without_a_way_to_verify_the_end_is_unknown()
    {
        await using var proxy = await UseProxyAsync();
        var work = _units.Begin();
        AddItem(work, 1);
        work.Ring(Hints.Job);
        proxy.CutAnswers(1);

        await Assert.ThrowsAsync<CommitUnknownException>(() => work.CommitAsync(Token));

        Assert.Equal(1, await CountAsync());
        Assert.Empty(_signal.Hints);
    }

    [Fact]
    public async Task When_nobody_can_be_asked_after_a_lost_answer_the_end_is_unknown()
    {
        await using var proxy = await UseProxyAsync();
        var work = _units.Begin();
        AddItem(work, 1);
        work.VerifyWith((connection, token) => ExistsAsync(connection, 1, token));
        proxy.CutAnswers(int.MaxValue);

        await Assert.ThrowsAsync<CommitUnknownException>(() => work.CommitAsync(Token));
    }

    [Fact]
    public async Task A_database_that_was_never_reached_is_unavailable_and_nothing_is_unknown()
    {
        await using var gone = new Database($"Host=127.0.0.1;Port={FreePort.Next()};Username=x;Password=x;Timeout=2");
        var work = new WorkUnits(gone, _signal, NullLogger<UnitOfWork>.Instance).Begin();
        AddItem(work, 1);

        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => work.CommitAsync(Token))).Code);
    }

    [Fact]
    public async Task Statements_can_be_added_from_several_threads()
    {
        var work = _units.Begin();
        await Task.WhenAll(Enumerable.Range(1, 200).Select(id => Task.Run(() => AddItem(work, id), Token)));

        await work.CommitAsync(Token);

        Assert.Equal(200, await CountAsync());
    }

    private static void AddItem(UnitOfWork work, int id, WorkPhase phase = WorkPhase.Write) =>
        work.Add(phase, Insert, [Int(id), new NpgsqlParameter<string> { TypedValue = "v" }]);

    private static NpgsqlParameter<int> Int(int value) => new() { TypedValue = value };

    private static async Task<bool> ExistsAsync(NpgsqlConnection connection, int id, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM item WHERE id = $1)", connection) { Parameters = { Int(id) } };
        return (bool)(await command.ExecuteScalarAsync(token))!;
    }

    /// <summary>Stores item 1 once, like a unit of work that ends a request key.</summary>
    private UnitOfWork Guarded()
    {
        var work = _units.Begin();
        work.Add(WorkPhase.RequestKey, "SELECT portaqor.require(NOT EXISTS (SELECT 1 FROM item WHERE id = 1), 'PQ003')", []);
        AddItem(work, 1);
        return work;
    }

    private UnitOfWork Failing(string state)
    {
        var work = _units.Begin();
        AddItem(work, 1);
        work.Add(WorkPhase.Write, "SELECT portaqor.require(false, $1)", [new NpgsqlParameter<string> { TypedValue = state }]);
        return work;
    }

    private async Task<CutConnection> UseProxyAsync()
    {
        var direct = new NpgsqlConnectionStringBuilder(_database.ConnectionString);
        var proxy = new CutConnection(direct.Port);
        var through = new Database(new NpgsqlConnectionStringBuilder(_database.ConnectionString) { Port = proxy.Port, Timeout = 5 }.ConnectionString);
        _units = new WorkUnits(through, _signal, NullLogger<UnitOfWork>.Instance);
        _database.Also = through;
        // A connection in the pool, so that the next bytes belong to the batch.
        await using (await through.OpenAsync(Token)) { }
        return proxy;
    }

    private async Task<JobLease> CreateJobAsync()
    {
        var lease = new JobLease(Guid.CreateVersion7(), 1, Guid.CreateVersion7());
        await using var command = _database.Source.CreateCommand("""
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, max_failures, reference, context, input,
                state, attempt, worker_id, lease_until, started_at)
            VALUES ($1, 'main', 'customers', 'test', 1, 'system', 'test', 5, 'TEST-TEST', '{}', '{}', 'running', $2, $3, now() + interval '1 minute', now())
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = lease.JobId });
        command.Parameters.Add(Int(lease.Attempt));
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = lease.InstanceId });
        await command.ExecuteNonQueryAsync(Token);
        return lease;
    }

    private async Task<long> CountAsync() => (long)(await ScalarAsync("SELECT count(*) FROM item"))!;

    private async Task<string[]> ValuesAsync() => (string[])(await ScalarAsync("SELECT array_agg(value ORDER BY id) FROM item"))!;

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var command = _database.Source.CreateCommand(sql);
        return await command.ExecuteScalarAsync(Token);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = _database.Source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Token);
    }

    private sealed class Database(string connectionString) : IDatabase, IAsyncDisposable
    {
        public string ConnectionString => connectionString;

        public NpgsqlDataSource Source { get; } = NpgsqlDataSource.Create(connectionString);

        public NpgsqlDataSource Unprepared => Source;

        public bool IsAvailable => true;

        /// <summary>Disposed together with this one.</summary>
        public Database? Also { get; set; }

        public async ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await Source.OpenConnectionAsync(cancellationToken);
            }
            // As the product does it. On macOS a connection that breaks while it opens ends with a SocketException.
            catch (Exception exception) when (exception is NpgsqlException || DatabaseErrors.IsLostConnection(exception))
            {
                throw new PortaqorException(ErrorCode.Unavailable, "PostgreSQL cannot be reached.", exception);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Source.DisposeAsync();
            if (Also is not null) await Also.DisposeAsync();
        }
    }

    private sealed class Signal : IChangeSignal
    {
        public ConcurrentQueue<string> Hints { get; } = new();

        public void Ring(string hint) => Hints.Enqueue(hint);

        public IDisposable Subscribe(string prefix, Action<string> receive, Action? connected = null) => throw new NotSupportedException();
    }
}
