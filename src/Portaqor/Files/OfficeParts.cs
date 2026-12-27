using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Portaqor.Files;

/// <summary>
/// Decides at the end of a ZIP file whether it is an Office document of the expected kind. Every ZIP file starts with the same bytes, and
/// its list of parts comes last, so this looks for entries of the list while the file passes and keeps only their positions.
/// </summary>
internal sealed class OfficeParts(string mainPart)
{
    private const int EntryLength = 46;
    private const int EndLength = 22;
    private const int SuffixLength = 4;

    private readonly byte[] _mainPart = Encoding.ASCII.GetBytes(mainPart);
    private readonly bool _isWorkbook = mainPart == "xl/workbook";
    private readonly byte[] _rest = new byte[EntryLength + Math.Max(ContentTypes.Length, mainPart.Length + SuffixLength) - 1];
    private int _restLength;
    private long _position;

    // The last ones count: a file inside the file can have a list of its own.
    private long _types = -1;
    private long _main = -1;
    private (long At, long ListStart, long ListLength, int Comment)? _end;

    private static ReadOnlySpan<byte> ContentTypes => "[Content_Types].xml"u8;

    public void Append(ReadOnlySpan<byte> data)
    {
        var window = ArrayPool<byte>.Shared.Rent(_restLength + data.Length);
        try
        {
            _rest.AsSpan(0, _restLength).CopyTo(window);
            data.CopyTo(window.AsSpan(_restLength));
            var all = window.AsSpan(0, _restLength + data.Length);
            // What starts in the last bytes can be incomplete. It is looked at with the next data.
            var ready = Math.Max(all.Length - _rest.Length, 0);
            Scan(all, ready);
            all[ready..].CopyTo(_rest);
            _restLength = all.Length - ready;
            _position += ready;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(window);
        }
    }

    /// <summary>Call it once, after the last byte.</summary>
    public bool AreComplete()
    {
        Scan(_rest.AsSpan(0, _restLength), _restLength);
        if (_end is not { } end || end.At + EndLength + end.Comment != _position + _restLength) return false;
        var limit = end.ListStart + end.ListLength;
        return limit <= end.At && _types >= end.ListStart && _types + EntryLength + ContentTypes.Length <= limit
            && _main >= end.ListStart && _main + EntryLength + _mainPart.Length + SuffixLength <= limit;
    }

    /// <param name="data">What is there.</param>
    /// <param name="ready">Only what starts before this is looked at.</param>
    private void Scan(ReadOnlySpan<byte> data, int ready)
    {
        for (var at = 0; at < ready; at += 2)
        {
            var next = data[at..].IndexOf("PK"u8);
            if (next < 0 || (at += next) >= ready) return;
            var found = data[at..];
            if (found.Length >= EntryLength && found.StartsWith("PK\x01\x02"u8))
            {
                // The end of a long name can be missing here, so its length decides and not where the data ends.
                var length = BinaryPrimitives.ReadUInt16LittleEndian(found[28..]);
                var name = found[EntryLength..];
                if (length == ContentTypes.Length && name.StartsWith(ContentTypes)) _types = _position + at;
                if (length == _mainPart.Length + SuffixLength && name.StartsWith(_mainPart))
                {
                    var suffix = name[_mainPart.Length..];
                    if (suffix.StartsWith(".xml"u8) || (_isWorkbook && suffix.StartsWith(".bin"u8))) _main = _position + at;
                }
            }
            else if (found.Length >= EndLength && found.StartsWith("PK\x05\x06"u8))
            {
                _end = (_position + at, BinaryPrimitives.ReadUInt32LittleEndian(found[16..]), BinaryPrimitives.ReadUInt32LittleEndian(found[12..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(found[20..]));
            }
        }
    }
}
