using System.IO.Compression;

namespace Portaqor.IntegrationTests.Files;

/// <summary>ZIP files with entries of these names.</summary>
internal static class TestZip
{
    public static byte[] Create(params string[] names)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in names)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write("<content/>"u8);
            }
        }

        return stream.ToArray();
    }
}
