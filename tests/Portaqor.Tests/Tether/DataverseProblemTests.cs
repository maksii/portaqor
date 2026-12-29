using System.Net;
using System.Text.Json;
using Portaqor.Tether;
using Portaqor.TestKit;
using Request = Portaqor.Tether.DataverseRequest;

namespace Portaqor.Tests.Tether;

/// <summary>What each answer of Dataverse means.</summary>
public sealed class DataverseProblemTests
{
    private const string Html = "";

    private static DataverseProblem? Read(int status, string? number, string text = "text", string form = "{\"error\":{\"code\":\"NUMBER\",\"message\":\"TEXT\"}}")
    {
        if (string.IsNullOrEmpty(number)) return DataverseProblem.Read((HttpStatusCode)status, null);
        using var json = JsonDocument.Parse(form.Replace("NUMBER", number, StringComparison.Ordinal).Replace("TEXT", text, StringComparison.Ordinal));
        return DataverseProblem.Read((HttpStatusCode)status, json.RootElement);
    }

    [Theory]
    // Refused, so nothing was done and a repetition does not help.
    [InlineData(404, "0x80040217", "Denied", true, false)]
    [InlineData(404, "0x80060891", "Denied", true, false)]
    [InlineData(403, "0x80040220", "Denied", true, false)]
    [InlineData(403, "0x80048306", "Denied", true, false)]
    [InlineData(403, Html, "Denied", true, false)]
    [InlineData(412, "0x80060882", "Conflict", true, false)]
    [InlineData(412, "0x80040237", "Conflict", true, false)]
    [InlineData(412, "0x80060892", "Conflict", true, false)]
    [InlineData(400, "0x80073002", "Conflict", true, false)]
    [InlineData(500, "0x80040333", "Conflict", true, false)]
    [InlineData(400, "0x80048d19", "Failed", true, false)]
    [InlineData(400, "0x80044a02", "Failed", true, false)]
    [InlineData(405, "0x8004023b", "Failed", true, false)]
    // The query is wrong, although it looks like an outage.
    [InlineData(500, "0x80044150", "Failed", true, false)]
    // Refused because of the load.
    [InlineData(429, "0x80072322", "Unavailable", true, true)]
    [InlineData(429, Html, "Unavailable", false, true)]
    [InlineData(400, "0x80048544", "Unavailable", true, true)]
    [InlineData(503, "0x80044151", "Unavailable", true, true)]
    // Nobody knows whether it was done.
    [InlineData(503, Html, "Unavailable", false, true)]
    [InlineData(502, Html, "Unavailable", false, true)]
    [InlineData(504, Html, "Unavailable", false, true)]
    [InlineData(408, Html, "Unavailable", false, true)]
    [InlineData(500, "0x80071154", "Unavailable", false, true)]
    [InlineData(500, "0x80040216", "Unavailable", false, false)]
    [InlineData(500, Html, "Unavailable", false, false)]
    [InlineData(501, "0x8006088a", "Failed", false, false)]
    [InlineData(302, Html, "Failed", false, false)]
    public void Each_answer_has_one_meaning(int status, string number, string code, bool nothingDone, bool isPassing)
    {
        var problem = Read(status, number)!;

        Assert.Equal((code, nothingDone, isPassing), (problem.Code.ToString(), problem.NothingDone, problem.IsPassing));
    }

    [Theory]
    [InlineData(400, "0x80040265", ErrorCode.Invalid, true)]
    [InlineData(409, "0x80048d08", ErrorCode.Invalid, true)]
    [InlineData(412, "0x80048d09", ErrorCode.Invalid, true)]
    [InlineData(400, "0x80048d0b", ErrorCode.Invalid, true)]
    [InlineData(403, "0x80048d06", ErrorCode.Denied, true)]
    [InlineData(404, "0x80048d02", ErrorCode.Denied, true)]
    // A plug-in that crashed, or reports a fault of its own, refuses nothing.
    [InlineData(400, "0x80040224", ErrorCode.Failed, false)]
    // With the status 500 it is still the business logic that stopped the request, and no outage.
    [InlineData(500, "0x80040265", ErrorCode.Invalid, true)]
    [InlineData(500, "0x80048d0a", ErrorCode.Invalid, true)]
    [InlineData(500, "0x80040224", ErrorCode.Invalid, true)]
    [InlineData(503, "0x80048d03", ErrorCode.Unavailable, false)]
    public void A_refusal_by_a_plugin_has_its_own_outcome_and_keeps_what_it_said_for_the_handler(int status, string number, ErrorCode code, bool keeps)
    {
        var request = Request.Patch("contacts(1)", "contact", default, "*") with { Effect = "update of a row" };

        var problem = Read(status, number, "Closed contacts stay as they are." + new string('x', 600))!;
        var exception = problem.ToException(request, mayBeDone: false);

        Assert.Equal(code, exception.Code);
        Assert.Equal(code is ErrorCode.Unavailable, problem.IsPassing);
        Assert.DoesNotContain("Closed contacts", exception.ToString(), StringComparison.Ordinal);
        Assert.Equal(keeps, exception.PlugInMessage?.Contains("Closed contacts stay as they are.", StringComparison.Ordinal) is true);
        Assert.Equal(keeps, exception.Message.Contains("detailed logging", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("0x80044A02", "0x80044a02")]
    [InlineData("-2147220975", "-2147220975")]
    [InlineData("0x80044a02 private", null)]
    [InlineData("private", null)]
    public void Only_error_numbers_reach_diagnostics(string code, string? expected)
    {
        var problem = Read(400, code)!;
        Assert.Equal(expected, problem.DiagnosticNumber);
        Assert.DoesNotContain("private", problem.ToException(Request.Get("accounts", "account"), false).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Numbers_are_read_in_every_form()
    {
        Assert.Equal("0x80044a02", Read(400, "0x80044A02")!.ErrorNumber);
        Assert.Equal(ErrorCode.Denied, Read(404, "0x80040217", form: "{\"_error\":{\"Code\":\"NUMBER\",\"Description\":\"TEXT\"}}")!.Code);
        foreach (var form in (string[])["[]", "{}", "{\"error\":5}", "{\"error\":{\"code\":5}}", "{\"error\":{}}", "null"]) Assert.Null(Read(400, "x", form: form)!.ErrorNumber);
        Assert.Null(Read(200, null));
        Assert.Null(Read(204, null));
    }

    [Theory]
    [InlineData(403, "Principal user (Id=11111111-0000-0000-0000-000000000000) is missing prvReadAccount privilege", " The user lacks prvReadAccount.")]
    [InlineData(400, "The value SECRET is missing prvReadAccount", "")]
    public void Nothing_of_the_text_but_the_name_of_a_privilege_is_passed_on(int status, string text, string added)
    {
        var request = Request.Patch("accounts(1)", "account", default, "*") with { Effect = "update of a row" };

        var exception = Read(status, "0x80040220", text)!.ToException(request, mayBeDone: false);

        Assert.Equal($"Dataverse answered {status} 0x80040220: update of a row (account).{added}", exception.Message);
        Assert.DoesNotContain("11111111", exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("W/\"\"")]
    [InlineData("\"12\"")]
    [InlineData("W/\"12\", W/\"13\"")]
    [InlineData("W/\"1\r\nX: y\"")]
    [InlineData("**")]
    public void A_change_needs_a_version_that_Dataverse_understands(string version)
    {
        Assert.Throws<InvalidOperationException>(() => Request.Patch("accounts(1)", "account", default, version));
        Assert.Throws<InvalidOperationException>(() => Request.Delete("accounts(1)", "account", version));
        Assert.Contains(("If-Match", "W/\"12\""), Request.Delete("accounts(1)", "account", "W/\"12\"").Headers());
    }

    /// <summary>One place writes the header that names a user, and it takes a user that only the reading of the mapping makes. The fake Dataverse
    /// is no part of the product: it reads the header.</summary>
    [Fact]
    public void One_place_names_a_user_to_act_as()
    {
        var sources = Directory.EnumerateFiles(Repository.PathOf("src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !file.StartsWith(Repository.PathOf("src", "Portaqor.Testing", "Dataverse"), StringComparison.Ordinal)).ToList();
        IEnumerable<string> With(string word) => sources.Where(file => File.ReadAllText(file).Contains(word, StringComparison.OrdinalIgnoreCase)).Select(file => Path.GetFileName(file));

        Assert.Equal(["DataverseRequest.cs"], With("MSCRMCallerID"));
        Assert.Empty(With("CallerObjectId"));
        Assert.Equal(["ContactFacts.cs"], With("MappedUser.Of("));
    }

    /// <summary>Unrestricted access exists only for the application user. Nobody can name another one or set a header.</summary>
    [Fact]
    public void No_public_member_names_another_Dataverse_user()
    {
        string[] words = ["impersonat", "systemuser", "callerid", "callerobjectid", "mappeduser", "onbehalf"];
        var members = typeof(IDataverse).Assembly.GetExportedTypes().SelectMany(type => type.GetMembers().Select(member => $"{type.Name}.{member}"));

        Assert.DoesNotContain(members, member => words.Any(word => member.Contains(word, StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(
            new[] { typeof(IDataverse), typeof(IRecord), typeof(IRecordList), typeof(INewRecords) }.SelectMany(type => type.GetMethods()).SelectMany(method => method.GetParameters()),
            parameter => parameter.ParameterType.Namespace!.StartsWith("System.Net", StringComparison.Ordinal) || parameter.Name!.Contains("header", StringComparison.OrdinalIgnoreCase));
    }
}
