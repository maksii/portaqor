using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Portaqor.Storage;

/// <summary>One file of the folder <c>Migrations</c>. Lines at its top tell <c>upgrade</c> how to run it.</summary>
/// <param name="Version">Number at the start of the file name.</param>
/// <param name="Name">File name.</param>
/// <param name="Text">Sent to PostgreSQL as it is.</param>
/// <param name="Checksum">SHA-256 of the text.</param>
/// <param name="CompatibleFrom">Oldest version whose service still runs on this schema.</param>
/// <param name="InTransaction">False for <c>CREATE INDEX CONCURRENTLY</c>.</param>
internal sealed record Migration(int Version, string Name, string Text, byte[] Checksum, int CompatibleFrom, bool InTransaction)
{
    private const string Folder = "Portaqor.Storage.Migrations.";
    private const string CompatibleFromLine = "-- portaqor: compatible from ";
    private const string NoTransactionLine = "-- portaqor: no transaction";

    // Load on demand so a missing resource reaches the caller directly without a type initializer error.
    private static readonly Lazy<IReadOnlyList<Migration>> Embedded = new(() => Read(
        from name in Assembly.GetExecutingAssembly().GetManifestResourceNames()
        where name.StartsWith(Folder, StringComparison.Ordinal)
        select (name[Folder.Length..], ReadResource(name))));

    /// <summary>All files of this build, in their order.</summary>
    public static IReadOnlyList<Migration> All => Embedded.Value;

    /// <summary>The schema that this build was made for.</summary>
    public static int Newest => All[^1].Version;

    public static IReadOnlyList<Migration> Read(IEnumerable<(string Name, string Text)> files)
    {
        var migrations = new List<Migration>();
        var compatibleFrom = 1;
        foreach (var (name, original) in files.OrderBy(file => file.Name, StringComparer.Ordinal))
        {
            // The same file has the same checksum wherever it was checked out and built.
            var text = original.ReplaceLineEndings("\n");
            var version = int.Parse(name.AsSpan(0, name.IndexOf('_', StringComparison.Ordinal)), NumberStyles.None, CultureInfo.InvariantCulture);
            var header = text.Split('\n').TakeWhile(line => line.StartsWith("--", StringComparison.Ordinal)).ToList();
            if (header.Find(line => line.StartsWith(CompatibleFromLine, StringComparison.Ordinal)) is { } line)
                compatibleFrom = int.Parse(line.AsSpan(CompatibleFromLine.Length), NumberStyles.None, CultureInfo.InvariantCulture);
            migrations.Add(new Migration(version, name, text, SHA256.HashData(Encoding.UTF8.GetBytes(text)), compatibleFrom, !header.Contains(NoTransactionLine)));
        }

        RequireFiles(migrations);
        return migrations;
    }

    internal static void RequireFiles(IReadOnlyList<Migration> migrations)
    {
        if (migrations.Count == 0)
            throw new InvalidOperationException($"No embedded migration resources named '{Folder}*.sql' were found. Rebuild or replace the Portaqor package.");
    }

    private static string ReadResource(string name)
    {
        using var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
