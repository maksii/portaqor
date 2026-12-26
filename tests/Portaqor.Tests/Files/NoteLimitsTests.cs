using Portaqor.Files;

namespace Portaqor.Tests.Files;

public sealed class NoteLimitsTests
{
    [Theory]
    [InlineData(5_242_880, 3_932_160)]
    [InlineData(131_072_000, 98_304_000)]
    [InlineData(int.MaxValue, 98_304_000)]
    [InlineData(null, 3_932_160)]
    [InlineData(7, 3)]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    public void The_text_form_of_the_largest_file_just_fits(int? setting, long expected)
    {
        var limits = Limits(setting);

        Assert.Equal(expected, limits.MaxBytes);
        if (setting is > 0 and <= 131_072_000)
        {
            Assert.True(Length(expected) <= setting);
            Assert.True(Length(expected + 1) > setting);
        }

        static long Length(long bytes) => (bytes + 2) / 3 * 4;
    }

    [Theory]
    [InlineData(".js", false)]
    [InlineData(".JS", false)]
    [InlineData(".vbs", false)]
    [InlineData(".jsx", true)]
    [InlineData("", true)]
    [InlineData(".pdf", true)]
    public void Blocked_extensions_are_compared_without_case_and_dot(string extension, bool isAllowed) =>
        Assert.Equal(isAllowed, Limits(1, " js ;.vbs;;").Problem(extension) is null);

    [Fact]
    public void Types_can_be_blocked_or_allowed()
    {
        Assert.NotNull(Limits(1, blocked: "Application/PDF").Problem(".pdf"));
        Assert.NotNull(Limits(1, allowed: "image/png").Problem(".pdf"));
        Assert.Null(Limits(1, allowed: "image/png;application/pdf").Problem(".pdf"));
        // Whoever blocks unknown types blocks what Portaqor does not know either.
        Assert.NotNull(Limits(1, blocked: "application/octet-stream").Problem(".dwg"));
    }

    private static NoteLimits Limits(int? size, string? extensions = null, string? blocked = null, string? allowed = null) => NoteLimits.From(new Row("organization", Guid.NewGuid(), new Dictionary<string, object?>
    {
        ["maxuploadfilesize"] = size, ["blockedattachments"] = extensions, ["blockedmimetypes"] = blocked, ["allowedmimetypes"] = allowed,
    }));
}
