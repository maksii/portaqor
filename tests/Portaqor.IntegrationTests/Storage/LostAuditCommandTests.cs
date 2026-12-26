using System.Globalization;
using Npgsql;
using Portaqor.IntegrationTests.Admin;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

/// <summary>The audit entries of commands when the answer of the commit that stores one is lost: each is there once, together with its change.</summary>
public sealed class LostAuditCommandTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Every_command_that_changes_something_is_entered_once()
    {
        var database = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres)) { Timeout = 5 };
        var direct = database.ConnectionString;
        await using var cut = new CutConnection(database.Port);
        database.Port = cut.Port;
        await using var product = await Product.BuildAsync(postgres, Register, new() { Database = database.ConnectionString });
        using var test = new TestDatabase(direct);
        await using var source = NpgsqlDataSource.Create(direct);
        await StoredWorld.AddAsync(source);

        await RunAsync("log.detail", "log", "detail", "contact", StoredWorld.Contact.ToString());
        var added = (Guid)(await test.ScalarAsync("SELECT id FROM portaqor.log_switch ORDER BY created_at DESC LIMIT 1"))!;
        await RunAsync("log.end", "log", "detail", "end", added.ToString());
        await RunAsync("work release import", "work", "release", "--site", "customers", "--type", "import");
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.job WHERE job_type = 'import' AND finished_at IS NULL AND NOT released"));
        // Only work that nobody has released can be discarded.
        await test.ExecuteAsync("UPDATE portaqor.job SET released = false");
        await RunAsync("work discard import", "work", "discard", "--site", "customers", "--type", "import", "--before", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await RunAsync("contact.erase", "contact", "erase", "0c000000-0000-4000-8000-0000000000ff");

        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.job WHERE job_type = 'import' AND finished_at IS NULL"));

        async Task RunAsync(string operation, params string[] command)
        {
            var count = $"SELECT count(*) FROM portaqor.audit_entry WHERE operation LIKE '%{operation}'";
            var before = (long)(await test.ScalarAsync(count))!;
            cut.CutAnswerTo(CutConnection.StoresAudit);

            // A command that cannot say whether its change is stored says so. Change and entry are one commit either way.
            var said = "";
            var failure = await Record.ExceptionAsync(async () => said = (await product.RunAsync(command)).Output);

            Assert.True(cut.HasCutAnswer, $"{string.Join(' ', command)}: {said} {failure}");
            Assert.Equal(before + 1, await test.ScalarAsync(count));
        }
    }

    private static void Register(PortaqorBuilder portaqor) =>
        portaqor.Job<Note, None>("import").WithoutRecord("A sample.").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(None.Value));

    private sealed record Note(string Text);
}
