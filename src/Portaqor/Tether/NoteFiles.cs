using System.Buffers;
using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Portaqor.Tether;

/// <summary>
/// The files of notes in blocks. One block is in memory at a time, whatever the size of the file is. Nothing of an upload exists before its last
/// request. Singleton, safe for concurrent use.
/// </summary>
internal sealed class NoteFiles(DataverseClient client, DataverseWriter rows, ValueWriter bodies)
{
    private const string Table = "annotation";

    /// <summary>Dataverse accepts 4 MB, and Base64 makes a third more of it.</summary>
    public const int BlockSize = 2 * 1024 * 1024;

    /// <summary>Uploads <paramref name="content"/> and then writes the note.</summary>
    /// <param name="sender">Who sends.</param>
    /// <param name="note">ID and values of the note, with name and content type of the file.</param>
    /// <param name="isNew">False: the note exists.</param>
    /// <param name="content">Read once to its end.</param>
    /// <param name="beforeCommit">Runs directly before the last request.</param>
    /// <param name="cancellationToken">Ends the upload. Nothing is left of it.</param>
    public async Task UploadAsync(
        DataverseSender sender, RowToWrite note, bool isNew, Stream content, Func<CancellationToken, Task> beforeCommit, CancellationToken cancellationToken)
    {
        var target = await bodies.WriteTargetAsync(sender.Environment, await rows.FindTableAsync(sender.Environment, Table, cancellationToken), note, isNew, cancellationToken);
        string token;
        using (var answer = await client.SendAsync(sender, Question("InitializeAnnotationBlocksUpload", Body(writer => WriteTarget(writer, target))), cancellationToken)) token = Token(answer);
        var blocks = await UploadBlocksAsync(sender, token, content, cancellationToken);
        await beforeCommit(cancellationToken);
        var commit = Question($"CommitAnnotationBlocksUpload{DataverseWriter.Tag(sender)}", Body(writer =>
        {
            WriteTarget(writer, target);
            writer.WriteString("FileContinuationToken"u8, token);
            writer.WriteStartArray("BlockList"u8);
            foreach (var block in blocks) writer.WriteStringValue(block);
            writer.WriteEndArray();
        })) with { Effect = "upload of a file", IsRepeatable = false };
        try
        {
            using var answer = await client.SendAsync(sender, commit, cancellationToken);
        }
        catch (PortaqorException exception) when (isNew && exception.InnerException is DataverseException { MayBeDone: true })
        {
            if (await rows.ExistsAsync(sender, Table, note.Id, cancellationToken) is not true) throw;
        }
    }

    /// <summary>Opens the file of a note. The first request is sent here, the others while the stream is read.</summary>
    public async Task<Stream> OpenAsync(DataverseSender sender, Guid note, CancellationToken cancellationToken)
    {
        var request = Question("InitializeAnnotationBlocksDownload", Body(writer =>
        {
            writer.WriteStartObject("Target"u8);
            writer.WriteString("@odata.type"u8, $"Microsoft.Dynamics.CRM.{Table}");
            writer.WriteString("annotationid"u8, note);
            writer.WriteEndObject();
        }));
        using var answer = await client.SendAsync(sender, request, cancellationToken);
        return answer.Json!.Value.TryGetProperty("FileSizeInBytes"u8, out var size) && size.TryGetInt64(out var length)
            ? new Download(client, sender, Token(answer), length)
            : throw Unexpected();
    }

    private async Task<List<string>> UploadBlocksAsync(DataverseSender sender, string token, Stream content, CancellationToken cancellationToken)
    {
        var blocks = new List<string>();
        var quoted = JsonSerializer.Serialize(token);
        var buffer = ArrayPool<byte>.Shared.Rent(Base64.GetMaxEncodedToUtf8Length(BlockSize) + (quoted.Length * 3) + 256);
        try
        {
            while (true)
            {
                var id = Convert.ToBase64String(Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("D")));
                // The bytes are encoded where they were read, so a block needs one buffer only.
                var start = Encoding.UTF8.GetBytes($"{{\"FileContinuationToken\":{quoted},\"BlockId\":\"{id}\",\"BlockData\":\"", buffer);
                var length = await content.ReadAtLeastAsync(buffer.AsMemory(start, BlockSize), BlockSize, throwOnEndOfStream: false, cancellationToken);
                if (length == 0) return blocks;
                Base64.EncodeToUtf8InPlace(buffer.AsSpan(start), length, out var written);
                var end = start + written;
                "\"}"u8.CopyTo(buffer.AsSpan(end));
                using var answer = await client.SendAsync(sender, Question("UploadBlock", buffer.AsMemory(0, end + 2)), cancellationToken);
                blocks.Add(id);
                if (length < BlockSize) return blocks;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>These messages change nothing that anybody can see, so they can be repeated.</summary>
    private static DataverseRequest Question(string message, ReadOnlyMemory<byte> body) =>
        DataverseRequest.Post(message, Table, body) with { IsRepeatable = true };

    private static ReadOnlyMemory<byte> Body(Action<Utf8JsonWriter> write)
    {
        var body = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return body.WrittenMemory;
    }

    private static void WriteTarget(Utf8JsonWriter writer, ReadOnlyMemory<byte> target)
    {
        writer.WritePropertyName("Target"u8);
        writer.WriteRawValue(target.Span);
    }

    private static string Token(DataverseAnswer answer) =>
        answer.Json is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("FileContinuationToken"u8, out var token) && token.GetString() is { Length: > 0 } text ? text : throw Unexpected();

    private static PortaqorException Unexpected() => new(ErrorCode.Failed, "Dataverse answered a file message in another form than expected.");

    /// <summary>Asks for a block when the one before is used up.</summary>
    private sealed class Download(DataverseClient client, DataverseSender sender, string token, long size) : Stream
    {
        private byte[]? _buffer;
        private int _start;
        private int _end;
        private long _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return 0;
            if (_start == _end)
            {
                if (_offset >= size) return 0;
                await ReadBlockAsync(cancellationToken);
            }

            var length = Math.Min(buffer.Length, _end - _start);
            _buffer.AsSpan(_start, length).CopyTo(buffer.Span);
            _start += length;
            return length;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read it asynchronously.");

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _buffer, null) is { } buffer) ArrayPool<byte>.Shared.Return(buffer);
            (_start, _end, _offset) = (0, 0, size);
            base.Dispose(disposing);
        }

        private async Task ReadBlockAsync(CancellationToken cancellationToken)
        {
            var wanted = (int)Math.Min(BlockSize, size - _offset);
            var body = Body(writer =>
            {
                writer.WriteNumber("Offset"u8, _offset);
                writer.WriteNumber("BlockLength"u8, wanted);
                writer.WriteString("FileContinuationToken"u8, token);
            });
            using var answer = await client.SendAsync(sender, Question("DownloadBlock", body), cancellationToken);
            if (answer.Json is not { ValueKind: JsonValueKind.Object } json || !json.TryGetProperty("Data"u8, out var data) || data.ValueKind is not JsonValueKind.String) throw Unexpected();
            _buffer ??= ArrayPool<byte>.Shared.Rent(BlockSize);
            var length = Decode(data, _buffer);
            // More or less than asked for would move everything behind it.
            if (length != wanted) throw Unexpected();
            (_start, _end) = (0, length);
            _offset += length;
        }

        private static int Decode(JsonElement data, Span<byte> target)
        {
            var text = JsonMarshal.GetRawUtf8Value(data)[1..^1];
            if (!text.Contains((byte)'\\'))
                return Base64.DecodeFromUtf8(text, target, out _, out var length) is OperationStatus.Done ? length : throw Unexpected();
            // A plus sign can be written as an escape.
            return data.TryGetBytesFromBase64(out var bytes) && bytes.AsSpan().TryCopyTo(target) ? bytes.Length : throw Unexpected();
        }
    }
}
