using Portaqor.Files;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>Runs alone, because it counts what the whole process allocates.</summary>
[CollectionDefinition(nameof(RunsAlone), DisableParallelization = true)]
public sealed class RunsAlone;

/// <summary>Files pass through. They are never held in memory.</summary>
[Collection(nameof(RunsAlone))]
public sealed class LargeFileTests(PostgresFixture postgres)
{
    private const long Size = 100L * 1024 * 1024;

    // Whatever is allocated in total is more than what is held at one moment. A tenth of the file leaves room for the buffers of the connections.
    private const long MaxAllocated = Size / 10;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_temporary_file_of_100_MB_needs_no_memory_in_either_direction()
    {
        await using var database = await TestDatabase.CreateAsync(postgres);
        await using var files = new TestFiles(database, settings: [("Files:MaxMb", "100")]);
        StoredFile stored = null!;

        var up = await AllocatedAsync(async () => stored = await files.Incoming.StoreAsync(
            files.Call(Guid.NewGuid()), TestFiles.Rule(100, ".pdf"), "a.pdf", null, new GeneratedBody(Size), Token));
        var file = await files.Incoming.OpenAsync(files.JobCall(await files.AttachAsync(stored.Id)), stored.Id, Token);
        var length = 0L;
        var down = await AllocatedAsync(async () =>
        {
            await using var content = await file.OpenReadAsync(Token);
            var buffer = new byte[81920];
            while (await content.ReadAsync(buffer, Token) is > 0 and var count) length += count;
        });

        Assert.Equal(Size, length);
        Assert.Equal(GeneratedBody.HashOf(Size), stored.Hash);
        TestContext.Current.TestOutputHelper!.WriteLine($"Allocated: {up / 1024} KB for the upload, {down / 1024} KB for the download.");
        Assert.InRange(up, 0, MaxAllocated);
        Assert.InRange(down, 0, MaxAllocated);
    }

    [Fact]
    public async Task A_file_of_100_MB_that_passes_through_needs_no_memory()
    {
        await using var database = await TestDatabase.CreateAsync(postgres);
        await using var files = new TestFiles(database);
        long size = 0;
        byte[]? hash = null;

        var allocated = await AllocatedAsync(async () =>
        {
            await using var received = await files.Incoming.ReceiveAsync(files.Call(Guid.NewGuid()), TestFiles.Rule(100, ".pdf"), "a.pdf", null, new GeneratedBody(Size), Token);
            await using var opened = await received.File.OpenReadAsync(Token);
            await using var content = new NoteContent(opened, Size);
            await content.CopyToAsync(Stream.Null, Token);
            (size, hash) = (content.Size, received.Hash);
        });

        Assert.Equal(Size, size);
        Assert.Equal(GeneratedBody.HashOf(Size), hash);
        TestContext.Current.TestOutputHelper!.WriteLine($"Allocated: {allocated / 1024} KB.");
        Assert.InRange(allocated, 0, 1024 * 1024);
    }

    /// <summary>The highest setting that Dataverse has. The fake keeps the note in memory, so this does not measure any.</summary>
    [Fact]
    public async Task The_highest_setting_of_an_environment_takes_almost_94_MB()
    {
        const int largest = 98_304_000;
        // More than 128 MB cannot be set, so a higher number is a mistake somewhere and allows no more.
        await using var world = await NoteWorld.StartAsync(
            postgres, maxMb: 95, prepare: world => world.Dataverse.Update("organization", world.Dataverse.OrganizationId, new { maxuploadfilesize = 150_000_000 }));

        Assert.Equal("413 too_large", await UploadAsync(largest + 1));
        Assert.Empty(world.Dataverse.Rows("annotation"));
        Assert.Equal("200", await UploadAsync(largest));
        Assert.Equal(largest, Assert.Single(world.Dataverse.Rows("annotation"))["filesize"]);

        async Task<string> UploadAsync(int size)
        {
            using var response = await world.SendAsync("upload", world.Ada, NoteWorld.Form(new { recordId = world.Case }, "a.pdf", new StreamedContent(new GeneratedBody(size))));
            return (await PageCalls.PageAnswer.ReadAsync(response)).Outcome;
        }
    }

    private static async Task<long> AllocatedAsync(Func<Task> run)
    {
        var before = GC.GetTotalAllocatedBytes(precise: true);
        await run();
        return GC.GetTotalAllocatedBytes(precise: true) - before;
    }
}
