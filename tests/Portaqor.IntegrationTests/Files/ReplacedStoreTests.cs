using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>A store that a consumer has registered.</summary>
public sealed class ReplacedStoreTests(PostgresFixture postgres) : TemporaryFileTests(postgres)
{
    private LocalDiskStore _store = null!;

    private protected override ITemporaryFileStore? Store => _store;

    /// <summary>The folder comes last, because nobody deletes it when the database does not start.</summary>
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _store = LocalDiskStore.Create();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _store.Dispose();
    }

    [Fact]
    public async Task No_byte_reaches_PostgreSQL()
    {
        await using var files = Create();
        await StoreAsync(files, 100_000);

        Assert.Equal((1, 0, 0), (_store.FileCount, await files.UsedSlotsAsync(), await files.ContentBytesAsync()));
    }

    [Fact]
    public async Task A_store_that_is_down_refuses_uploads_and_deletes_later()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, 10);
        _store.Fault = new HttpRequestException("down");

        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => StoreAsync(files, 10))).Code);
        await files.Incoming.DeleteAsync(stored.Id, Token);
        Assert.False(await files.Temporary.SweepAsync(Token));
        Assert.Equal((2, 1), (await files.CountAsync(), _store.FileCount));
        Assert.All(files.Log.Texts, text => Assert.DoesNotContain("a.pdf", text, StringComparison.Ordinal));

        _store.Fault = null;
        await files.Temporary.SweepAsync(Token);
        await AssertNothingIsLeftAsync(files);
    }

    [Fact]
    public async Task Changed_content_is_never_taken_for_whole()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, 10);
        var file = await files.Incoming.OpenAsync(files.JobCall(await files.AttachAsync(stored.Id)), stored.Id, Token);

        foreach (var other in (byte[][])[TestContent.Pdf(9), TestContent.Pdf(11), new byte[10], []])
        {
            _store.Overwrite(stored.Id, other);
            await Assert.ThrowsAsync<PermanentJobException>(() => TestContent.ReadAsync(file));
        }
    }

    [Fact]
    public async Task Files_from_before_the_replacement_stay_usable()
    {
        await using var before = new TestFiles(Database);
        await using var after = Create();
        var old = await StoreAsync(before, 10);

        var file = await after.Incoming.OpenAsync(after.JobCall(await after.AttachAsync(old.Id)), old.Id, Token);
        Assert.Equal(TestContent.Pdf(10), await TestContent.ReadAsync(file));
        await after.Incoming.DeleteAsync(old.Id, Token);
        await AssertNothingIsLeftAsync(after);
    }

    [Fact]
    public async Task Files_of_a_store_that_was_removed_are_reported()
    {
        await using var before = Create();
        await using var after = new TestFiles(Database);
        var stored = await StoreAsync(before, 10);

        await after.Incoming.DeleteAsync(stored.Id, Token);

        Assert.Equal(0, await after.CountAsync());
        Assert.Contains(stored.Id.ToString(), Assert.Single(after.Log.Texts), StringComparison.Ordinal);
    }

    private protected override async Task AssertNothingIsLeftAsync(TestFiles files)
    {
        await base.AssertNothingIsLeftAsync(files);
        Assert.Equal(0, _store.FileCount);
    }
}
