using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>The file endpoints check the case and the child annotation permission separately.</summary>
public sealed class ChildPermissionTests(PostgresFixture postgres)
{
    private Guid _onlyChild;
    private Guid _neither;

    [Theory]
    [InlineData(DataModel.Standard)]
    [InlineData(DataModel.Enhanced)]
    public async Task Both_parent_roles_can_list_and_download_the_same_note(DataModel model)
    {
        await using var world = await StartAsync(model);
        var note = world.Note("shared.pdf");
        world.Note("hidden.pdf", text: "Internal");

        foreach (var contact in new[] { world.Bob, world.Ada })
        {
            Assert.Equal(["shared.pdf"], await world.NamesAsync(contact));
            var download = await world.RunAsync("download", contact, new { recordId = world.Case, fileId = note });
            Assert.Equal(200, download.Status);
            Assert.Equal(TestContent.Pdf(100), download.Content);
        }
    }

    [Theory]
    [InlineData(DataModel.Standard)]
    [InlineData(DataModel.Enhanced)]
    public async Task A_parent_role_missing_from_the_child_can_write_only_its_own_notes(DataModel model)
    {
        await using var world = await StartAsync(model);
        var replacement = TestContent.Pdf(80);
        foreach (var contact in new[] { world.Bob, world.Ada })
        {
            var upload = await world.UploadAsync(contact, "own.pdf", TestContent.Pdf(40));
            Assert.Equal(200, upload.Status);
            var note = upload.Json.GetProperty("id").GetGuid();
            var input = new { recordId = world.Case, fileId = note };
            Assert.Equal(200, (await world.RunAsync("replace", contact, input, ("changed.pdf", replacement))).Status);
            Assert.Equal(Convert.ToBase64String(replacement), world.Dataverse.Find("annotation", note)!["documentbody"]);
            Assert.Equal(200, (await world.RunAsync("delete", contact, input)).Status);
            Assert.Null(world.Dataverse.Find("annotation", note));
        }

        var other = world.Note("other.pdf", subject: NoteWorld.By(world.Bob));
        var before = world.Dump(other);
        var another = new { recordId = world.Case, fileId = other };
        Assert.Equal("403 denied", (await world.RunAsync("replace", world.Ada, another, ("changed.pdf", replacement))).Outcome);
        Assert.Equal("403 denied", (await world.RunAsync("delete", world.Ada, another)).Outcome);
        Assert.Equal(before, world.Dump(other));
    }

    [Fact]
    public async Task The_child_cannot_add_a_role_or_cross_an_account_boundary()
    {
        await using var world = await StartAsync();
        await NoNotesAsync(world, _onlyChild);
        await NoNotesAsync(world, _neither);
        Assert.Equal("403 denied", (await world.RunAsync("list", world.Eve, new { recordId = world.Case })).Outcome);
        Assert.Equal("403 denied", (await world.UploadAsync(world.Eve, "foreign.pdf", TestContent.Pdf(20))).Outcome);
        Assert.Empty(world.Dataverse.Rows("annotation"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task An_inactive_level_closes_the_notes_even_to_a_member_of_both_permissions(bool parentActive, bool childActive)
    {
        await using var world = await StartAsync(parentActive: parentActive, childActive: childActive);
        await NoNotesAsync(world, world.Bob);
    }

    [Fact]
    public async Task A_site_can_require_membership_at_both_levels()
    {
        await using var world = await StartAsync(requireChildRole: true);
        await NoNotesAsync(world, world.Ada);
        await NoNotesAsync(world, _onlyChild);
        var upload = await world.UploadAsync(world.Bob, "both.pdf", TestContent.Pdf(20));
        Assert.Equal(200, upload.Status);
        Assert.Equal(["both.pdf"], await world.NamesAsync(world.Bob));
    }

    private static async Task NoNotesAsync(NoteWorld world, Guid contact)
    {
        var note = world.Note("own.pdf", subject: NoteWorld.By(contact));
        var before = world.Dump(note);
        var input = new { recordId = world.Case, fileId = note };
        Assert.Empty(await world.NamesAsync(contact));
        Assert.Equal("403 denied", (await world.RunAsync("download", contact, input)).Outcome);
        Assert.Equal("403 denied", (await world.UploadAsync(contact, "new.pdf", TestContent.Pdf(20))).Outcome);
        Assert.Equal("403 denied", (await world.RunAsync("replace", contact, input, ("changed.pdf", TestContent.Pdf(20)))).Outcome);
        Assert.Equal("403 denied", (await world.RunAsync("delete", contact, input)).Outcome);
        Assert.Equal(before, world.Dump(note));
        Assert.Equal((1, 0), await world.CountAsync());
        world.Dataverse.Delete("annotation", note);
    }

    private Task<NoteWorld> StartAsync(DataModel model = DataModel.Standard, bool parentActive = true, bool childActive = true, bool requireChildRole = false) =>
        NoteWorld.StartAsync(postgres, model, withNotePermission: false, prepare: world =>
        {
            var site = world.Site;
            var member = site.Role("Member");
            var senior = site.Role("Senior Member");
            var childOnly = site.Role("Child only");
            var account = world.Dataverse.Find("contact", world.Ada)!["parentcustomerid"];
            _onlyChild = world.Dataverse.Add("contact", new { firstname = "Child", parentcustomerid = account });
            _neither = world.Dataverse.Add("contact", new { firstname = "Neither", parentcustomerid = account });
            site.Assign(world.Bob, member).Assign(world.Ada, senior).Assign(world.Eve, senior).Assign(_onlyChild, childOnly);

            // The fixture already gives every contact the case in their account. Only this second chain gives its notes.
            var parent = site.Permission("Cases with notes", "smp_case", Scope.Account, Rights.Read | Rights.Append,
                [member, senior], "smp_account_smp_case", active: parentActive);
            site.Permission("Files", "annotation", Scope.Parent, Rights.All, [member, childOnly], "smp_case_Annotations", parent, active: childActive);
        }, settings: requireChildRole ? [("Sites:customers:RequireChildPermissionRoles", "true")] : []);
}
