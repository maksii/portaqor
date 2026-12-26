using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using Portaqor;

namespace Sample.Orders;

/// <summary>One order of the file: the number and the total.</summary>
public sealed record OrderLine(string Number, decimal Total)
{
    /// <summary>The columns that are written. The account is set by Portaqor from the job.</summary>
    public object Values => new { smp_number = Number, smp_total = Total, smp_status = OrderStatus.Open };

    /// <summary>Null for a row that is not an order.</summary>
    public static OrderLine? From(string[] row) =>
        row is [{ Length: > 0 and <= 20 } number, var total] && decimal.TryParse(total, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)
            ? new OrderLine(number, amount)
            : null;
}

/// <summary>
/// Reads the orders of a <c>.csv</c> file (<c>number;total</c>) or of the first sheet of an <c>.xlsx</c> file (number in A, total in B). Portaqor
/// limits the size of the upload, not what an archive unpacks to: a file of a few kilobytes can unpack to gigabytes. So this counts what it unpacks,
/// and refuses a file that goes over a fixed size.
/// </summary>
public static class OrderFile
{
    /// <summary>The types of file that an import takes. The job, the pages and the tests agree on this one list.</summary>
    public static readonly string[] Types = [".csv", ".xlsx"];

    public const int MaxMb = 2;

    /// <summary>The sum of all parts of an .xlsx file that are unpacked.</summary>
    public const long MaxUnpackedBytes = 16 * 1024 * 1024;

    public const int MaxRows = 10_000;

    private const string Sheets = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Relations = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    /// <summary>The rows of the file, without empty ones. Each row has the number and the total.</summary>
    /// <exception cref="PermanentJobException">The file cannot be read, or it is too large.</exception>
    public static async Task<List<string[]>> ReadAsync(Stream content, string name, CancellationToken cancellationToken)
    {
        if (!name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)) return await ReadCsvAsync(content, cancellationToken);

        // A ZIP file has its list of parts at the end, so reading it needs all of it. Its size is bounded by the upload limit.
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, cancellationToken);
        try
        {
            return ReadSheet(copy);
        }
        catch (Exception exception) when (exception is InvalidDataException or XmlException or ArgumentException or FormatException)
        {
            throw new PermanentJobException("The file cannot be read.");
        }
    }

    private static async Task<List<string[]>> ReadCsvAsync(Stream content, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(content);
        var rows = new List<string[]>();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            Add(rows, line.Split(';', StringSplitOptions.TrimEntries));
        }

        return rows;
    }

    private static List<string[]> ReadSheet(Stream archive)
    {
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
        var budget = new Budget(MaxUnpackedBytes);
        var strings = SharedStrings(zip, budget);
        var rows = new List<string[]>();
        using var reader = Open(zip, FirstSheet(zip, budget), budget);
        string[]? row = null;
        var column = 0;
        reader.MoveToContent();
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.NamespaceURI == Sheets && reader.LocalName == "row")
            {
                Close();
                row = ["", ""];
                column = 0;
                reader.Read();
            }
            else if (row is not null && reader.NodeType == XmlNodeType.Element && reader.NamespaceURI == Sheets && reader.LocalName == "c")
            {
                var cell = (XElement)XNode.ReadFrom(reader);
                var at = Column((string?)cell.Attribute("r")) ?? column;
                column = at + 1;
                if (at < row.Length) row[at] = Value(cell, strings).Trim();
            }
            else
            {
                reader.Read();
            }
        }

        Close();
        return rows;

        void Close()
        {
            if (row is not null && row.Any(value => value.Length > 0)) Add(rows, row);
        }
    }

    private static void Add(List<string[]> rows, string[] row)
    {
        if (rows.Count == MaxRows) throw new PermanentJobException($"The file has more than {MaxRows} rows.");
        rows.Add(row);
    }

    /// <summary>0 for A, 1 for B. Null without a reference.</summary>
    private static int? Column(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var column = 0;
        foreach (var letter in reference.TakeWhile(char.IsAsciiLetterUpper)) column = Math.Min(column * 26 + letter - 'A' + 1, 100);
        return column - 1;
    }

    private static string Value(XElement cell, List<string> strings)
    {
        XNamespace main = Sheets;
        var value = (string?)cell.Element(main + "v") ?? "";
        return (string?)cell.Attribute("t") switch
        {
            "s" => int.TryParse(value, CultureInfo.InvariantCulture, out var index) && index >= 0 && index < strings.Count ? strings[index] : "",
            "inlineStr" => string.Concat(cell.Element(main + "is")?.Descendants(main + "t").Select(text => text.Value) ?? []),
            _ => value,
        };
    }

    /// <summary>Excel keeps the texts of all sheets in one list and puts their positions into the cells.</summary>
    private static List<string> SharedStrings(ZipArchive zip, Budget budget)
    {
        var strings = new List<string>();
        if (zip.GetEntry("xl/sharedStrings.xml") is null) return strings;

        XNamespace main = Sheets;
        using var reader = Open(zip, "xl/sharedStrings.xml", budget);
        reader.MoveToContent();
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.NamespaceURI == Sheets && reader.LocalName == "si")
            {
                // Two cells for each row, so more texts than that cannot all be used.
                if (strings.Count == 2 * MaxRows) throw new PermanentJobException("The file has too many texts.");
                strings.Add(string.Concat(((XElement)XNode.ReadFrom(reader)).Descendants(main + "t").Select(text => text.Value)));
            }
            else
            {
                reader.Read();
            }
        }

        return strings;
    }

    private static string FirstSheet(ZipArchive zip, Budget budget)
    {
        XNamespace main = Sheets, relations = Relations, packaging = "http://schemas.openxmlformats.org/package/2006/relationships";
        using var workbook = Open(zip, "xl/workbook.xml", budget);
        var id = (string?)XDocument.Load(workbook).Root?.Element(main + "sheets")?.Elements(main + "sheet").FirstOrDefault()?.Attribute(relations + "id");
        using var links = Open(zip, "xl/_rels/workbook.xml.rels", budget);
        var target = (string?)XDocument.Load(links).Root?.Elements(packaging + "Relationship").FirstOrDefault(link => (string?)link.Attribute("Id") == id)?.Attribute("Target");
        if (target is null) throw new InvalidDataException("No sheet.");
        return target.StartsWith('/') ? target[1..] : $"xl/{target}";
    }

    private static XmlReader Open(ZipArchive zip, string name, Budget budget)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"{name} is missing.");
        // No document type: it could define entities that expand without end, or point to another address.
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CloseInput = true };
        return XmlReader.Create(new CountedStream(entry.Open(), budget), settings);
    }

    /// <summary>What may still be unpacked, over all parts together. The sizes in the archive are not trusted: they can lie.</summary>
    private sealed class Budget(long bytes)
    {
        private long _left = bytes;

        public void Take(int count)
        {
            _left -= count;
            if (_left < 0) throw new PermanentJobException("The file is too large when unpacked.");
        }
    }

    private sealed class CountedStream(Stream inner, Budget budget) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            budget.Take(read);
            return read;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
