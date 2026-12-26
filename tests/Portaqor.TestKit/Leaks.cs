using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Portaqor.TestKit;

/// <summary>What no log, trace, table or output of a test run may hold: tokens, secrets and names, also encoded.</summary>
public static partial class Leaks
{
    /// <summary>Secrets that the tests invent and give to the product or to the systems around it.</summary>
    public static IReadOnlyList<string> Secrets { get; } =
    [
        "invented-webhook-key-for-tests-only", "invented-erp-key", "invented-secret-for-tests-only-32", "invented-staff-secret", "invented-admin-secret",
        "marked-secret-7f3a9c", "MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw",
    ];

    /// <summary>Surnames and addresses of the invented people, and columns of their contacts that no page or log ever needs.</summary>
    public static IReadOnlyList<string> People { get; } =
        ["Lindqvist", "Okafor", "Marchetti", "@example.test", "INVENTED-HASH-NEVER-RETURN", "invented-stamp-", "marked.person@example.com"];

    /// <summary>
    /// What the text holds: each mark that is in it as it is, URL encoded, as Base64 or as hexadecimal digits, and <c>a token</c> for anything that has
    /// the form of one. Marks of less than six characters are too short to mean anything.
    /// </summary>
    public static IReadOnlyList<string> In(string text, IEnumerable<string> marks)
    {
        List<string> found = [.. marks.Where(mark => mark.Length >= 6).Distinct(StringComparer.Ordinal).Where(mark => FormsOf(mark).Any(form => text.Contains(form, StringComparison.Ordinal)))];
        if (TokenForm().IsMatch(text)) found.Add("a token");
        return found;
    }

    /// <summary>Throws with what <see cref="In"/> finds.</summary>
    /// <param name="place">Where the text comes from, such as <c>log</c>.</param>
    /// <param name="text">All that was written there.</param>
    /// <param name="marks">What must not be in it, besides tokens.</param>
    public static void AssertNone(string place, string text, IEnumerable<string> marks)
    {
        var found = In(text, marks);
        if (found.Count > 0) Assert.Fail($"The {place} contains {string.Join(" and ", found)}.");
    }

    private static IEnumerable<string> FormsOf(string mark)
    {
        var bytes = Encoding.UTF8.GetBytes(mark);
        var base64 = Convert.ToBase64String(bytes);
        return [mark, Uri.EscapeDataString(mark), base64, base64.TrimEnd('=').Replace('+', '-').Replace('/', '_'), Convert.ToHexString(bytes), Convert.ToHexStringLower(bytes)];
    }

    // A signed token, and the form that the fake Dataverse gives to applications.
    [GeneratedRegex(@"eyJ[\w-]{10,}\.[\w-]{10,}|\bfake\.[0-9a-f]{32}\b")]
    private static partial Regex TokenForm();
}
