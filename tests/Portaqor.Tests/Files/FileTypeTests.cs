using System.IO.Compression;
using System.Text;
using Portaqor.Files;

namespace Portaqor.Tests.Files;

public sealed class FileTypeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(".pdf", "application/pdf")]
    [InlineData(".jpeg", "image/jpeg")]
    [InlineData(".xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData(".csv", "text/csv")]
    // They run in a browser, so nobody is told what they are.
    [InlineData(".html", "application/octet-stream")]
    [InlineData(".svg", "application/octet-stream")]
    [InlineData(".dwg", "application/octet-stream")]
    [InlineData("", "application/octet-stream")]
    public void The_content_type_follows_from_the_extension(string extension, string expected) => Assert.Equal(expected, FileType.Of(extension).ContentType);

    [Theory]
    [InlineData(".pdf", "%PDF-1.7", true)]
    [InlineData(".pdf", " %PDF-1.7", false)]
    [InlineData(".pdf", "%PDF", false)]
    [InlineData(".pdf", "", false)]
    [InlineData(".png", "\u0089PNG\r\n\u001a\n....", true)]
    [InlineData(".png", "%PDF-1.7", false)]
    [InlineData(".jpg", "\u00ff\u00d8\u00ff\u00e0", true)]
    [InlineData(".webp", "RIFF\u0001\u0002\u0003\u0004WEBPVP8", true)]
    [InlineData(".wav", "RIFF\u0001\u0002\u0003\u0004WEBPVP8", false)]
    [InlineData(".mp4", "\0\0\0\u0018ftypmp42", true)]
    [InlineData(".doc", "\u00d0\u00cf\u0011\u00e0\u00a1\u00b1\u001a\u00e1", true)]
    [InlineData(".doc", "PK\u0003\u0004", false)]
    [InlineData(".txt", "", true)]
    [InlineData(".txt", "MZ is how this text starts", true)]
    [InlineData(".csv", "a;b\r\n1;Größe", true)]
    [InlineData(".csv", "\u00ff\u00fea\0;\0", true)]
    [InlineData(".csv", "a;b\0", false)]
    [InlineData(".csv", "PK\u0003\u0004", false)]
    [InlineData(".txt", "%PDF-1.7", false)]
    [InlineData(".dwg", "AC1027\0\0", true)]
    [InlineData(".dwg", "MZ\u0090\0", false)]
    [InlineData(".dwg", "\u007fELF", false)]
    [InlineData(".dwg", "#!/bin/sh", false)]
    public void The_first_bytes_belong_to_the_type(string extension, string head, bool fits) =>
        Assert.Equal(fits, FileType.Of(extension).Fits(Encoding.Latin1.GetBytes(head)));

    [Fact]
    public void An_open_document_names_its_own_kind()
    {
        var text = Zip(zip => Stored(zip, "mimetype", "application/vnd.oasis.opendocument.text"));

        Assert.True(FileType.Of(".odt").Fits(text));
        Assert.False(FileType.Of(".ods").Fits(text));
    }

    [Theory]
    [InlineData("xl/workbook", true, "[Content_Types].xml", "xl/workbook.xml")]
    [InlineData("xl/workbook", true, "xl/workbook.bin", "docs/readme.txt", "[Content_Types].xml")]
    [InlineData("xl/workbook", false, "xl/workbook.xml")]
    [InlineData("xl/workbook", false, "[Content_Types].xml")]
    [InlineData("xl/workbook", false, "[Content_Types].xml", "word/document.xml")]
    [InlineData("xl/workbook", false, "[Content_Types].xml", "a/xl/workbook.xml")]
    [InlineData("xl/workbook", false, "[Content_Types].xml", "xl/workbook.xml.bak")]
    [InlineData("xl/workbook", false, "[Content_Types].xml", "xl/workbook2.xml")]
    [InlineData("word/document", false, "[Content_Types].xml", "word/document.bin")]
    [InlineData("ppt/presentation", true, "[Content_Types].xml", "ppt/presentation.xml")]
    [InlineData("xl/workbook", false, "[Content_Types].xml.txt", "xl/workbook.xml")]
    [InlineData("word/document", true, "[Content_Types].xml", "word/document.xml")]
    public void An_Office_file_has_the_parts_of_its_kind(string mainPart, bool expected, params string[] names) =>
        Assert.All(Blocks, block => Assert.Equal(expected, IsComplete(mainPart, Zip([.. names]), block)));

    [Fact]
    public void An_Office_directory_may_cross_a_read_boundary_at_any_byte()
    {
        var content = Zip("[Content_Types].xml", "xl/workbook.xml");
        for (var split = 0; split <= content.Length; split++)
        {
            var parts = new OfficeParts("xl/workbook");
            parts.Append(content.AsSpan(0, split));
            parts.Append([]);
            parts.Append(content.AsSpan(split));
            Assert.True(parts.AreComplete());
        }
    }

    [Fact]
    public void Entries_outside_the_declared_ZIP_directory_do_not_count()
    {
        var workbook = Zip("[Content_Types].xml", "xl/workbook.xml");
        // The size in the final directory record now excludes the entries.
        workbook.AsSpan(workbook.Length - 10, 4).Clear();

        Assert.All(Blocks, block => Assert.False(IsComplete("xl/workbook", workbook, block)));
    }

    [Fact]
    public void Parts_of_a_file_inside_the_file_do_not_count()
    {
        var workbook = Zip("[Content_Types].xml", "xl/workbook.xml");
        // Without compression the inner list of parts is found too.
        var archive = Zip(zip => zip.CreateEntry("inner.xlsx", CompressionLevel.NoCompression).Open(), workbook);

        Assert.All(Blocks, block => Assert.True(IsComplete("xl/workbook", workbook, block)));
        Assert.All(Blocks, block => Assert.False(IsComplete("xl/workbook", archive, block)));
    }

    [Fact]
    public void A_cut_or_continued_Office_file_is_refused()
    {
        var workbook = Zip("[Content_Types].xml", "xl/workbook.xml");

        for (var length = 0; length < workbook.Length; length++) Assert.False(IsComplete("xl/workbook", workbook[..length], 7));
        Assert.False(IsComplete("xl/workbook", [.. workbook, 0], 7));
    }

    [Fact]
    public async Task What_is_counted_and_hashed_is_what_the_reader_got()
    {
        var content = Zip([.. Enumerable.Range(0, 200).Select(n => $"xl/{n}.xml"), "[Content_Types].xml", "xl/workbook.xml"]);
        foreach (var block in (int[])[1, 100, CheckedStream.HeadLength, 4096])
        {
            await using var stream = await CheckedStream.StartAsync(new MemoryStream(content), content.Length, FileType.Of(".xlsx"), Token);
            using var copy = new MemoryStream();
            var buffer = new byte[block];
            Assert.Null(stream.Hash);
            while (await stream.ReadAsync(buffer, Token) is > 0 and var count) copy.Write(buffer, 0, count);

            Assert.Equal(content, copy.ToArray());
            Assert.Equal(content.Length, stream.Size);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData(content), stream.Hash);
        }
    }

    [Theory]
    [InlineData(10, 9)]
    [InlineData(100_000, 99_999)]
    public async Task One_byte_too_many_is_refused_and_stays_refused(int size, int limit)
    {
        var content = new byte[size];
        "%PDF-"u8.CopyTo(content);
        await using var stream = await CheckedStream.StartAsync(new MemoryStream(content), limit, FileType.Of(".pdf"), Token);

        var refusal = await Assert.ThrowsAsync<PortaqorException>(() => stream.CopyToAsync(Stream.Null, Token));
        Assert.Equal(ErrorCode.TooLarge, refusal.Code);
        // A store that tries again after an error must not get the rest as if it were the file.
        Assert.Same(refusal, await Assert.ThrowsAsync<PortaqorException>(() => stream.CopyToAsync(Stream.Null, Token)));
        Assert.Same(refusal, Assert.Throws<PortaqorException>(stream.ThrowIfFailed));
        Assert.Null(stream.Hash);
    }

    [Fact]
    public async Task Reading_without_await_says_what_to_do_instead()
    {
        await using var stream = await CheckedStream.StartAsync(new MemoryStream("a"u8.ToArray()), 10, FileType.Of(".txt"), Token);

        var refusal = Assert.Throws<NotSupportedException>(() => stream.Read(new byte[1], 0, 1));
        Assert.Contains("CopyToAsync", refusal.Message, StringComparison.Ordinal);
    }

    private static readonly int[] Blocks = [1, 2, 3, 45, 46, 47, 64, 65, 1000, 1_000_000];

    private static bool IsComplete(string mainPart, byte[] content, int block)
    {
        var parts = new OfficeParts(mainPart);
        foreach (var piece in content.Chunk(block)) parts.Append(piece);
        return parts.AreComplete();
    }

    private static byte[] Zip(params string[] names) => Zip(zip =>
    {
        foreach (var name in names)
        {
            using var part = zip.CreateEntry(name).Open();
            part.Write(Encoding.UTF8.GetBytes($"<part name='{name}'/>"));
        }
    });

    private static byte[] Zip(Func<ZipArchive, Stream> open, byte[] content) => Zip(zip =>
    {
        using var part = open(zip);
        part.Write(content);
    });

    private static byte[] Zip(Action<ZipArchive> fill)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true)) fill(zip);
        return stream.ToArray();
    }

    private static void Stored(ZipArchive zip, string name, string content)
    {
        using var part = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
        part.Write(Encoding.ASCII.GetBytes(content));
    }
}
