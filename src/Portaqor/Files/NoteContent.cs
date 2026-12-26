namespace Portaqor.Files;

/// <summary>
/// The content of a file on its way to a note. It has a limit of its own, because the one of the environment can be lower than that of the
/// operation.
/// </summary>
internal sealed class NoteContent(Stream content, long maxBytes) : ForwardStream
{
    /// <summary>Bytes read so far.</summary>
    public long Size { get; private set; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        var count = await content.ReadAsync(buffer, cancellationToken);
        Size += count;
        if (Size > maxBytes) throw new PortaqorException(ErrorCode.TooLarge, $"The environment takes files up to {maxBytes} bytes.");
        // It is not documented whether Dataverse still counts such a note as a file. If not, nobody would ever see it again.
        return Size > 0 ? count : throw PortaqorException.InvalidField("file", "The file is empty.");
    }
}
