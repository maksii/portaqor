using System.Collections.Frozen;

namespace Portaqor.Files;

/// <summary>What the settings of a Dataverse environment say about files of notes.</summary>
internal sealed record NoteLimits
{
    private const int DefaultLimit = 5_242_880;
    private const int LargestLimit = 131_072_000;

    /// <summary>
    /// The largest file. The setting counts the Base64 text, which has four letters for three bytes, so 5 MB allow a file of 3.75 MB.
    /// </summary>
    public required long MaxBytes { get; init; }

    /// <summary>With the dot. Case does not matter.</summary>
    public required FrozenSet<string> BlockedExtensions { get; init; }

    public required FrozenSet<string> BlockedTypes { get; init; }

    /// <summary>Empty: every type that is not blocked.</summary>
    public required FrozenSet<string> AllowedTypes { get; init; }

    /// <param name="organization">The one row of <c>organization</c>.</param>
    public static NoteLimits From(Row organization)
    {
        var limit = Math.Clamp(organization.Get<int?>("maxuploadfilesize") ?? DefaultLimit, 0, LargestLimit);
        return new NoteLimits
        {
            MaxBytes = limit / 4 * 3L,
            BlockedExtensions = List("blockedattachments").Select(extension => "." + extension.TrimStart('.')).ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            BlockedTypes = List("blockedmimetypes").ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            AllowedTypes = List("allowedmimetypes").ToFrozenSet(StringComparer.OrdinalIgnoreCase),
        };

        string[] List(string column) => (organization.Get<string>(column) ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Why Dataverse would refuse a file with this extension, or null.</summary>
    public string? Problem(string extension)
    {
        if (BlockedExtensions.Contains(extension)) return $"the environment blocks files with the extension '{extension}'.";
        var type = FileType.Of(extension).ContentType;
        return BlockedTypes.Contains(type) || (AllowedTypes.Count > 0 && !AllowedTypes.Contains(type)) ? $"the environment does not allow the type '{type}' of '{extension}'." : null;
    }
}
