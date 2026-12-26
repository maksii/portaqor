using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>Whether a deleted file is really gone. With a server of its own, whose log is as talkative as possible and inside the data folder.</summary>
[Collection(nameof(CrashTests))]
public sealed class DeletedFileTests : IAsyncLifetime
{
    private const string Data = "/var/lib/postgresql";
    private const string Replica = "/tmp/replica";

    private PostgresServer _server = null!;
    private TestDatabase _database = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no PostgreSQL.");
        // The change log is kept whole. Otherwise its old parts are used again, and a file in them would not be noticed.
        _server = await PostgresServer.StartAsync(
            "files", durable: false, "shared_buffers=4MB", "wal_keep_size=1GB", "logging_collector=on", "log_directory=log", "log_statement=all", "log_min_duration_statement=0", "log_error_verbosity=verbose");
        _database = await TestDatabase.CreateAsync(_server);
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task No_byte_of_a_deleted_file_is_in_the_data_the_log_the_replica_a_backup_or_a_dump()
    {
        await _server.RunAsync("pg_basebackup", "-U", "postgres", "-D", Replica, "-R", "-X", "stream", "--checkpoint=fast", "--no-sync");
        await _server.RunAsync("sh", "-c", $"chown -R postgres {Replica} && su postgres -c \"pg_ctl -D {Replica} -o '-p 5433 -c max_connections=300 -c wal_keep_size=1GB' -l /tmp/replica.log -w start\"");
        await using var files = new TestFiles(_database);
        var (secret, control) = (Marker('S'), Marker('C'));
        // The same bytes in an ordinary table. If the search finds them nowhere, it is the search that is broken.
        await _database.ExecuteAsync("CREATE TABLE control (bytes bytea STORAGE EXTERNAL)");
        await _database.ExecuteAsync("CREATE EXTENSION pg_buffercache");
        await using (var connection = await _database.Source.OpenConnectionAsync(Token))
        await using (var import = await connection.BeginBinaryImportAsync("COPY control (bytes) FROM STDIN (FORMAT binary)", Token))
        {
            await import.StartRowAsync(Token);
            await import.WriteAsync(Content(control), NpgsqlDbType.Bytea, Token);
            await import.CompleteAsync(Token);
        }

        var stored = await files.Incoming.StoreAsync(
            files.Call(Guid.NewGuid()), TestFiles.Rule(2, ".pdf"), "a.pdf", null, new MemoryStream(Content(secret)), Token);
        var job = await files.AttachAsync(stored.Id);
        Assert.Equal(Content(secret), await TestContent.ReadAsync(await files.Incoming.OpenAsync(files.JobCall(job), stored.Id, Token)));

        // While the file lives, it is in its table and in a dump with default options, which the operations guide says. It is nowhere else.
        await SaveAsync("live");
        var live = (await FindAsync(secret))[0];
        Assert.Contains(live, path => path.StartsWith($"{Data}/", StringComparison.Ordinal) && path.Contains("/base/", StringComparison.Ordinal));
        Assert.Contains("/tmp/live-default.sql", live);
        Assert.Equal(2, live.Length);

        await files.EndJobAsync(job);
        await files.Incoming.ReleaseAsync(stored.Id);
        await SaveAsync("after");

        const string statement = "COPY portaqor.temporary_file_piece_";
        var found = await FindAsync(secret, control, statement);
        Assert.Equal(["/tmp/live-default.sql"], found[0]);
        // The search sees each of these places, also the log, where the statements are.
        foreach (var place in (string[])[$"{Data}/", $"{Replica}/", "/tmp/after/"]) AssertFound(found[1], place, "/base/");
        // A backup has only the changes from its own start on.
        foreach (var place in (string[])[$"{Data}/", $"{Replica}/"]) AssertFound(found[1], place, "/pg_wal/");
        foreach (var place in (string[])[$"{Data}/", "/tmp/after/"]) AssertFound(found[2], place, "/log/");
        Assert.Contains("/tmp/after.sql", found[1]);
        Assert.Contains("/tmp/after-default.sql", found[1]);

        static void AssertFound(string[] paths, string start, string part) =>
            Assert.True(
                paths.Any(path => path.StartsWith(start, StringComparison.Ordinal) && path.Contains(part, StringComparison.Ordinal)),
                $"Not found in {start}…{part}, only in {string.Join(", ", paths)}");
    }

    /// <summary>24 letters, so that the Base64 text of the repeated marker repeats too.</summary>
    private static string Marker(char start) => start + Guid.NewGuid().ToString("N")[..23];

    private static byte[] Content(string marker) => Encoding.ASCII.GetBytes("%PDF-1" + string.Concat(Enumerable.Repeat(marker, 40_000)));

    /// <summary>A base backup, a dump as documented and one with default options.</summary>
    private async Task SaveAsync(string name)
    {
        await _database.ExecuteAsync("CHECKPOINT");
        await EvictUnloggedAsync();
        await _server.RunAsync("pg_basebackup", "-U", "postgres", "-D", $"/tmp/{name}", "-X", "stream", "--checkpoint=fast", "--no-sync");
        var database = new NpgsqlConnectionStringBuilder(_database.ConnectionString).Database!;
        await _server.RunAsync("pg_dump", "-U", "postgres", "--no-sync", "--no-unlogged-table-data", "-f", $"/tmp/{name}.sql", database);
        await _server.RunAsync("pg_dump", "-U", "postgres", "--no-sync", "-f", $"/tmp/{name}-default.sql", database);
        // The replica has everything up to now.
        // Part of a transaction of its own, so the commit flushes it: every supported PostgreSQL does that.
        var position = await _database.ScalarAsync<string>("SELECT pg_logical_emit_message(true, 'test', 'end')::text");
        await Eventually.PassesAsync(async () => Assert.StartsWith(
            "t", await _server.RunAsync("psql", "-U", "postgres", "-p", "5433", "-Atc", $"SELECT pg_last_wal_replay_lsn() >= '{position}'"), StringComparison.Ordinal), TimeSpan.FromSeconds(30));
        await _server.RunAsync("psql", "-U", "postgres", "-p", "5433", "-c", "CHECKPOINT");
    }

    /// <summary>
    /// A checkpoint does not write unlogged tables. On a busy server their pages reach the disk whenever memory is needed, as here. PostgreSQL 18 can be
    /// told to do that. An older one does it when other pages need the memory, which is small on this server.
    /// </summary>
    private async Task EvictUnloggedAsync()
    {
        if (await _database.ScalarAsync<int>("SELECT current_setting('server_version_num')::int") >= 180000)
        {
            await _database.ExecuteAsync("SELECT pg_buffercache_evict_all()");
            return;
        }

        await _database.ExecuteAsync("CREATE TABLE IF NOT EXISTS filler (text text)");
        await Eventually.TrueAsync(async () =>
        {
            await _database.ExecuteAsync("INSERT INTO filler SELECT repeat('x', 4000) FROM generate_series(1, 2000)");
            return await _database.ScalarAsync<long>("""
                SELECT count(*) FROM pg_buffercache b JOIN pg_class c ON b.relfilenode = pg_relation_filenode(c.oid)
                 WHERE b.isdirty AND c.relpersistence = 'u' AND b.reldatabase = (SELECT oid FROM pg_database WHERE datname = current_database())
                """) == 0;
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>For each text the files that contain it as it is, as hex or as Base64.</summary>
    private async Task<string[][]> FindAsync(params string[] texts)
    {
        var forms = texts.Select(FormsOf).ToArray();
        var found = texts.Select(_ => new SortedSet<string>(StringComparer.Ordinal)).ToArray();
        using var docker = Process.Start(new ProcessStartInfo("docker", ["exec", _server.Name, "tar", "-cf", "-", Data, "/tmp"]) { RedirectStandardOutput = true })!;
        await using var archive = new TarReader(docker.StandardOutput.BaseStream);
        const int block = 1024 * 1024, overlap = 256;
        var buffer = new byte[block + overlap];
        while (await archive.GetNextEntryAsync(copyData: false, Token) is { } entry)
        {
            if (entry.DataStream is not { } content) continue;
            var kept = 0;
            while (await content.ReadAtLeastAsync(buffer.AsMemory(kept, block), block, throwOnEndOfStream: false, Token) is > 0 and var count)
            {
                var length = kept + count;
                for (var index = 0; index < texts.Length; index++)
                {
                    if (forms[index].Any(form => buffer.AsSpan(0, length).IndexOf(form) >= 0)) found[index].Add($"/{entry.Name}");
                }

                kept = Math.Min(overlap, length);
                buffer.AsSpan(length - kept, kept).CopyTo(buffer);
            }
        }

        await docker.WaitForExitAsync(Token);
        return [.. found.Select(paths => paths.ToArray())];
    }

    private static byte[][] FormsOf(string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        var hex = Convert.ToHexStringLower(bytes);
        string[] forms = [text, hex, hex.ToUpperInvariant(), .. Enumerable.Range(0, 3).Select(shift => Convert.ToBase64String([.. bytes[shift..], .. bytes[..shift]]))];
        return [.. forms.Select(Encoding.ASCII.GetBytes)];
    }
}
