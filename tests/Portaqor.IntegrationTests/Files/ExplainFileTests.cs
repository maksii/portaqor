using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>What explain says about a file operation, whose rule for notes decides after its own rule.</summary>
public sealed class ExplainFileTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData(DataModel.Standard, null)]
    [InlineData(DataModel.Enhanced, "Application")]
    [InlineData(DataModel.Enhanced, "PortalUser")]
    public async Task A_refusal_of_the_rule_for_notes_is_explained(DataModel model, string? actAs)
    {
        await using var world = await NoteWorld.StartAsync(postgres, model, isEnhanced: model is DataModel.Enhanced, withNotePermission: false, environment: "Development", actAs: actAs, prepare: AllowAppend);
        var note = world.Note("staff.pdf");

        foreach (var (action, input) in new (string, object)[] { ("upload", new { recordId = world.Case }), ("list", new { recordId = world.Case }), ("download", new { recordId = world.Case, fileId = note }) })
        {
            var lines = await ExplainAsync(world, $"case.files.{action}", input);

            Assert.DoesNotContain($"operation case.files.{action}: allowed.", lines, StringComparison.Ordinal);
            Assert.StartsWith($"operation case.files.{action}: {(action == "list" ? "allowed, but the list is empty." : "denied. The rule for notes refuses:")}", lines, StringComparison.Ordinal);
            Assert.Contains("on 'annotation':", lines, StringComparison.Ordinal);
        }

        Assert.Equal(403, (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(100))).Status);
    }

    /// <summary>What only the handler knows is not asked, so the answer never ends at "allowed".</summary>
    [Theory]
    [InlineData(DataModel.Standard, null)]
    [InlineData(DataModel.Enhanced, "PortalUser")]
    public async Task An_allowed_file_operation_says_what_was_not_asked(DataModel model, string? actAs)
    {
        await using var world = await NoteWorld.StartAsync(postgres, model, isEnhanced: model is DataModel.Enhanced, environment: "Development", actAs: actAs, prepare: AllowAppend);

        var lines = await ExplainAsync(world, "case.files.upload", new { recordId = world.Case });

        Assert.StartsWith("operation case.files.upload: allowed so far. Not asked:", lines, StringComparison.Ordinal);
        Assert.Contains("case.files, Notes: allowed.", lines, StringComparison.Ordinal);
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(100))).Status);
    }

    /// <summary>The note permission is also what gives Append on the case to the security role of a mapped user.</summary>
    private static void AllowAppend(NoteWorld world) =>
        world.Site.Permission("Append to cases", "smp_case", Scope.Account, Rights.Append, [world.Site.AuthenticatedUsers], "smp_account_smp_case");

    private static async Task<string> ExplainAsync(NoteWorld world, string operation, object input)
    {
        using var response = await world.PostAsync($"explain/{operation}", world.Ada, NoteWorld.Json(input));
        var answer = await PageCalls.PageAnswer.ReadAsync(response);
        Assert.True(answer.Status == 200, answer.Text + world.Product.Logs);
        return string.Join('\n', answer.Json.GetProperty("explanation").EnumerateArray().Select(line => line.GetString()));
    }
}
