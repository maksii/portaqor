using Portaqor.Calls;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Reference = Portaqor.Testing.Reference;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>Files of notes, block by block.</summary>
public sealed class NoteFileTests : IAsyncLifetime
{
    private const int Block = 2 * 1024 * 1024;

    private static readonly RowAccess Everything = new RowAccess.Application(RowPredicate.Everything);

    private TetherWorld _world = null!;
    private Guid _account;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private FakeDataverse Dataverse => _world.Dataverse;

    public async ValueTask InitializeAsync()
    {
        _world = await TetherWorld.StartAsync();
        _account = Dataverse.Add("account", new { name = "North" });
        Dataverse.Update("organization", Dataverse.OrganizationId, new { maxuploadfilesize = 131_072_000 });
        await _world.Catalog.FindAsync(_world.Environment, "annotation", Token);
        await _world.Catalog.FindAsync(_world.Environment, "account", Token);
        Dataverse.Requests.Clear();
    }

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    private CheckedCreate Note(Guid? id = null, RowAccess? access = null) => new("annotation", id ?? Guid.NewGuid(), new Dictionary<string, object?>
    {
        ["subject"] = "Report", ["filename"] = "report.pdf", ["mimetype"] = "application/pdf", ["isdocument"] = true, ["objectid"] = new RowReference("account", _account),
    }, access ?? Everything);

    private static byte[] Content(int size)
    {
        var bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        return bytes;
    }

    private async Task<CheckedRow> FindAsync(Guid id, RowAccess? access = null) => (await _world.Connection.FindAsync(_world.Call(), access ?? Everything, "annotation", id, ["filename"], Token))!;

    private static async Task<byte[]> ReadAsync(Stream stream)
    {
        using var all = new MemoryStream();
        await stream.CopyToAsync(all, Token);
        return all.ToArray();
    }

    private static Task Nothing(CancellationToken cancellationToken) => Task.CompletedTask;

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(Block, 1)]
    [InlineData(Block + 1, 2)]
    [InlineData((5 * 1024 * 1024) + 3, 3)]
    public async Task A_file_goes_up_and_comes_back_unchanged(int size, int blocks)
    {
        var content = Content(size);
        var note = Note();
        var call = _world.Call();

        await _world.Connection.CreateNoteFileAsync(call, note, new SlowStream(content), Nothing, Token);

        Assert.Equal(blocks + 2, Dataverse.Requests.Count);
        Assert.Equal(blocks, Dataverse.Requests.All.Count(request => request.Address.StartsWith("UploadBlock", StringComparison.Ordinal)));
        Assert.Contains("CommitAnnotationBlocksUpload?tag=TEST-REFERENCE", Dataverse.Requests.All[^1].Address, StringComparison.Ordinal);
        var row = Dataverse.Find("annotation", note.Id)!;
        Assert.Equal(("report.pdf", "application/pdf", size, new Reference("account", _account)), (row["filename"], row["mimetype"], row["filesize"], row["objectid"]));

        await using var stream = await _world.Connection.OpenNoteFileAsync(_world.Call(), await FindAsync(note.Id), Token);
        Assert.Equal(content, await ReadAsync(stream));
    }

    [Fact]
    public async Task Only_one_block_is_in_memory()
    {
        var content = Content((3 * Block) + 10);
        long read = 0;
        var ahead = 0L;
        var stream = new SlowStream(content, () =>
        {
            var sent = Dataverse.Requests.All.Count(request => request.Address == "UploadBlock") * (long)Block;
            ahead = Math.Max(ahead, Volatile.Read(ref read) - sent);
        }, count => Interlocked.Add(ref read, count));
        var note = Note();
        await _world.Connection.CreateNoteFileAsync(_world.Call(), note, stream, Nothing, Token);
        Assert.InRange(ahead, 1, Block);

        Dataverse.Requests.Clear();
        await using var download = await _world.Connection.OpenNoteFileAsync(_world.Call(), await FindAsync(note.Id), Token);
        Assert.Equal(0, Blocks());
        var buffer = new byte[1000];
        await download.ReadExactlyAsync(buffer, Token);
        Assert.Equal(content[..1000], buffer);
        Assert.Equal(1, Blocks());
        await download.ReadExactlyAsync(new byte[Block], Token);
        Assert.Equal(2, Blocks());
        // The browser is gone.
        await download.DisposeAsync();
        Assert.Equal(0, await download.ReadAsync(buffer, Token));
        Assert.Equal(2, Blocks());

        int Blocks() => Dataverse.Requests.All.Count(request => request.Address == "DownloadBlock");
    }

    [Fact]
    public async Task Nothing_exists_before_the_last_request()
    {
        // The content is broken, for example by a virus scanner that stopped it.
        var call = _world.Call();
        var broken = new SlowStream(Content(Block + 5), () => { if (Dataverse.Requests.Count > 1) throw new IOException("stopped"); });
        await Assert.ThrowsAsync<IOException>(() => _world.Connection.CreateNoteFileAsync(call, Note(), broken, Nothing, Token));
        Assert.False(call.Effects.Possible);

        // The right was taken away during the upload.
        call = _world.Call();
        await Assert.ThrowsAsync<PortaqorException>(() => _world.Connection.CreateNoteFileAsync(
            call, Note(), new SlowStream(Content(10)), _ => throw new PortaqorException(ErrorCode.Denied, "Access ended."), Token));
        Assert.False(call.Effects.Possible);

        Assert.DoesNotContain(Dataverse.Requests.All, request => request.Address.StartsWith("Commit", StringComparison.Ordinal));
        Assert.Empty(Dataverse.Rows("annotation"));
    }

    [Fact]
    public async Task Blocks_are_repeated_and_the_commit_is_verified()
    {
        // Every block fails once: with and without having arrived.
        var faults = new Queue<Fault>([Fault.Raw(502, ""), Fault.DropAfterwards(), Fault.DropBefore()]);
        var seen = new HashSet<string>();
        foreach (var fault in faults) Dataverse.Faults.Add(fault, request => request.Address == "UploadBlock" && seen.Add(request.Body), 1);
        var content = Content((2 * Block) + 5);
        var note = Note();
        await _world.Connection.CreateNoteFileAsync(_world.Call(), note, new SlowStream(content), Nothing, Token);
        await using (var stream = await _world.Connection.OpenNoteFileAsync(_world.Call(), await FindAsync(note.Id), Token)) Assert.Equal(content, await ReadAsync(stream));

        // Done, and the answer is lost. The ID shows it.
        Dataverse.Faults.Clear();
        Dataverse.Faults.Add(Fault.DropAfterwards(), request => request.Address.StartsWith("Commit", StringComparison.Ordinal), 1);
        note = Note();
        await _world.Connection.CreateNoteFileAsync(_world.Call(), note, new SlowStream(Content(5)), Nothing, Token);
        Assert.NotNull(Dataverse.Find("annotation", note.Id));

        // Lost before it was done: never sent twice, and the caller knows that nobody knows.
        Dataverse.Requests.Clear();
        Dataverse.Faults.Add(Fault.DropBefore(), request => request.Address.StartsWith("Commit", StringComparison.Ordinal), 1);
        var call = _world.Call();
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => _world.Connection.CreateNoteFileAsync(call, Note(), new SlowStream(Content(5)), Nothing, Token))).Code);
        Assert.True(call.Effects.Possible);
        Assert.Single(Dataverse.Requests.All, request => request.Address.StartsWith("Commit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_file_is_replaced_and_keeps_its_note()
    {
        var note = Note();
        await _world.Connection.CreateNoteFileAsync(_world.Call(), note, new SlowStream(Content(100)), Nothing, Token);
        var row = await FindAsync(note.Id);

        await _world.Connection.ReplaceNoteFileAsync(
            _world.Call(), new CheckedUpdate(row, new Dictionary<string, object?> { ["filename"] = "new.txt", ["mimetype"] = "text/plain" }), new SlowStream(Content(200)), Nothing, Token);

        var stored = Assert.Single(Dataverse.Rows("annotation"));
        Assert.Equal((note.Id, "new.txt", "Report", new Reference("account", _account)), (stored.Id, stored["filename"], stored["subject"], stored["objectid"]));
        await using var stream = await _world.Connection.OpenNoteFileAsync(_world.Call(), await FindAsync(note.Id), Token);
        Assert.Equal(Content(200), await ReadAsync(stream));
    }

    [Fact]
    public async Task A_wrong_block_is_never_passed_on()
    {
        var note = Note();
        await _world.Connection.CreateNoteFileAsync(_world.Call(), note, new SlowStream(Content(Block + 100)), Nothing, Token);
        foreach (var fault in new[] { Fault.ChangedBody(text => text.Replace("\"Data\":\"", "\"Data\":\"AAAA", StringComparison.Ordinal)), Fault.ChangedBody(text => text.Replace("\"Data\"", "\"Else\"", StringComparison.Ordinal)) })
        {
            await using var stream = await _world.Connection.OpenNoteFileAsync(_world.Call(), await FindAsync(note.Id), Token);
            Dataverse.Faults.Next(fault);
            Assert.Equal(ErrorCode.Failed, (await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(stream))).Code);
        }
    }

    [Fact]
    public async Task A_list_of_notes_never_loads_their_content()
    {
        var note = Note();
        await _world.Connection.CreateNoteFileAsync(_world.Call(), note, new SlowStream(Content(10)), Nothing, Token);
        Dataverse.Requests.Clear();

        await _world.Connection.FindAsync(_world.Call(), Everything, "annotation", note.Id, ["filename", "filesize"], Token);
        await _world.Application.QueryAsync(_world.Environment, FetchQuery.From("annotation").Select("filename"), DataversePurpose.Pages, Token);

        Assert.All(Dataverse.Requests.All, request =>
        {
            Assert.DoesNotContain("documentbody", request.DecodedAddress, StringComparison.Ordinal);
            Assert.DoesNotContain("all-attributes", request.DecodedAddress, StringComparison.Ordinal);
        });
    }

    /// <summary>Content that comes in small pieces, as from a network.</summary>
    private sealed class SlowStream(byte[] content, Action? beforeRead = null, Action<int>? afterRead = null) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            beforeRead?.Invoke();
            var count = Read(buffer.Span[..Math.Min(buffer.Length, 65_537)]);
            afterRead?.Invoke(count);
            return ValueTask.FromResult(count);
        }
    }
}
