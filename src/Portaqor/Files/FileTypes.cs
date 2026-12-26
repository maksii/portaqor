using System.Collections.Frozen;

namespace Portaqor.Files;

/// <summary>What Portaqor knows about a kind of file.</summary>
/// <param name="ContentType">What Dataverse and browsers are told. The type that a browser sends is never used.</param>
/// <param name="Signatures">
/// First bytes, one of which must match. One character for each byte, and <c>?</c> stands for any. Empty for text and for unknown types.
/// </param>
/// <param name="MainPart">For Office documents: how the name of the main part inside the ZIP file starts.</param>
internal sealed record FileType(string ContentType, string[] Signatures, string? MainPart = null)
{
    /// <summary>A file that the table does not know. The consumer has accepted its extension, so only programs are refused.</summary>
    private static readonly FileType Unknown = new("application/octet-stream", []);

    private static readonly string[] Programs = ["MZ", "\u007fELF", "\u00fe\u00ed\u00fa\u00ce", "\u00fe\u00ed\u00fa\u00cf", "\u00ce\u00fa\u00ed\u00fe", "\u00cf\u00fa\u00ed\u00fe", "\u00ca\u00fe\u00ba\u00be", "#!"];

    private static readonly FrozenDictionary<string, FileType> Known = Table().ToFrozenDictionary(StringComparer.Ordinal);

    // A text may start with two or three letters that are also a signature, but not with these.
    private static readonly string[] NoText = [.. Known.Values.SelectMany(type => type.Signatures).Where(signature => signature.Count(letter => letter != '?') > 3)];

    private bool IsText => this != Unknown && Signatures.Length == 0;

    /// <param name="extension">Lower case, with the dot.</param>
    public static FileType Of(string extension) => Known.GetValueOrDefault(extension, Unknown);

    /// <summary>Whether a file of this type can begin like this.</summary>
    /// <param name="head">The first <see cref="CheckedStream.HeadLength"/> bytes, or the whole file when it is shorter.</param>
    public bool Fits(ReadOnlySpan<byte> head)
    {
        if (Signatures.Length > 0) return StartsWithOne(head, Signatures);
        if (!IsText) return !StartsWithOne(head, Programs);
        // UTF-16 and UTF-32 have zeros. Every other text with one is no text.
        return !StartsWithOne(head, NoText) && (StartsWithOne(head, ["\u00ff\u00fe", "\u00fe\u00ff", "\0\0\u00fe\u00ff"]) || !head.Contains((byte)0));
    }

    private static bool StartsWithOne(ReadOnlySpan<byte> head, string[] signatures)
    {
        foreach (var signature in signatures)
        {
            if (StartsWith(head, signature)) return true;
        }

        return false;
    }

    private static bool StartsWith(ReadOnlySpan<byte> head, string signature)
    {
        if (head.Length < signature.Length) return false;
        for (var index = 0; index < signature.Length; index++)
        {
            if (signature[index] != '?' && signature[index] != head[index]) return false;
        }

        return true;
    }

    // HTML and SVG are left out on purpose: they run in a browser, so they are only bytes here.
    private static Dictionary<string, FileType> Table()
    {
        const string zip = "PK\u0003\u0004", ole = "\u00d0\u00cf\u0011\u00e0\u00a1\u00b1\u001a\u00e1", office = "application/vnd.openxmlformats-officedocument.";
        const string odf = "application/vnd.oasis.opendocument.", heif = "????ftyp";
        var types = new Dictionary<string, FileType>(StringComparer.Ordinal);
        Add("application/pdf", ["%PDF-"], ".pdf");
        Add("image/png", ["\u0089PNG\r\n\u001a\n"], ".png");
        Add("image/jpeg", ["\u00ff\u00d8\u00ff"], ".jpg", ".jpeg");
        Add("image/gif", ["GIF87a", "GIF89a"], ".gif");
        Add("image/bmp", ["BM"], ".bmp");
        Add("image/tiff", ["II*\0", "MM\0*"], ".tif", ".tiff");
        Add("image/webp", ["RIFF????WEBP"], ".webp");
        Add("image/heic", [heif + "heic", heif + "heix", heif + "hevc", heif + "mif1", heif + "msf1"], ".heic", ".heif");
        Add("image/avif", [heif + "avif", heif + "mif1"], ".avif");
        Add("application/zip", [zip, "PK\u0005\u0006"], ".zip");
        Add("application/x-7z-compressed", ["7z\u00bc\u00af\u0027\u001c"], ".7z");
        Add("application/gzip", ["\u001f\u008b\u0008"], ".gz");
        Office(office + "spreadsheetml.sheet", "xl/workbook", ".xlsx");
        Office(office + "wordprocessingml.document", "word/document", ".docx");
        Office(office + "presentationml.presentation", "ppt/presentation", ".pptx");
        Office("application/vnd.ms-excel.sheet.macroEnabled.12", "xl/workbook", ".xlsm");
        Office("application/vnd.ms-excel.sheet.binary.macroEnabled.12", "xl/workbook", ".xlsb");
        Office("application/vnd.ms-word.document.macroEnabled.12", "word/document", ".docm");
        Office("application/vnd.ms-powerpoint.presentation.macroEnabled.12", "ppt/presentation", ".pptm");
        Add("application/vnd.ms-excel", [ole], ".xls");
        Add("application/msword", [ole], ".doc");
        Add("application/vnd.ms-powerpoint", [ole], ".ppt");
        Add("application/vnd.ms-outlook", [ole], ".msg");
        foreach (var (extension, kind) in new[] { (".odt", "text"), (".ods", "spreadsheet"), (".odp", "presentation") })
            Add(odf + kind, [zip + new string('?', 26) + "mimetype" + odf + kind], extension);
        Add("application/rtf", ["{\\rtf"], ".rtf");
        Add("audio/mpeg", ["ID3", "\u00ff\u00fb", "\u00ff\u00f3", "\u00ff\u00f2"], ".mp3");
        Add("audio/wav", ["RIFF????WAVE"], ".wav");
        Add("audio/mp4", [heif], ".m4a");
        Add("video/mp4", [heif], ".mp4");
        Add("video/quicktime", [heif, "????moov", "????mdat", "????wide", "????free"], ".mov");
        Add("video/webm", ["\u001a\u0045\u00df\u00a3"], ".webm");
        Add("text/plain", [], ".txt", ".log", ".md");
        Add("text/csv", [], ".csv");
        Add("application/json", [], ".json");
        Add("application/xml", [], ".xml");
        Add("message/rfc822", [], ".eml");
        Add("text/calendar", [], ".ics");
        Add("text/vcard", [], ".vcf");
        return types;

        void Add(string contentType, string[] signatures, params string[] extensions)
        {
            foreach (var extension in extensions) types.Add(extension, new FileType(contentType, signatures));
        }

        void Office(string contentType, string mainPart, string extension) => types.Add(extension, new FileType(contentType, [zip], mainPart));
    }
}
