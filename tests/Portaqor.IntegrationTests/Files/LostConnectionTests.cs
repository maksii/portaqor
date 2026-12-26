using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>Uploads and downloads whose connection to PostgreSQL breaks at the worst moments.</summary>
public sealed class LostConnectionTests(PostgresFixture postgres) : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private CutConnection _cut = null!;
    private TestDatabase _through = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await TestDatabase.CreateAsync(postgres);
        _cut = new CutConnection((await postgres.ServerAsync()).Port);
        _through = _database.Through(_cut.Port);
    }

    public async ValueTask DisposeAsync()
    {
        await _through.DisposeAsync();
        await _cut.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task An_upload_survives_lost_requests_and_lost_answers()
    {
        await using var files = new TestFiles(_through);
        for (var round = 0; round < 9; round++)
        {
            var content = TestContent.Pdf((3 * 512 * 1024) + round);
            // Each round loses something else: with the reservation, a piece in the middle or the end the request, the first answer or the second.
            var cutAt = (round / 3) switch { 0 => 0, 1 => 512 * 1024, _ => content.Length };
            var (body, wasCut) = (new MemoryStream(content), false);
            await using var watched = new WatchedStream(body, position =>
            {
                if (wasCut || position < cutAt) return;
                wasCut = true;
                if (round % 3 == 0) _cut.CutRequests(1);
                else _cut.CutAnswers(1, after: (round % 3) - 1);
            });

            var stored = await files.Incoming.StoreAsync(files.Call(Guid.NewGuid()), TestFiles.Rule(2, ".pdf"), "a.pdf", null, watched, Token);

            Assert.True(wasCut);
            var file = await files.Incoming.OpenAsync(files.JobCall(await files.AttachAsync(stored.Id)), stored.Id, Token);
            _cut.CutAnswers(1);
            Assert.Equal(content, await TestContent.ReadAsync(file));
        }

        Assert.Equal(9, await files.CountAsync());
    }

    [Fact]
    public async Task While_PostgreSQL_is_away_a_file_is_not_called_lost()
    {
        await using var files = new TestFiles(_through);
        var stored = await files.Incoming.StoreAsync(files.Call(Guid.NewGuid()), TestFiles.Rule(1, ".pdf"), "a.pdf", null, new MemoryStream(TestContent.Pdf(10)), Token);
        var call = files.JobCall(await files.AttachAsync(stored.Id));
        var file = await files.Incoming.OpenAsync(call, stored.Id, Token);

        _cut.IsDown = true;
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => files.Incoming.OpenAsync(call, stored.Id, Token))).Code);
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => file.OpenReadAsync(Token))).Code);
        await files.Incoming.DeleteAsync(stored.Id, Token);

        _cut.IsDown = false;
        Assert.Equal(TestContent.Pdf(10), await TestContent.ReadAsync(file));
    }

    /// <summary>Tells how far it was read, before each read.</summary>
    private sealed class WatchedStream(MemoryStream content, Action<long> before) : Portaqor.Files.ForwardStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            before(content.Position);
            return content.ReadAsync(buffer, cancellationToken);
        }
    }
}
