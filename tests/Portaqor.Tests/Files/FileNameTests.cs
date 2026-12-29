using Portaqor.Files;
using Portaqor.TestKit;

namespace Portaqor.Tests.Files;

public sealed class FileNameTests
{
    [Theory]
    [InlineData("Plan.pdf", "Plan.pdf")]
    [InlineData("Plan (1) Größe 写.pdf", "Plan (1) Größe 写.pdf")]
    [InlineData("/etc/passwd.txt", "passwd.txt")]
    [InlineData(@"C:\Users\someone\Plan.pdf", "Plan.pdf")]
    [InlineData(@"..\..\a/b\Plan.pdf", "Plan.pdf")]
    [InlineData("Plan.pdf. . .", "Plan.pdf")]
    [InlineData("  Plan.pdf", "Plan.pdf")]
    [InlineData("a\r\nContent-Type: text/html\r\n\r\n.pdf", "html.pdf")]
    [InlineData("a\0b\u0007\u001b.pdf", "ab.pdf")]
    // Shown as "Planfdp.exe" the wrong way round.
    [InlineData("Plan\u202Efdp.exe", "Planfdp.exe")]
    [InlineData("a\u200B\u2028\u2029\uFEFFb.pdf", "ab.pdf")]
    [InlineData("a<b>c:d\"e|f?g*h.pdf", "abcdefgh.pdf")]
    [InlineData("CON.pdf", "_CON.pdf")]
    [InlineData("com1.tar.gz", "_com1.tar.gz")]
    [InlineData("nul", "_nul")]
    [InlineData("LPT9 .txt", "_LPT9 .txt")]
    [InlineData("LPT¹.txt", "_LPT¹.txt")]
    [InlineData("com² .txt", "_com² .txt")]
    [InlineData("COM³", "_COM³")]
    [InlineData("console.pdf", "console.pdf")]
    [InlineData(".pdf", ".pdf")]
    [InlineData("smile\U0001F600.pdf", "smile\U0001F600.pdf")]
    public void A_name_is_made_harmless(string name, string expected) => Assert.Equal(expected, FileNames.Clean(name));

    [Fact]
    public void A_safe_name_can_be_used_as_it_is()
    {
        const string Name = "yearly-report (final).XML";
        Assert.Same(Name, FileNames.Clean(Name));
        Assert.Equal(Name, FileNames.Clean(new string('f', 100_000) + "/" + Name));
    }

    [Fact]
    public void Half_a_character_is_replaced() => Assert.Equal("half\uFFFD.pdf", FileNames.Clean("half\uD83D.pdf"));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    [InlineData("folder/")]
    [InlineData("\u202E\u200B")]
    public void Nothing_is_left_of_some_names(string name) => Assert.Null(FileNames.Clean(name));

    [Theory]
    [InlineData(300, "a", ".pdf", 200)]
    [InlineData(300, "a", "", 200)]
    // Two UTF-16 units each: a cut in the middle of one would leave half a character.
    [InlineData(150, "\U0001F600", ".pdf", 200)]
    [InlineData(150, "\U0001F600", ".pdfx", 199)]
    public void A_long_name_keeps_its_extension(int count, string letter, string extension, int expected)
    {
        var name = FileNames.Clean(string.Concat(Enumerable.Repeat(letter, count)) + extension)!;

        Assert.Equal(expected, name.Length);
        Assert.EndsWith(letter + extension, name, StringComparison.Ordinal);
        Assert.DoesNotContain(name.EnumerateRunes(), rune => rune == System.Text.Rune.ReplacementChar);
    }

    [Theory]
    [InlineData(".pdf")]
    [InlineData(".exe")]
    public void Shortening_a_name_cannot_expose_an_earlier_extension(string earlier)
    {
        var name = new string('a', 200 - earlier.Length) + earlier + "." + new string('z', 40);

        Assert.EndsWith("." + new string('z', 40), FileNames.Clean(name), StringComparison.Ordinal);
    }

    [Fact]
    public void Shortening_a_name_cannot_create_a_device_name()
    {
        var name = "CON" + new string(' ', 200) + "fidential.pdf";

        Assert.StartsWith("_CON", FileNames.Clean(name), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a.js", ".js")]
    [InlineData("a.pdf.js", ".js")]
    [InlineData("a.js. ", ".js")]
    [InlineData("a.JS", ".js")]
    [InlineData("a.js\u200B", ".js")]
    [InlineData("a.js::$DATA", ".js$data")]
    [InlineData("a.", "")]
    [InlineData("a", "")]
    public void The_last_extension_of_the_clean_name_counts(string name, string expected) => Assert.Equal(expected, FileNames.Extension(FileNames.Clean(name)!));
}
