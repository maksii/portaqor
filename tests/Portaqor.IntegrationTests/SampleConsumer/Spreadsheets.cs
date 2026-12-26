using System.IO.Compression;
using System.Security;
using System.Text;

namespace Portaqor.IntegrationTests.SampleConsumer;

/// <summary>Small .xlsx files as Excel makes them, and one that unpacks to much more than it weighs.</summary>
internal static class Spreadsheets
{
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    /// <summary>One sheet with a number in A and a total in B. Every other number is in the shared texts, the rest in the cell itself.</summary>
    public static byte[] Orders(params (string Number, decimal Total)[] orders)
    {
        var shared = new StringBuilder();
        var rows = new StringBuilder();
        var sharedCount = 0;
        for (var index = 0; index < orders.Length; index++)
        {
            var (number, total) = orders[index];
            var row = index + 1;
            string cell;
            if (index % 2 == 0)
            {
                shared.Append(FormattableString.Invariant($"<si><t>{SecurityElement.Escape(number)}</t></si>"));
                cell = $"<c r=\"A{row}\" t=\"s\"><v>{sharedCount++}</v></c>";
            }
            else
            {
                cell = $"<c r=\"A{row}\" t=\"inlineStr\"><is><t>{SecurityElement.Escape(number)}</t></is></c>";
            }

            rows.Append(FormattableString.Invariant($"<row r=\"{row}\">{cell}<c r=\"B{row}\"><v>{total}</v></c></row>"));
        }

        return Zip(
            ("xl/sharedStrings.xml", $"<sst xmlns=\"{Main}\">{shared}</sst>"),
            ("xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"{Main}\"><sheetData>{rows}</sheetData></worksheet>"));
    }

    /// <summary>A sheet of white space that unpacks to this many mebibytes, a thousand times its weight.</summary>
    public static byte[] Bomb(int mebibytes)
    {
        var chunk = new byte[1024 * 1024];
        chunk.AsSpan().Fill((byte)' ');
        return Zip(("xl/worksheets/sheet1.xml", stream =>
        {
            stream.Write(Encoding.UTF8.GetBytes($"<worksheet xmlns=\"{Main}\"><sheetData>"));
            for (var written = 0; written < mebibytes; written++) stream.Write(chunk);
            stream.Write("</sheetData></worksheet>"u8);
        }));
    }

    private static byte[] Zip(params (string Name, string Content)[] parts) =>
        Zip([.. parts.Select(part => (part.Name, (Action<Stream>)(stream => stream.Write(Encoding.UTF8.GetBytes(part.Content)))))]);

    private static byte[] Zip(params (string Name, Action<Stream> Write)[] parts)
    {
        (string Name, Action<Stream> Write)[] all =
        [
            ("[Content_Types].xml", stream => stream.Write("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>"u8)),
            ("xl/workbook.xml", stream => stream.Write(Encoding.UTF8.GetBytes(
                $"<workbook xmlns=\"{Main}\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Orders\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"))),
            ("xl/_rels/workbook.xml.rels", stream => stream.Write(
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Target=\"worksheets/sheet1.xml\"/></Relationships>"u8)),
            .. parts,
        ];

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, write) in all)
            {
                using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                write(stream);
            }
        }

        return buffer.ToArray();
    }
}
