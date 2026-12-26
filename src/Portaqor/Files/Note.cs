using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Portaqor.Calls;

namespace Portaqor.Files;

/// <summary>
/// One note with a file, as the originator of a call may see it. Queries only narrow, and this decides, because Dataverse ignores case.
/// </summary>
internal sealed partial class Note
{
    private const string Private = "*PRIVATE*";

    // A longer subject may have been cut in the middle of the tag. The column holds 500 characters.
    private const int CutLength = 500;
    private const int MaxAuthorLength = 100;

    private Note(Row row, bool isMine)
    {
        Id = row.Id;
        StoredName = row.Get<string>("filename") ?? "";
        Size = row.Get<int?>("filesize") ?? 0;
        CreatedOn = row.Get<DateTimeOffset?>("createdon") ?? default;
        IsMine = isMine;
    }

    public Guid Id { get; }

    public long Size { get; }

    public DateTimeOffset CreatedOn { get; }

    /// <summary>The originator uploaded it, here or on the portal, so he may replace and delete it.</summary>
    public bool IsMine { get; }

    /// <summary>The portal keeps the file in Azure Blob Storage, and this note only says where.</summary>
    public bool IsPlaceholder => IsPlaceholderName(StoredName);

    private string StoredName { get; }

    /// <summary>What a page learns. Staff can give a file any name, so it is cleaned too.</summary>
    public FileInfo Info => ToInfo(Id, FileNames.Clean(StoredName) ?? "file", Size, CreatedOn, IsMine);

    /// <summary>A name that makes the portal read a blob, whose address is then in the content.</summary>
    public static bool IsPlaceholderName(string name) => name.TrimEnd(' ', '.').EndsWith(".azure.txt", StringComparison.OrdinalIgnoreCase);

    /// <summary>The content type is that of our own table, never the stored one.</summary>
    public static FileInfo ToInfo(Guid id, string name, long size, DateTimeOffset createdOn, bool isMine) =>
        new(id, name, FileType.Of(FileNames.Extension(name)).ContentType, size, createdOn, isMine);

    /// <summary>Whether this is a file of the record that the originator may know about.</summary>
    /// <param name="row">With <see cref="NoteColumns.Reads"/>.</param>
    /// <param name="record">The record that was checked.</param>
    /// <param name="marker">The one of the site.</param>
    /// <param name="call">Whose originator looks.</param>
    /// <param name="note">The note.</param>
    public static bool TryRead(Row row, RowReference record, string marker, CallState call, [NotNullWhen(true)] out Note? note)
    {
        note = null;
        if (row.Get<RowReference?>("objectid") != record || row.Get<bool?>("isdocument") is not true) return false;
        if (row.Get<string>("notetext")?.StartsWith(marker, StringComparison.Ordinal) is not true) return false;
        var subject = row.Get<string>("subject") ?? "";
        var isMine = Creator(subject) is { } creator && creator == call.Originator.ContactId;
        if (subject.Contains(Private, StringComparison.OrdinalIgnoreCase) && !isMine) return false;
        note = new Note(row, isMine);
        return true;
    }

    /// <summary>The subject of a new note, as the portal writes it.</summary>
    /// <param name="call">Its originator is the creator.</param>
    /// <param name="author">
    /// Name of the contact, who can choose it. Without the characters of a tag, and so short that nothing behind it is cut off.
    /// </param>
    /// <param name="now">Time of the upload.</param>
    public static string Subject(CallState call, string author, DateTimeOffset now)
    {
        var name = new string([.. author.Where(letter => !char.IsControl(letter) && !"[]*<>".Contains(letter))]).Trim();
        if (name.Length > MaxAuthorLength) name = name[..(char.IsHighSurrogate(name[MaxAuthorLength - 1]) ? MaxAuthorLength - 1 : MaxAuthorLength)];
        var tag = call.Originator.ContactId is { } contact ? $" [contact:{contact:D}]" : "";
        return string.Create(CultureInfo.InvariantCulture, $"Note created on {now.UtcDateTime:M/d/yyyy h:mm:ss tt} by {name}{tag}");
    }

    private static Guid? Creator(string subject) =>
        subject.Length < CutLength && Tag().Match(subject) is { Success: true } match && Guid.TryParseExact(match.Groups[1].ValueSpan, "D", out var creator) ? creator : null;

    // Only at the very end: everything before it is text that somebody chose. "\z" and not "$", which also fits before a line break.
    [GeneratedRegex(@"\[contact:([0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})\](?:[ ]?\*PRIVATE\*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();
}
