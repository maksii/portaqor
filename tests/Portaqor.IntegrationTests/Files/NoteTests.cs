using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Files;
using Portaqor.IntegrationTests.Echo;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

public sealed record NoteText(Guid RecordId, string Subject);

public sealed record NoteMove(Guid RecordId, Guid NoteId);

/// <summary>File operations on notes, through the whole product and a fake Dataverse.</summary>
public sealed class NoteTests(PostgresFixture postgres)
{
    private const int Block = 2 * 1024 * 1024;

    [Theory]
    [InlineData("case.files")]
    [InlineData("path.files")]
    public async Task A_stamp_column_of_notes_that_starts_to_decide_access_stops_the_replacing_of_a_file(string set)
    {
        await using var world = await NoteWorld.StartAsync(
            postgres, changedFor: "smp_changedbyid", environment: "Development", settings: ("Decisions:MaxAge", "00:00:00"),
            prepare: w => w.Dataverse.Tables["annotation"].Lookup("smp_ChangedById", "contact", "smp_contact_annotation_changed"));
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10), set)).Status);
        var note = world.Dataverse.Rows("annotation").Single().Id;
        var before = world.Dump(note);

        // Staff add a permission through the column while Portaqor runs.
        world.Site.Permission("changed notes", "annotation", Scope.Contact, Rights.Read | Rights.Delete, [world.Site.AuthenticatedUsers], "smp_contact_annotation_changed");
        var replaced = await world.RunAsync("replace", world.Ada, new { recordId = world.Case, fileId = note }, ("b.pdf", TestContent.Pdf(20)), set);

        Assert.Equal(403, replaced.Status);
        Assert.Equal(before, world.Dump(note));
        Assert.Contains("StampOriginator(annotation): 'smp_changedbyid' decides about access", world.Product.Logs.ToString(), StringComparison.Ordinal);
        using var response = await world.PostAsync($"explain/{set}.replace", world.Ada, NoteWorld.Json(new { recordId = world.Case, fileId = note }));
        var explained = (await PageCalls.PageAnswer.ReadAsync(response)).Json.GetProperty("explanation")[0].GetString();
        Assert.StartsWith($"operation {set}.replace: denied. StampOriginator(annotation): 'smp_changedbyid' decides about access", explained, StringComparison.Ordinal);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_discarded_result_of_an_upload_leaves_no_file_name_behind()
    {
        await using var world = await NoteWorld.StartAsync(postgres, register: p =>
            p.Files("quiet", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.Upload).Accepts(1, ".txt").DiscardResult());

        foreach (var (set, isStored) in new[] { ("quiet", false), ("case.files", true) })
        {
            var answer = await world.UploadAsync(world.Ada, $"Invented Person {set}.txt", "contents"u8.ToArray(), set);
            Assert.Equal(200, answer.Status);
            Assert.Contains("Invented Person", answer.Text, StringComparison.Ordinal);
            await using var command = world.Product.Services.GetRequiredService<Portaqor.Storage.IDatabase>().Source.CreateCommand($"SELECT string_agg(k::text, ' ') FROM portaqor.request_key k WHERE k::text LIKE '%{set}%'");
            Assert.Equal(isStored, ((string)(await command.ExecuteScalarAsync(Token))!).Contains("Invented Person", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task The_host_can_expire_an_upload_answer_before_the_receipt_even_if_the_file_registration_asks_for_longer()
    {
        await using var world = await NoteWorld.StartAsync(postgres, register: p =>
        {
            p.Files("brief", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.Upload)
                .Accepts(1, ".txt").KeepResultFor(TimeSpan.FromMinutes(30));
            p.LimitResultRetention(TimeSpan.FromMinutes(2));
        });
        var key = PageWorld.NewKey();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var data = world.Product.Services.GetRequiredService<Portaqor.Storage.ContactData>();
        const string name = "short-lived-answer.txt";
        async Task<PageAnswer> SendAsync(string text)
        {
            using var request = world.Request(world.Product.Url, world.Ada, "operations/brief.upload",
                NoteWorld.Form(new { recordId = world.Case }, name, new ByteArrayContent(Encoding.UTF8.GetBytes(text))));
            request.Headers.Remove("Idempotency-Key");
            request.Headers.Add("Idempotency-Key", key);
            using var response = await client.SendAsync(request, Token);
            return await PageAnswer.ReadAsync(response);
        }

        Assert.Equal("200", (await SendAsync("original")).Outcome);
        Assert.Contains(name, (await SendAsync("original")).Text, StringComparison.Ordinal);
        using var before = new StringWriter(CultureInfo.InvariantCulture);
        await data.ExportAsync("main", world.Ada, before, Token);
        Assert.Contains(name, before.ToString(), StringComparison.Ordinal);
        await using var expire = world.Product.Services.GetRequiredService<Portaqor.Storage.IDatabase>().Source.CreateCommand(
            "UPDATE portaqor.request_key SET result_until = now() - interval '1 minute' WHERE result_until = created_at + interval '2 minutes' AND result IS NOT NULL");
        Assert.Equal(1, await expire.ExecuteNonQueryAsync(Token));
        using var after = new StringWriter(CultureInfo.InvariantCulture);
        await data.ExportAsync("main", world.Ada, after, Token);
        Assert.DoesNotContain(name, after.ToString(), StringComparison.Ordinal);
        Assert.Equal("200 already_done", (await SendAsync("original")).Outcome);
        Assert.Equal("422 key_reused", (await SendAsync("modified")).Outcome);
        Assert.Single(world.Dataverse.Rows("annotation"));
    }

    [Fact]
    public async Task Only_a_viewer_of_the_record_can_replay_its_file_change()
    {
        await using var world = await NoteWorld.StartAsync(postgres, register: p =>
        {
            p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
            p.Files("changes", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline())
                .Can(FileActions.Upload).Accepts(1, ".txt").AnnounceChanges("case");
        });
        await EchoWorld.IsReadingAsync(world.Product);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var position = (await FollowAsync(world.Bob, world.Case)).GetProperty("position").GetString();
        Assert.NotNull(position);
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "invoice.txt", "contents"u8.ToArray(), "changes")).Status);

        await Eventually.PassesAsync(async () =>
        {
            var replay = await FollowAsync(world.Bob, world.Case, position);
            Assert.Empty(replay.GetProperty("refused").EnumerateArray());
            var change = Assert.Single(replay.GetProperty("events").EnumerateArray());
            Assert.Equal("changed", change.GetProperty("event").GetString());
            var data = change.GetProperty("data");
            Assert.Equal(["key", "scope"], data.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
            Assert.Equal("case", data.GetProperty("scope").GetString());
            Assert.Equal(world.Case, data.GetProperty("key").GetGuid());
        });

        var unrelated = await FollowAsync(world.Bob, world.OtherCase, position);
        Assert.Empty(unrelated.GetProperty("events").EnumerateArray());
        Assert.Empty(unrelated.GetProperty("refused").EnumerateArray());
        var refused = await FollowAsync(world.Eve, world.Case, position);
        Assert.Empty(refused.GetProperty("events").EnumerateArray());
        Assert.Equal(0, Assert.Single(refused.GetProperty("refused").EnumerateArray()).GetInt32());

        async Task<JsonElement> FollowAsync(Guid contact, Guid record, string? after = null)
        {
            using var request = world.Request(world.Product.Url, contact, "events", NoteWorld.Json(new { scopes = new[] { new { name = "case", key = record } }, after }));
            request.Headers.Add("Accept", "application/json");
            var answer = await PageAnswer.ReadAsync(await client.SendAsync(request, Token));
            Assert.Equal(200, answer.Status);
            return answer.Json;
        }
    }

    [Fact]
    public async Task Only_a_successful_file_change_announces_the_record_once_without_sending_the_file()
    {
        await using var database = await TestDatabase.CreateAsync(postgres);
        const string set = "shared.files";
        await using var world = await NoteWorld.StartAsync(postgres, database: database.ConnectionString, register: p =>
        {
            p.Files(set, "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline())
                .Can(FileActions.All).Accepts(1, ".txt").AnnounceChanges("case");
            p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
        });
        var bytes = "first"u8.ToArray();
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "quiet.txt", bytes)).Status);
        Assert.Equal(403, (await world.UploadAsync(world.Eve, "denied.txt", bytes, set)).Status);
        await CheckAsync(0);

        var uploaded = await world.UploadAsync(world.Ada, "report.txt", bytes, set);
        Assert.Equal(200, uploaded.Status);
        var input = new { recordId = world.Case, fileId = uploaded.Json.GetProperty("id").GetGuid() };
        Assert.Contains("report.txt", await world.NamesAsync(world.Bob, set: set));
        Assert.Equal(200, (await world.RunAsync("download", world.Bob, input, set: set)).Status);
        Assert.Equal(403, (await world.RunAsync("delete", world.Bob, input, set: set)).Status);
        await CheckAsync(1);
        Assert.Equal(200, (await world.RunAsync("replace", world.Ada, input, ("new.txt", "second"u8.ToArray()), set)).Status);
        await CheckAsync(2);

        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var key = PageWorld.NewKey();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = world.Request(world.Product.Url, world.Ada, $"operations/{set}.delete", NoteWorld.Json(input));
            request.Headers.Remove("Idempotency-Key");
            request.Headers.Add("Idempotency-Key", key);
            using var answer = await client.SendAsync(request, Token);
            Assert.Equal(200, (int)answer.StatusCode);
            await CheckAsync(3);
        }

        async Task CheckAsync(int count)
        {
            Assert.Equal(count, await database.ScalarAsync<int>("SELECT count(*)::int FROM portaqor.event"));
            Assert.Equal(count, await database.ScalarAsync<int>("""
                SELECT count(*)::int FROM portaqor.event
                 WHERE kind = 'changed' AND subject = 'case' AND payload IS NULL
                   AND topic = $1 AND contact_id = $2 AND environment = 'main' AND site = 'customers'
                """, $"main/customers/scope/case/{world.Case:D}", world.Ada));
        }
    }

    [Theory]
    [InlineData("case.files")]
    [InlineData("path.files")]
    public async Task A_file_goes_to_a_note_and_comes_back(string set)
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        foreach (var size in (int[])[5, Block - 1, Block, Block + 1])
        {
            var content = TestContent.Pdf(size);
            var uploaded = await world.UploadAsync(world.Ada, "Plan.pdf", content, set);
            Assert.True(uploaded.Status == 200, uploaded.Text + world.Product.Logs);
            var id = uploaded.Json.GetProperty("id").GetGuid();
            var note = world.Dataverse.Find("annotation", id)!;

            Assert.Equal(("*WEB*", "Plan.pdf", "application/pdf", true), (note["notetext"], note["filename"], note["mimetype"], note["isdocument"]));
            Assert.Matches($@"\ANote created on \d+/\d+/\d{{4}} \d+:\d\d:\d\d [AP]M by Ada Example \[contact:{world.Ada:D}\]\z", (string)note["subject"]!);
            Assert.Equal(content, Convert.FromBase64String((string)note["documentbody"]!));
            Assert.Equal($"contact:{world.Ada:D}", note["smp_uploadedfor"]);

            var listed = Assert.Single((await world.RunAsync("list", world.Ada, new { recordId = world.Case }, set: set)).Json.GetProperty("items").EnumerateArray());
            Assert.Equal(["contentType", "createdOn", "id", "mine", "name", "size"], listed.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            Assert.Equal((id, "Plan.pdf", "application/pdf", (long)size, true), Info(listed));
            Assert.Equal(Info(uploaded.Json), Info(listed));
            Assert.InRange(uploaded.Json.GetProperty("createdOn").GetDateTimeOffset() - listed.GetProperty("createdOn").GetDateTimeOffset(), TimeSpan.FromSeconds(-5), TimeSpan.FromSeconds(5));

            var download = await world.RunAsync("download", world.Bob, new { recordId = world.Case, fileId = id }, set: set);
            Assert.Equal((200, "application/pdf"), (download.Status, download.ContentHeaders.ContentType!.ToString()));
            Assert.Equal(content, download.Content);

            var other = TestContent.Pdf(size + 10);
            var replaced = await world.RunAsync("replace", world.Ada, new { recordId = world.Case, fileId = id }, ("New.txt.pdf", other), set);
            Assert.Equal((id, "New.txt.pdf", "application/pdf", (long)size + 10, true), Info(replaced.Json));
            var changed = world.Dataverse.Find("annotation", id)!;
            Assert.Equal((note["subject"], note["notetext"], "New.txt.pdf"), (changed["subject"], changed["notetext"], changed["filename"]));
            Assert.Equal(other, Convert.FromBase64String((string)changed["documentbody"]!));
            Assert.Equal($"contact:{world.Ada:D}", changed["smp_changedfor"]);

            Assert.Equal((200, "{}"), await ReadAsync(world.RunAsync("delete", world.Ada, new { recordId = world.Case, fileId = id }, set: set)));
            Assert.Null(world.Dataverse.Find("annotation", id));
        }

        static (Guid, string?, string?, long, bool) Info(System.Text.Json.JsonElement item) => (
            item.GetProperty("id").GetGuid(), item.GetProperty("name").GetString(), item.GetProperty("contentType").GetString(), item.GetProperty("size").GetInt64(), item.GetProperty("mine").GetBoolean());

        static async Task<(int, string)> ReadAsync(Task<PageAnswer> answer) => ((await answer).Status, (await answer).Text);
    }

    /// <summary>
    /// Every kind of note, every kind of contact and every action, against a table that was written by hand. Read: list and download. Change:
    /// replace and delete.
    /// </summary>
    [Theory]
    [InlineData("case.files", DataModel.Standard, false)]
    [InlineData("case.files", DataModel.Enhanced, false)]
    [InlineData("case.files", DataModel.Enhanced, true)]
    [InlineData("path.files", DataModel.Standard, false)]
    public async Task Only_files_for_the_contact_are_visible_and_only_own_ones_can_be_changed(string set, DataModel model, bool isEnhanced)
    {
        await using var world = await NoteWorld.StartAsync(postgres, model, isEnhanced);
        var (ada, bob) = (world.Ada, world.Bob);
        // A record of another table with the same ID, whose note has the same objectid.
        world.Dataverse.Add("smp_task", world.Case, new { smp_name = "Task" });
        var notes = new (string Name, Guid Id, string Ada, string Bob)[]
        {
            Entry("staff.pdf", "read", "read"),
            Entry("own.pdf", "change", "read", subject: NoteWorld.By(ada)),
            Entry("of-bob.pdf", "read", "change", subject: NoteWorld.By(bob)),
            Entry("text-after.pdf", "change", "read", text: "*WEB* with a text", subject: NoteWorld.By(ada)),
            Entry("internal.pdf", "", "", text: "Internal"),
            Entry("no-text.pdf", "", "", text: ""),
            Entry("lower.pdf", "", "", text: "*web*"),
            Entry("not-first.pdf", "", "", text: "See *WEB*"),
            Entry("space-first.pdf", "", "", text: " *WEB*"),
            Entry("internal-own.pdf", "", "", text: "Internal", subject: NoteWorld.By(ada)),
            Entry("private.pdf", "change", "", subject: NoteWorld.By(ada, " *PRIVATE*")),
            Entry("private-near.pdf", "change", "", subject: NoteWorld.By(ada, "*PRIVATE*")),
            Entry("private-case.pdf", "", "", subject: NoteWorld.By(ada, " *private*")),
            Entry("private-staff.pdf", "", "", subject: "*PRIVATE* from staff"),
            Entry("two-tags.pdf", "read", "change", subject: NoteWorld.By(ada) + $" [contact:{bob:D}]"),
            Entry("tag-inside.pdf", "read", "read", subject: NoteWorld.By(ada) + " and more"),
            Entry("tag-line.pdf", "read", "read", subject: NoteWorld.By(ada) + "\n"),
            Entry("tag-short.pdf", "read", "read", subject: $"By Ada [contact:{ada:N}]"),
            Entry("tag-braces.pdf", "read", "read", subject: $"By Ada [contact:{ada:B}]"),
            Entry("tag-cut.pdf", "read", "read", subject: new string('x', 500 - NoteWorld.By(ada).Length) + NoteWorld.By(ada)),
            Entry("tag-upper.pdf", "change", "read", subject: $"By Ada [contact:{ada.ToString("D").ToUpperInvariant()}]"),
            Entry("blob.azure.txt", "", ""),
            Entry("BLOB.AZURE.TXT", "", "", subject: NoteWorld.By(ada)),
            Entry("no-file.pdf", "", "", isDocument: false),
            Entry("other-case.pdf", "", "", of: world.OtherCase, subject: NoteWorld.By(ada)),
            Entry("other-table.pdf", "", "", table: "smp_task", subject: NoteWorld.By(ada)),
        };
        var before = notes.ToDictionary(note => note.Id, note => world.Dump(note.Id));

        Assert.Equal(Names("read", "change", note => note.Ada), await world.NamesAsync(ada, set: set));
        Assert.Equal(Names("read", "change", note => note.Bob), await world.NamesAsync(bob, set: set));
        var refusals = new HashSet<string>();
        foreach (var (name, id, forAda, forBob) in notes)
        {
            foreach (var (contact, expected) in ((Guid, string)[])[(ada, forAda), (bob, forBob), (world.Eve, "")])
            {
                var input = new { recordId = world.Case, fileId = id };
                var download = await world.RunAsync("download", contact, input, set: set);
                Assert.True((expected == "" ? 403 : 200) == download.Status, $"download {name}: {download.Status}");
                if (download.Status != 200) refusals.Add(Shape(download));
                if (expected == "change") continue;

                foreach (var action in (string[])["replace", "delete"])
                {
                    var answer = await world.RunAsync(action, contact, input, action == "replace" ? ("New.pdf", TestContent.Pdf(20)) : null, set);
                    Assert.True(answer.Outcome == "403 denied", $"{action} {name}: {answer.Outcome}");
                    refusals.Add(Shape(answer));
                }
            }

            Assert.Equal(before[id], world.Dump(id));
        }

        // Nobody learns from the answer whether the file exists.
        refusals.Add(Shape(await world.RunAsync("download", ada, new { recordId = world.Case, fileId = Guid.NewGuid() }, set: set)));
        refusals.Add(Shape(await world.RunAsync("download", ada, new { recordId = Guid.NewGuid(), fileId = notes[0].Id }, set: set)));
        Assert.Single(refusals);
        Assert.Contains("files in Azure Blob Storage were left out", world.Product.Logs.ToString(), StringComparison.Ordinal);
        Assert.Contains("2 files in Azure Blob Storage were left out", world.Product.Logs.ToString(), StringComparison.Ordinal);

        foreach (var (name, id, forAda, forBob) in notes)
        {
            foreach (var (contact, expected) in ((Guid, string)[])[(ada, forAda), (bob, forBob)])
            {
                if (expected != "change") continue;
                var input = new { recordId = world.Case, fileId = id };
                var replaced = await world.RunAsync("replace", contact, input, ("New.pdf", TestContent.Pdf(20)), set);
                Assert.True(replaced.Status == 200, $"replace {name}");
                Assert.True((await world.RunAsync("delete", contact, input, set: set)).Status == 200, $"delete {name}");
                Assert.Equal("deleted", world.Dump(id));
            }
        }

        (string, Guid, string, string) Entry(
            string name, string forAda, string forBob, string text = "*WEB*", string? subject = null, Guid? of = null, string table = "smp_case", bool isDocument = true) =>
            (name, world.Note(name, text, subject, of, table, isDocument), forAda, forBob);

        string[] Names(string first, string second, Func<(string Name, Guid Id, string Ada, string Bob), string> of) =>
            [.. notes.Where(note => of(note) == first || of(note) == second).Select(note => note.Name).Order(StringComparer.Ordinal)];

        // Without the reference, which is new for each call.
        static string Shape(PageAnswer answer) => $"{answer.Status} {answer.Text.Replace(answer.Reference, "", StringComparison.Ordinal)}";
    }

    [Fact]
    public async Task A_placeholder_of_Azure_Blob_Storage_is_left_out_and_logged()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        var id = world.Note("Plan.pdf.azure.txt", subject: NoteWorld.By(world.Ada));
        world.Note("Plan.pdf");

        Assert.Equal(["Plan.pdf"], await world.NamesAsync(world.Ada));
        Assert.Contains("1 files in Azure Blob Storage were left out", world.Product.Logs.ToString(), StringComparison.Ordinal);
        Assert.Equal("403 denied", (await world.RunAsync("download", world.Ada, new { recordId = world.Case, fileId = id })).Outcome);
        Assert.DoesNotContain("Plan.pdf", world.Product.Logs.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_creator_is_whoever_uploads_and_nobody_whom_a_page_names()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        var trick = $"x [contact:{world.Bob:D}] *PRIVATE*";
        // The contact chooses this name on his profile. The column holds 100 characters.
        world.Dataverse.Update("contact", world.Ada, new { fullname = trick });

        var uploaded = await world.UploadAsync(world.Ada, trick + ".pdf", TestContent.Pdf(10));

        Assert.Equal(200, uploaded.Status);
        var subject = (string)world.Dataverse.Find("annotation", uploaded.Json.GetProperty("id").GetGuid())!["subject"]!;
        Assert.EndsWith($" by x contact:{world.Bob:D} PRIVATE [contact:{world.Ada:D}]", subject, StringComparison.Ordinal);
        Assert.Equal((true, false), (await MineAsync(world.Ada), await MineAsync(world.Bob)));
        foreach (var field in (string[])["subject", "notetext", "fileId", "id", "annotationid", "createdBy"])
        {
            var input = new Dictionary<string, object> { ["recordId"] = world.Case, [field] = trick };
            Assert.Equal("400 invalid", (await world.RunAsync("upload", world.Ada, input, ("a.pdf", TestContent.Pdf(10)))).Outcome);
        }

        Assert.Single(world.Dataverse.Rows("annotation"));

        async Task<bool> MineAsync(Guid contact) =>
            Assert.Single((await world.RunAsync("list", contact, new { recordId = world.Case })).Json.GetProperty("items").EnumerateArray()).GetProperty("mine").GetBoolean();
    }

    [Fact]
    public async Task What_Dataverse_blocks_is_refused_although_the_operation_accepts_it()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        foreach (var name in (string[])["a.js", "a.pdf.js", "a.js.", "a.js. .", "a.JS", "a.js\u200B"])
            Assert.Equal("415 wrong_type", (await world.UploadAsync(world.Ada, name, "alert(1)"u8.ToArray())).Outcome);
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "a.js.txt", "text"u8.ToArray())).Status);

        // The administrator changes the list. It counts after a minute at the latest.
        world.Dataverse.Update("organization", world.Dataverse.OrganizationId, new { blockedattachments = ".PDF; exe", blockedmimetypes = "TEXT/PLAIN" });
        world.Time.Jump(TimeSpan.FromSeconds(61));
        Assert.Equal("415 wrong_type", (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10))).Outcome);
        Assert.Equal("415 wrong_type", (await world.UploadAsync(world.Ada, "a.txt", "text"u8.ToArray())).Outcome);
        Assert.Contains("the environment blocks files with the extension '.pdf'", world.Product.Logs.ToString(), StringComparison.Ordinal);

        world.Dataverse.Update("organization", world.Dataverse.OrganizationId, new { blockedattachments = "", blockedmimetypes = "", allowedmimetypes = "application/pdf;image/png" });
        world.Time.Jump(TimeSpan.FromSeconds(61));
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10))).Status);
        Assert.Equal("415 wrong_type", (await world.UploadAsync(world.Ada, "a.txt", "text"u8.ToArray())).Outcome);
        Assert.Equal(2, world.Dataverse.Rows("annotation").Count);
    }

    [Fact]
    public async Task A_wrong_type_commits_no_note()
    {
        await using var world = await NoteWorld.StartAsync(postgres, extensions: [".pdf", ".txt", ".xlsx"]);
        var program = new byte[100];
        "MZ"u8.CopyTo(program);

        Assert.Equal("415 wrong_type", (await world.UploadAsync(world.Ada, "a.pdf", program)).Outcome);
        Assert.Equal("415 wrong_type", (await world.UploadAsync(world.Ada, "a.xlsx", TestZip.Create("readme.txt"))).Outcome);
        Assert.Equal("415 wrong_type", (await world.UploadAsync(world.Ada, "a.azure.txt", "text"u8.ToArray())).Outcome);
        Assert.Equal("400 invalid", (await world.UploadAsync(world.Ada, "a.txt", [])).Outcome);
        Assert.Equal((0, 0), await world.CountAsync());
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "a.xlsx", TestZip.Create("[Content_Types].xml", "xl/workbook.xml"))).Status);
    }

    [Fact]
    public async Task Too_large_a_file_is_refused_while_it_arrives()
    {
        await using var world = await NoteWorld.StartAsync(postgres, maxMb: 3);
        var body = new GeneratedBody(200L * 1024 * 1024);

        // Without a length. The rest is never sent, because the answer comes first.
        string outcome;
        try
        {
            using var response = await world.SendAsync("upload", world.Ada, NoteWorld.Form(new { recordId = world.Case }, "a.pdf", new StreamedContent(body)));
            outcome = (await PageAnswer.ReadAsync(response)).Outcome;
        }
        catch (HttpRequestException)
        {
            // The connection was closed while the client was still sending, before it looked at the answer.
            outcome = "413 too_large";
            Assert.Contains("too_large", world.Product.Logs.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal("413 too_large", outcome);
        Assert.InRange(body.Position64, 3L * 1024 * 1024, 100L * 1024 * 1024);
        Assert.Equal((0, 0), await world.CountAsync());
        Assert.DoesNotContain(world.Dataverse.Requests.All, request => request.DecodedAddress.Contains("CommitAnnotationBlocksUpload", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("page.html", "<script>alert(1)</script>", "application/octet-stream", "attachment; filename=page.html; filename*=UTF-8''page.html")]
    [InlineData("image.svg", "<svg xmlns='http://www.w3.org/2000/svg' onload='alert(1)'/>", "application/octet-stream", "attachment; filename=image.svg; filename*=UTF-8''image.svg")]
    [InlineData("a\"b\r\nX: y.txt", "text", "text/plain", "attachment; filename=\"abX y.txt\"; filename*=UTF-8''abX%20y.txt")]
    [InlineData("Größe 写.pdf", "%PDF-1.7", "application/pdf", "attachment; filename=\"Gr__e _.pdf\"; filename*=UTF-8''Gr%C3%B6%C3%9Fe%20%E5%86%99.pdf")]
    public async Task A_download_is_never_shown(string name, string content, string type, string disposition)
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        var id = world.Dataverse.Add("annotation", new
        {
            subject = "From staff", notetext = "*WEB*", filename = name, mimetype = "text/html", isdocument = true, documentbody = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)),
            objectid = new Reference("smp_case", world.Case),
        });

        var answer = await world.RunAsync("download", world.Ada, new { recordId = world.Case, fileId = id });

        Assert.Equal((200, content), (answer.Status, answer.Text));
        Assert.Equal((type, disposition), (answer.ContentHeaders.GetValues("Content-Type").Single(), answer.ContentHeaders.GetValues("Content-Disposition").Single()));
        Assert.Equal("nosniff", answer.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("sandbox", answer.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Contains("default-src 'none'", answer.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DataModel.Standard)]
    [InlineData(DataModel.Enhanced)]
    public async Task The_marker_of_the_site_is_read_and_written(DataModel model)
    {
        await using var world = await NoteWorld.StartAsync(postgres, model, prepare: world => world.Site.Setting("KnowledgeManagement/NotesFilter", "*PORTAL_100%*"));
        world.Note("web.pdf");
        world.Note("near.pdf", text: "*PORTALx100y*");
        world.Note("portal.pdf", text: "*PORTAL_100%* and a text");

        Assert.Equal(["portal.pdf"], await world.NamesAsync(world.Ada));
        var uploaded = await world.UploadAsync(world.Ada, "new.pdf", TestContent.Pdf(10));
        Assert.Equal("*PORTAL_100%*", world.Dataverse.Find("annotation", uploaded.Json.GetProperty("id").GetGuid())!["notetext"]);
        Assert.Equal(["new.pdf", "portal.pdf"], await world.NamesAsync(world.Ada));
    }

    [Theory]
    [InlineData(DataModel.Standard)]
    [InlineData(DataModel.Enhanced)]
    public async Task A_marker_that_is_not_clear_refuses_everybody_until_it_is_repaired(DataModel model)
    {
        const string name = "KnowledgeManagement/NotesFilter";
        await using var world = await NoteWorld.StartAsync(postgres, model, prepare: world => world.Site.Setting(name, ""));
        world.Note("internal.pdf", text: "Internal");
        world.Note("web.pdf");
        var table = model is DataModel.Standard ? "adx_sitesetting" : "powerpagecomponent";
        await RefusedAsync("fewer than 3 characters");

        Remove();
        world.Site.Setting(name, "**");
        await RefusedAsync("fewer than 3 characters");
        Remove();
        world.Site.Setting(name, null);
        await RefusedAsync("fewer than 3 characters");
        Remove();
        world.Site.Setting(name, " *WEB*");
        await RefusedAsync("white space");
        Remove();
        world.Site.Setting(name, "*WEB*", fromVariable: true);
        await RefusedAsync("environment variable");
        Remove();
        world.Site.Setting(name, "*WEB*", active: false);
        await RefusedAsync("inactive");
        Remove();
        world.Site.Setting(name, "*WEB*");
        world.Site.Setting(name.ToUpperInvariant(), "Internal");
        await RefusedAsync("several times");
        Remove();
        await RefusedAsync(null);

        void Remove()
        {
            foreach (var row in world.Dataverse.Rows(table).Where(row => ((string?)(row["adx_name"] ?? row["name"]))?.Equals(name, StringComparison.OrdinalIgnoreCase) == true).ToList())
                world.Dataverse.Delete(table, row.Id);
        }

        async Task RefusedAsync(string? reason)
        {
            world.Time.Jump(TimeSpan.FromSeconds(61));
            if (reason is null)
            {
                Assert.Equal(["web.pdf"], await world.NamesAsync(world.Ada));
                return;
            }

            Assert.Equal("403 denied", (await world.RunAsync("list", world.Ada, new { recordId = world.Case })).Outcome);
            Assert.Equal("403 denied", (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10))).Outcome);
            Assert.Contains(world.Product.Logs.Entries, entry => entry.Contains($"the site setting {name} is not usable", StringComparison.Ordinal) && entry.Contains(reason, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Without_the_settings_of_Dataverse_nothing_is_sent()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        world.Time.Jump(TimeSpan.FromSeconds(61));
        world.Dataverse.Faults.On("organization", Fault.Error(500, "0x80040216", "broken"));

        Assert.NotEqual(200, (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10))).Status);
        Assert.Equal((0, 0), await world.CountAsync());
        world.Dataverse.Faults.Clear();
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10))).Status);
    }

    [Fact]
    public async Task Each_permission_opens_only_its_action()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        var expected = new (Rights Rights, string Works)[]
        {
            (Rights.Read, "list,download"),
            (Rights.Create | Rights.AppendTo, "upload"),
            (Rights.Create | Rights.Append, ""),
            (Rights.Read | Rights.Write, "list,download,replace"),
            (Rights.Read | Rights.Delete, "list,download,delete"),
            (Rights.Write | Rights.Delete, ""),
            (Rights.None, ""),
        };
        foreach (var (rights, works) in expected)
        {
            world.Site.SetRights(world.NotePermission, rights);
            world.Time.Jump(TimeSpan.FromMinutes(6));
            Assert.Equal(works, await WorkingAsync(world));
        }

        // Append on the record is what links the note to it.
        world.Site.SetRights(world.NotePermission, Rights.All);
        world.Site.SetRights(world.CasePermission, Rights.Read | Rights.AppendTo);
        world.Time.Jump(TimeSpan.FromMinutes(6));
        Assert.Equal("list,download,replace,delete", await WorkingAsync(world));

        // Without Read on the record its files stay closed, although the permission below it gives every right on their notes.
        world.Site.SetRights(world.CasePermission, Rights.All & ~Rights.Read);
        world.Time.Jump(TimeSpan.FromMinutes(6));
        Assert.Equal("", await WorkingAsync(world));

        static async Task<string> WorkingAsync(NoteWorld world)
        {
            var works = new List<string>();
            foreach (var action in (string[])["list", "download", "upload", "replace", "delete"])
            {
                var id = world.Note("own.pdf", subject: NoteWorld.By(world.Ada));
                var input = action switch { "list" or "upload" => new Dictionary<string, Guid> { ["recordId"] = world.Case }, _ => new() { ["recordId"] = world.Case, ["fileId"] = id } };
                var answer = await world.RunAsync(action, world.Ada, input, action is "upload" or "replace" ? ("a.pdf", TestContent.Pdf(10)) : null);
                Assert.True(answer.Status is 200 or 403, $"{action}: {answer.Text}\n{world.Product.Logs}");
                if (answer.Status == 200 && (action != "list" || answer.Json.GetProperty("items").GetArrayLength() > 0)) works.Add(action);
                if (action is "upload" && answer.Status != 200) Assert.DoesNotContain(world.Dataverse.Rows("annotation"), note => (string?)note["filename"] == "a.pdf");
                foreach (var note in world.Dataverse.Rows("annotation").ToList()) world.Dataverse.Delete("annotation", note.Id);
            }

            return string.Join(',', works);
        }
    }

    /// <summary>
    /// A new note is a child row like any other: Append To on the note and Append on its record. With enhanced authorization all four append rights are
    /// needed. The same for an upload, for a note that an operation creates and for one that it moves to another record.
    /// </summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "Application")]
    [InlineData(true, "PortalUser")]
    public async Task A_new_or_moved_note_asks_what_the_portal_asks(bool isEnhanced, string? actAs)
    {
        await using var world = await NoteWorld.StartAsync(postgres, isEnhanced ? DataModel.Enhanced : DataModel.Standard, isEnhanced, actAs: actAs, register: p =>
        {
            p.Operation<NoteText, None>("note.add").OnCreate("annotation").Under("objectid", "smp_case", input => input.RecordId).Allow(Rule.Baseline()).Writes("subject")
                .Handle(async (context, input, cancellationToken) =>
                {
                    await context.NewRecords.CreateAsync(new { subject = input.Subject }, cancellationToken);
                    return None.Value;
                });
            p.Operation<NoteMove, None>("note.move").OnRecord("annotation", input => input.NoteId, Privilege.Write).Lookup("objectid", "smp_case", input => input.RecordId)
                .ChangesAccess("objectid").Allow(Rule.Baseline())
                .Handle(async (context, input, cancellationToken) =>
                {
                    await context.Record.UpdateAsync(new { objectid = input.RecordId }, cancellationToken);
                    return None.Value;
                });
        });
        var wrong = new List<string>();
        foreach (var (without, note, record) in new[]
        {
            ("nothing", Rights.None, Rights.None), ("Append on the note", Rights.Append, Rights.None), ("Append To on the note", Rights.AppendTo, Rights.None),
            ("Append on the record", Rights.None, Rights.Append), ("Append To on the record", Rights.None, Rights.AppendTo),
        })
        {
            world.Site.SetRights(world.NotePermission, Rights.All & ~note);
            world.Site.SetRights(world.CasePermission, Rights.All & ~record);
            world.Time.Jump(TimeSpan.FromMinutes(6));
            var expected = without == "nothing" || (!isEnhanced && without is "Append on the note" or "Append To on the record");
            var moved = world.Note("own.pdf");
            foreach (var (what, answer) in new[]
            {
                ("upload", await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10))),
                ("create", await world.RunAsync("add", world.Ada, new { recordId = world.Case, subject = "new" }, set: "note")),
                ("move", await world.RunAsync("move", world.Ada, new { recordId = world.OtherCase, noteId = moved }, set: "note")),
            })
            {
                TestContext.Current.TestOutputHelper!.WriteLine($"{(isEnhanced ? actAs : "Standard")}, without {without}, {what}: {answer.Outcome}");
                Assert.Contains(answer.Status, (int[])[200, 403]);
                if ((answer.Status == 200) != expected) wrong.Add($"without {without}, {what}: {answer.Outcome}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    [Fact]
    public async Task A_site_without_permissions_on_notes_uses_an_access_path()
    {
        await using var world = await NoteWorld.StartAsync(postgres, withNotePermission: false);
        world.Note("staff.pdf");

        Assert.Empty(await world.NamesAsync(world.Ada));
        Assert.Equal("403 denied", (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10))).Outcome);
        Assert.Equal(["staff.pdf"], await world.NamesAsync(world.Ada, set: "path.files"));
        Assert.Equal(200, (await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10), "path.files")).Status);
        Assert.Equal("403 denied", (await world.UploadAsync(world.Eve, "a.pdf", TestContent.Pdf(10), "path.files")).Outcome);
    }

    /// <summary>
    /// Exact numbers, so that nobody adds a request without noticing it. The facts of the rules and the settings are cached. A transfer needs one
    /// request to begin, one for each block and one to commit. The rest asks the rules, for a replacement also directly before the commit.
    /// </summary>
    [Theory]
    [InlineData("case.files", 2, 4, 6, 7, 4)]
    // Both rules are about the record, and each of them is asked.
    [InlineData("path.files", 3, 5, 6, 8, 4)]
    public async Task Every_action_needs_a_known_number_of_requests(string set, int list, int download, int upload, int replace, int delete)
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        await Product.WaitForChangeListenerAsync(world.Product);
        var id = world.Note("own.pdf", subject: NoteWorld.By(world.Ada));
        await world.NamesAsync(world.Ada, set: set);
        await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10), set);
        var file = new { recordId = world.Case, fileId = id };

        var counts = new List<int>();
        foreach (var run in (Func<Task<PageAnswer>>[])
        [
            () => world.RunAsync("list", world.Ada, new { recordId = world.Case }, set: set), () => world.RunAsync("download", world.Ada, file, set: set),
            () => world.UploadAsync(world.Ada, "b.pdf", TestContent.Pdf(10), set), () => world.RunAsync("replace", world.Ada, file, ("c.pdf", TestContent.Pdf(10)), set),
            () => world.RunAsync("delete", world.Ada, file, set: set),
        ])
        {
            var before = world.Dataverse.Requests.Count;
            Assert.Equal(200, (await run()).Status);
            var sent = world.Dataverse.Requests.All.Skip(before).ToLookup(IsOfTheAction);
            foreach (var other in sent[false]) TestContext.Current.TestOutputHelper!.WriteLine($"In the background: {other}");
            counts.Add(sent[true].Count());
        }

        Assert.Equal([list, download, upload, replace, delete], counts);

        // The product reads the permissions of the site again now and then.
        static bool IsOfTheAction(DataverseRequest request) =>
            request.Table is "smp_case" or "annotation" or "contact" || request.DecodedAddress.Contains("Block", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Metadata_that_leaves_something_open_is_no_mistake()
    {
        await using (var world = await NoteWorld.StartAsync(postgres, prepare: world => world.Dataverse.Tables["annotation"].VagueMetadata()))
        {
            Assert.Contains("The metadata does not say whether the rows of these tables have versions: annotation.", world.Product.Logs.ToString(), StringComparison.Ordinal);
            var uploaded = await world.UploadAsync(world.Ada, "a.pdf", TestContent.Pdf(10));
            Assert.Equal(200, (await world.RunAsync("delete", world.Ada, new { recordId = world.Case, fileId = uploaded.Json.GetProperty("id").GetGuid() })).Status);
        }

        // A clear no is one.
        var failure = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var _ = await NoteWorld.StartAsync(postgres, prepare: world => world.Dataverse.Tables["annotation"].OptimisticConcurrency(false));
        });
        Assert.Contains("rows of 'annotation' have no versions", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_long_list_comes_in_pages()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        for (var i = 0; i < 70; i++) world.Note(string.Create(CultureInfo.InvariantCulture, $"{i:00}.pdf"), text: i % 10 == 9 ? "Internal" : "*WEB*");

        var (names, token) = (new List<string>(), (string?)null);
        do
        {
            var page = (await world.RunAsync("list", world.Ada, new { recordId = world.Case, page = token })).Json;
            names.AddRange(page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("name").GetString()!));
            token = page.TryGetProperty("nextToken", out var next) ? next.GetString() : null;
            Assert.InRange(names.Count, 50, 63);
        }
        while (token is not null);

        Assert.Equal(63, names.Distinct().Count());
        Assert.DoesNotContain(world.Dataverse.Requests.All, request => request.DecodedAddress.Contains("documentbody", StringComparison.Ordinal));
    }
}
