using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>Uploads that are long, large, scanned or broken, through the whole product and a fake Dataverse.</summary>
public sealed class NoteTransferTests(PostgresFixture postgres)
{
    private const string Commit = "CommitAnnotationBlocksUpload";
    private const int Mb = 1024 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("case.files", 31, "403 denied")]
    [InlineData("path.files", 31, "403 denied")]
    // Sooner than that, the check at the beginning still counts.
    [InlineData("case.files", 20, "200")]
    public async Task Access_that_ends_during_a_long_upload_stores_nothing(string set, int seconds, string expected)
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        var body = Interrupted(world, () =>
        {
            // The case goes to another customer.
            world.Dataverse.Update("smp_case", world.Case, new { smp_accountid = world.Dataverse.Rows("account").Single(row => (string?)row["name"] == "South").Id });
            world.Time.Jump(TimeSpan.FromSeconds(seconds));
        });

        Assert.Equal(expected, await UploadAsync(world, body, set));
        Assert.Equal(expected == "200" ? 1 : 0, world.Dataverse.Rows("annotation").Count);
        Assert.Equal(expected == "200", world.Dataverse.Requests.All.Any(request => request.DecodedAddress.Contains(Commit, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_note_permission_that_ends_during_a_long_upload_stores_nothing()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        var body = Interrupted(world, () =>
        {
            world.Site.SetRights(world.NotePermission, Rights.Read);
            world.Time.Jump(TimeSpan.FromMinutes(6));
        });

        Assert.Equal("403 denied", await UploadAsync(world, body));
        Assert.Empty(world.Dataverse.Rows("annotation"));
    }

    [Theory]
    [InlineData("case.files")]
    [InlineData("path.files")]
    public async Task A_file_that_changes_while_its_replacement_arrives_is_kept(string set)
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        var changes = new (Action<Guid> Change, string Expected)[]
        {
            (id => world.Dataverse.Update("annotation", id, new { documentbody = Convert.ToBase64String("%PDF-by somebody else"u8.ToArray()) }), "409 conflict"),
            (id => world.Dataverse.Update("annotation", id, new { notetext = "Internal" }), "403 denied"),
            (id => world.Dataverse.Update("annotation", id, new { subject = NoteWorld.By(world.Bob) }), "403 denied"),
            (id => world.Dataverse.Update("annotation", id, new { objectid = new Reference("smp_case", world.OtherCase) }), "403 denied"),
            (id => world.Dataverse.Delete("annotation", id), "403 denied"),
        };
        foreach (var (change, expected) in changes)
        {
            var id = world.Note("own.pdf", subject: NoteWorld.By(world.Ada));
            var changed = "";
            var body = Interrupted(world, () =>
            {
                change(id);
                changed = world.Dump(id);
            });

            using var response = await world.SendAsync("replace", world.Ada, NoteWorld.Form(new { recordId = world.Case, fileId = id }, "New.pdf", new StreamedContent(body)), set);

            Assert.Equal(expected, (await PageAnswer.ReadAsync(response)).Outcome);
            Assert.Equal(changed, world.Dump(id));
        }

        Assert.DoesNotContain(world.Dataverse.Rows("annotation"), note => (string?)note["filename"] == "New.pdf");
    }

    [Theory]
    // The portal's permissions read the note twice. The change comes before the second time, or before the deletion.
    [InlineData("case.files", 2, "*PRIVATE*", "403 denied")]
    [InlineData("case.files", 3, "*PRIVATE*", "409 conflict")]
    [InlineData("path.files", 2, "*PRIVATE*", "409 conflict")]
    public async Task A_file_that_changes_during_its_deletion_is_kept(string set, int request, string subject, string expected)
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        var id = world.Note("own.pdf", subject: NoteWorld.By(world.Ada));
        var (count, goOn) = (0, new TaskCompletionSource());
        world.Dataverse.Faults.Add(Fault.Until(goOn.Task), sent => IsAboutTheNote(sent) && Interlocked.Increment(ref count) == request);

        var deletion = world.RunAsync("delete", world.Ada, new { recordId = world.Case, fileId = id }, set: set);
        await Eventually.TrueAsync(() => Volatile.Read(ref count) == request);
        world.Dataverse.Update("annotation", id, new { subject });
        goOn.SetResult();

        Assert.Equal(expected, (await deletion).Outcome);
        Assert.NotNull(world.Dataverse.Find("annotation", id));

        bool IsAboutTheNote(DataverseRequest sent) => sent.DecodedAddress.Contains("annotations", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_that_goes_away_during_the_upload_leaves_nothing()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        using var page = new CancellationTokenSource();
        var body = Interrupted(world, () => page.Cancel());

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var _ = await world.SendAsync("upload", world.Ada, NoteWorld.Form(new { recordId = world.Case }, "a.pdf", new StreamedContent(body)), aborted: page.Token);
        });

        await Eventually.TrueAsync(() => world.Dataverse.Requests.All.Any(request => request.DecodedAddress.Contains("UploadBlock", StringComparison.Ordinal)));
        // The next call shows that the first one has ended, and what is there.
        await Task.Delay(500, Token);
        Assert.Equal((0, 0), await world.CountAsync());
        Assert.DoesNotContain(world.Dataverse.Requests.All, request => request.DecodedAddress.Contains(Commit, StringComparison.Ordinal));
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10))).Status);
    }

    [Fact]
    public async Task An_answer_that_is_lost_after_the_commit_makes_no_second_note()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        world.Dataverse.Faults.Add(Fault.DropAfterwards(), request => request.DecodedAddress.Contains(Commit, StringComparison.Ordinal), times: 1);

        var answer = await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10));

        Assert.Equal(200, answer.Status);
        Assert.Equal(answer.Json.GetProperty("id").GetGuid(), Assert.Single(world.Dataverse.Rows("annotation")).Id);
    }

    [Fact]
    public async Task Dataverse_that_fails_in_the_middle_leaves_nothing()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        world.Dataverse.Faults.Add(Fault.Error(500, "0x80040216", "broken"), request => request.DecodedAddress.Contains("UploadBlock", StringComparison.Ordinal));

        Assert.NotEqual(200, (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(3 * Mb))).Status);

        Assert.Equal((0, 0), await world.CountAsync());
    }

    [Theory]
    [InlineData(5_242_880, 3_932_160)]
    [InlineData(1_048_576, 786_432)]
    [InlineData(null, 3_932_160)]
    public async Task The_largest_file_follows_from_the_setting_of_the_environment(int? setting, int largest)
    {
        await using var world = await NoteWorld.StartAsync(
            postgres, maxMb: 10, prepare: world => world.Dataverse.Update("organization", world.Dataverse.OrganizationId, new { maxuploadfilesize = setting }));

        Assert.Equal(200, (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(largest))).Status);
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(largest - 1))).Status);
        Assert.Equal("413 too_large", (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(largest + 1))).Outcome);

        Assert.Equal([largest - 1, largest], world.Dataverse.Rows("annotation").Select(note => (int)note["filesize"]!).Order());
        Assert.Contains($"accepts files up to {10 * Mb} bytes, but the environment takes at most {largest}", world.Product.Logs.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_what_the_scanner_calls_clean_becomes_a_note()
    {
        Func<IncomingFile, CancellationToken, Task<bool>> scan = (_, _) => Task.FromResult(false);
        await using var world = await NoteWorld.StartAsync(postgres, scanner: new TestScanner((file, token) => scan(file, token)), settings: [("Files:RequireScanner", "true"), ("Files:Scan", "00:00:04")]);
        var content = TestContent.Pdf(Mb);

        Assert.Equal("415 wrong_type", (await world.UploadAsync(world.Ada, "a.pdf", content)).Outcome);
        scan = (_, _) => throw new InvalidOperationException("broken");
        Assert.Equal("503 unavailable", (await world.UploadAsync(world.Ada, "a.pdf", content)).Outcome);
        scan = async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return true;
        };
        Assert.Equal("503 unavailable", (await world.UploadAsync(world.Ada, "a.pdf", content)).Outcome);
        Assert.Equal((0, 0), await world.CountAsync());
        Assert.DoesNotContain(world.Dataverse.Requests.All, request => request.DecodedAddress.Contains("AnnotationBlocks", StringComparison.Ordinal));

        var duringScan = 0L;
        scan = async (file, _) =>
        {
            duringScan = (await world.CountAsync()).Files;
            return (await TestContent.ReadAsync(file)).AsSpan().SequenceEqual(content);
        };
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "a.pdf", content)).Status);
        Assert.Equal(1, duringScan);
        await Eventually.TrueAsync(async () => await world.CountAsync() == (1, 0));
        Assert.Equal(content, Convert.FromBase64String((string)world.Dataverse.Rows("annotation").Single()["documentbody"]!));
    }

    [Fact]
    public async Task Without_a_required_scanner_the_service_does_not_start()
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var _ = await NoteWorld.StartAsync(postgres, settings: [("Files:RequireScanner", "true")]);
        });

        Assert.Contains("RequireScanner", failure.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A file of 3 MB during whose third part something happens, once.</summary>
    private static GeneratedBody Interrupted(NoteWorld world, Action happens)
    {
        var isOver = false;
        return new GeneratedBody(3 * Mb)
        {
            Before = async (position, _) =>
            {
                if (isOver || position < 5 * Mb / 2) return;
                isOver = true;
                // The product has begun, so its first checks are over.
                await Eventually.TrueAsync(() => world.Dataverse.Requests.All.Any(request => request.DecodedAddress.Contains("UploadBlock", StringComparison.Ordinal)));
                happens();
            },
        };
    }

    private static async Task<string> UploadAsync(NoteWorld world, GeneratedBody body, string set = "case.files")
    {
        using var response = await world.SendAsync("upload", world.Ada, NoteWorld.Form(new { recordId = world.Case }, "a.pdf", new StreamedContent(body)), set);
        return (await PageAnswer.ReadAsync(response)).Outcome;
    }
}
