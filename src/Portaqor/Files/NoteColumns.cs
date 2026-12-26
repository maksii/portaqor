using System.Collections.Frozen;

namespace Portaqor.Files;

/// <summary>Columns of notes that file operations use. <c>documentbody</c> is none of them: content goes only in blocks.</summary>
internal static class NoteColumns
{
    public static FrozenSet<string> Reads { get; } =
        ["annotationid", "subject", "notetext", "filename", "mimetype", "filesize", "isdocument", "createdon", "objectid"];

    public static FrozenSet<string> Writes { get; } = ["subject", "notetext", "filename", "mimetype", "isdocument"];
}
