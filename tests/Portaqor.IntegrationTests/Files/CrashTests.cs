using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>What a crash of PostgreSQL does to temporary files. With a server of its own that writes safely.</summary>
[Collection(nameof(CrashTests))]
public sealed class CrashTests : IAsyncLifetime
{
    private PostgresServer _server = null!;
    private TestDatabase _database = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no PostgreSQL.");
        _server = await PostgresServer.StartAsync("files", durable: true);
        _database = await TestDatabase.CreateAsync(_server);
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task A_crash_loses_the_content_and_a_clean_restart_keeps_it()
    {
        await using var files = new TestFiles(_database);
        var content = TestContent.Pdf(700_000);
        var stored = await files.Incoming.StoreAsync(files.Call(Guid.NewGuid()), TestFiles.Rule(1, ".pdf"), "a.pdf", null, new MemoryStream(content), Token);
        var call = files.JobCall(await files.AttachAsync(stored.Id));

        await _server.StopAsync();
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => files.Incoming.OpenAsync(call, stored.Id, Token))).Code);
        await _server.StartAgainAsync();
        Assert.Equal(content, await TestContent.ReadAsync(await files.Incoming.OpenAsync(call, stored.Id, Token)));

        await _server.KillAsync();
        await _server.StartAgainAsync();
        var lost = await Assert.ThrowsAsync<PermanentJobException>(() => files.Incoming.OpenAsync(call, stored.Id, Token));
        Assert.Contains("upload the file again", lost.Message, StringComparison.Ordinal);

        // The row does not keep its place for long, and the place can be used again.
        Assert.Equal(1, await files.CountAsync());
        await _database.ExecuteAsync("UPDATE portaqor.temporary_file SET delete_after = now()");
        await files.Temporary.SweepAsync(Token);
        var again = await files.Incoming.StoreAsync(files.Call(Guid.NewGuid()), TestFiles.Rule(1, ".pdf"), "a.pdf", null, new MemoryStream(content), Token);
        Assert.Equal(content, await TestContent.ReadAsync(await files.Incoming.OpenAsync(files.JobCall(await files.AttachAsync(again.Id)), again.Id, Token)));
    }

    [Fact]
    public async Task A_crash_during_an_upload_refuses_it_and_leaves_nothing()
    {
        await using var files = new TestFiles(_database);
        // Both pools are full of connections that the crash will break.
        await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            await using var first = await _database.Source.OpenConnectionAsync(Token);
            await using var second = await _database.Unprepared.OpenConnectionAsync(Token);
            await Task.Delay(300, Token);
        }));
        var body = new GeneratedBody(5_000_000)
        {
            Before = async (position, _) =>
            {
                if (position != 2 * 1024 * 1024) return;
                await _server.KillAsync();
                await _server.StartAgainAsync();
            },
        };

        var refusal = await Assert.ThrowsAsync<PortaqorException>(
            () => files.Incoming.StoreAsync(files.Call(Guid.NewGuid()), TestFiles.Rule(5, ".pdf"), "a.pdf", null, body, Token));

        Assert.Equal(ErrorCode.Unavailable, refusal.Code);
        await files.Temporary.SweepAsync(Token);
        Assert.Equal((0, 0, 0), (await files.CountAsync(), await files.UsedSlotsAsync(), await files.ContentBytesAsync()));
    }
}
