namespace Portaqor.Configuration;

/// <summary>A setting that had another name in the version before.</summary>
/// <param name="Section">The section with both names, such as <c>Portaqor:Sites:*</c>, where <c>*</c> stands for one name.</param>
/// <param name="Old">The name in that section that was used before.</param>
/// <param name="New">The name that is used now.</param>
internal sealed record RenamedSetting(string Section, string Old, string New)
{
    /// <summary>
    /// The promise is one more version with the old name, so an entry is added with the rename and removed with the release after it. Nothing has
    /// been renamed so far.
    /// </summary>
    public static IReadOnlyList<RenamedSetting> All { get; } = [];

    public bool IsIn(string path)
    {
        var (mine, theirs) = (Section.Split(':'), path.Split(':'));
        return mine.Length == theirs.Length && mine.Zip(theirs).All(pair => pair.First == "*" || pair.First.Equals(pair.Second, StringComparison.OrdinalIgnoreCase));
    }
}
