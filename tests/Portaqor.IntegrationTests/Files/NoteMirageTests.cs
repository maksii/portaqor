using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Portaqor.IntegrationTests.Admin;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>File operations on the notes of the sample environment, whose Dataverse and portals answer in their own way and not in that of these tests.</summary>
[Collection(MirageGroup.Name)]
public sealed class NoteMirageTests(PostgresFixture postgres, MirageFixture mirage)
{
    private const int Block = 2 * 1024 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public Task A_file_reaches_a_note_and_comes_back_identical() => RunAsync("customers", async world =>
    {
        // 5 MB, and as text it is a third longer.
        const int limit = 3_932_160;
        foreach (var size in (int[])[1, Block - 1, Block, Block + 1, limit - 1, limit])
        {
            var content = Text(size);

            var uploaded = await world.RunAsync("case.files.upload", "ada", new { recordId = Case(1) }, ("Report.txt", content));
            Assert.True(uploaded.Status == 200, uploaded.Text + world.Product.Logs);
            var id = uploaded.Json.GetProperty("id").GetGuid();

            var download = await world.RunAsync("case.files.download", "ada", new { recordId = Case(1), fileId = id });
            Assert.Equal((200, Hash(content)), (download.Status, Hash(download.Content)));
            var note = await world.NoteAsync(id);
            Assert.Equal((Hash(content), size), (Hash(Convert.FromBase64String(note.GetProperty("documentbody").GetString()!)), note.GetProperty("filesize").GetInt32()));
            Assert.Equal(("*WEB*", "Report.txt", "text/plain", Case(1)), (Column(note, "notetext"), Column(note, "filename"), Column(note, "mimetype"), note.GetProperty("_objectid_value").GetGuid()));
            Assert.EndsWith($" by Ada Lindqvist [contact:{Contact(1):D}]", Column(note, "subject"), StringComparison.Ordinal);
            Assert.Equal(200, (await world.RunAsync("case.files.delete", "ada", new { recordId = Case(1), fileId = id })).Status);
        }

        Assert.Equal("413 too_large", (await world.RunAsync("case.files.upload", "ada", new { recordId = Case(1) }, ("Report.txt", Text(limit + 1)))).Outcome);
        Assert.Equal(9, (await world.NotesAsync()).Count);

        static byte[] Text(int size) => RandomNumberGenerator.GetItems<byte>("0123456789abcdef \n"u8, size);
        static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content));
    });

    [Theory]
    [InlineData("customers", "path.files", "ada", 1, "bram")]
    public Task Whoever_uploaded_a_file_can_replace_and_delete_it(string portal, string set, string owner, int number, string? other) => RunAsync(portal, async world =>
    {
        var uploaded = await world.RunAsync($"{set}.upload", owner, new { recordId = Case(number) }, ("First.txt", "first"u8.ToArray()));
        Assert.True(uploaded.Status == 200, uploaded.Text + world.Product.Logs);
        var file = new { recordId = Case(number), fileId = uploaded.Json.GetProperty("id").GetGuid() };
        if (other is not null)
        {
            Assert.Equal("first", (await world.RunAsync($"{set}.download", other, file)).Text);
            Assert.Equal("403 denied", (await world.RunAsync($"{set}.replace", other, file, ("Other.txt", "other"u8.ToArray()))).Outcome);
            Assert.Equal("403 denied", (await world.RunAsync($"{set}.delete", other, file)).Outcome);
        }

        Assert.Equal(200, (await world.RunAsync($"{set}.replace", owner, file, ("Second.txt", "second"u8.ToArray()))).Status);
        Assert.Equal("second", (await world.RunAsync($"{set}.download", owner, file)).Text);
        var note = await world.NoteAsync(file.fileId);
        Assert.Equal(("Second.txt", "*WEB*"), (Column(note, "filename"), Column(note, "notetext")));
        Assert.EndsWith($"[contact:{world.ContactId(owner):D}]", Column(note, "subject"), StringComparison.Ordinal);

        Assert.Equal(200, (await world.RunAsync($"{set}.delete", owner, file)).Status);
        Assert.DoesNotContain(await world.NotesAsync(), row => row.GetProperty("annotationid").GetGuid() == file.fileId);
    });

    /// <summary>With enhanced authorization a note needs what the portal generated as well.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("PortalUser")]
    public Task A_file_is_uploaded_as_a_note_on_a_site_with_enhanced_authorization(string? actAs) => RunAsync("suppliers", async world =>
    {
        var before = (await world.NotesAsync()).Count;
        var uploaded = await world.RunAsync("case.files.upload", "jonas", new { recordId = Case(9) }, ("First.txt", "first"u8.ToArray()));
        Assert.True(uploaded.Status == 200, uploaded.Text + world.Product.Logs);
        Assert.Equal(before + 1, (await world.NotesAsync()).Count);

        // Kaia reads the case and has no permission for its notes.
        Assert.Equal("403 denied", (await world.RunAsync("case.files.upload", "kaia", new { recordId = Case(9) }, ("Second.txt", "second"u8.ToArray()))).Outcome);
        Assert.Equal(before + 1, (await world.NotesAsync()).Count);
    }, actAs: actAs);

    /// <summary>All notes of the sample, asked for with a record that the contact may read or not, against a table that was written by hand.</summary>
    [Theory]
    [InlineData("customers")]
    [InlineData("suppliers")]
    [InlineData("suppliers", "PortalUser")]
    public Task Nobody_sees_or_changes_a_note_that_is_not_for_him(string portal, string? actAs = null) => RunAsync(portal, async world =>
    {
        // Notes of case 1: 1 pump.txt of Ada, 2 internal.txt, 4 answer.txt of staff, 5 private-bram.txt, 6 private-ada.txt, 7 a placeholder.
        // Note 3 invoice.txt belongs to case 5 and to Greta, 8 to a work order, 9 delivery.txt to case 9 and to Jonas.
        var table = portal == "customers"
            ? new Expected[]
            {
                new("case.files", "ada", 1, Read: [4], Change: [1, 6]),
                // They read the case, and have no permission for notes.
                new("case.files", "bram", 1, [], []),
                new("case.files", "cleo", 1, null, []),
                new("case.files", "greta", 1, null, []),
                new("case.files", "greta", 5, [], [3]),
                new("case.files", "ada", 5, null, []),
                new("path.files", "ada", 1, [4], [1, 6]),
                new("path.files", "bram", 1, [1, 4], [5]),
                new("path.files", "dario", 1, [1, 4], []),
                new("path.files", "cleo", 1, null, []),
                new("path.files", "cleo", 9, [9], []),
                new("path.files", "greta", 1, null, []),
            }
            : [new("case.files", "jonas", 9, [], [9]), new("case.files", "kaia", 9, [], []), new("case.files", "jonas", 1, null, []), new("case.files", "liam", 9, null, [])];
        var before = await DumpAsync();
        foreach (var (set, contact, number, read, change) in table)
        {
            var list = await world.RunAsync($"{set}.list", contact, new { recordId = Case(number) });
            var who = $"{set} {contact} case {number}";
            if (read is null) Assert.True(list.Outcome == "403 denied", $"{who}: {list.Outcome}");
            else
            {
                Assert.True(list.Status == 200, $"{who}: {list.Text}\n{world.Product.Logs}");
                Assert.Equal([.. read.Concat(change).Select(Note).Order()], list.Json.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).Order());
                Assert.Equal([.. change.Select(Note).Order()], list.Json.GetProperty("items").EnumerateArray().Where(item => item.GetProperty("mine").GetBoolean()).Select(item => item.GetProperty("id").GetGuid()).Order());
            }

            for (var note = 1; note <= 9; note++)
            {
                var input = new { recordId = Case(number), fileId = Note(note) };
                var isVisible = read?.Contains(note) == true || change.Contains(note);
                var download = await world.RunAsync($"{set}.download", contact, input);
                Assert.Equal((who, note, isVisible ? "200" : "403 denied"), (who, note, download.Status == 200 ? "200" : download.Outcome));
                if (change.Contains(note)) continue;
                Assert.Equal((who, note, "403 denied"), (who, note, (await world.RunAsync($"{set}.replace", contact, input, ("New.txt", "new"u8.ToArray()))).Outcome));
                Assert.Equal((who, note, "403 denied"), (who, note, (await world.RunAsync($"{set}.delete", contact, input)).Outcome));
            }
        }

        Assert.Equal(before, await DumpAsync());

        async Task<string> DumpAsync() => string.Join('\n', (await world.NotesAsync()).Select(note => note.GetRawText()).Order(StringComparer.Ordinal));
    }, actAs: actAs);

    [Fact]
    public Task An_upload_cannot_name_a_note() => RunAsync("customers", async world =>
    {
        var before = (await world.NoteAsync(Note(1))).GetRawText();
        foreach (var field in (string[])["fileId", "id", "annotationid", "AnnotationId"])
        {
            var input = new Dictionary<string, Guid> { ["recordId"] = Case(1), [field] = Note(1) };
            Assert.Equal("400 invalid", (await world.RunAsync("case.files.upload", "ada", input, ("New.txt", "new"u8.ToArray()))).Outcome);
        }

        var uploaded = await world.RunAsync("case.files.upload", "ada", new { recordId = Case(1) }, ("pump.txt", "new"u8.ToArray()));
        Assert.NotEqual(Note(1), uploaded.Json.GetProperty("id").GetGuid());
        Assert.Equal(before, (await world.NoteAsync(Note(1))).GetRawText());
        Assert.Equal(10, (await world.NotesAsync()).Count);
    });

    [Fact]
    public Task Without_note_permissions_an_access_path_gives_the_files() => RunAsync("customers", async world =>
    {
        Assert.Empty((await world.RunAsync("case.files.list", "ada", new { recordId = Case(1) })).Json.GetProperty("items").EnumerateArray());
        Assert.Equal("403 denied", (await world.RunAsync("case.files.upload", "ada", new { recordId = Case(1) }, ("New.txt", "new"u8.ToArray()))).Outcome);

        var uploaded = await world.RunAsync("path.files.upload", "ada", new { recordId = Case(1) }, ("New.txt", "new"u8.ToArray()));
        Assert.True(uploaded.Status == 200, uploaded.Text + world.Product.Logs);
        var file = new { recordId = Case(1), fileId = uploaded.Json.GetProperty("id").GetGuid() };
        Assert.Equal("new", (await world.RunAsync("path.files.download", "bram", file)).Text);
        Assert.Equal(200, (await world.RunAsync("path.files.replace", "ada", file, ("New.txt", "newer"u8.ToArray()))).Status);
        Assert.Equal(4, (await world.RunAsync("path.files.list", "ada", new { recordId = Case(1) })).Json.GetProperty("items").GetArrayLength());
        Assert.Equal("403 denied", (await world.RunAsync("path.files.list", "cleo", new { recordId = Case(1) })).Outcome);
        Assert.Equal(200, (await world.RunAsync("path.files.delete", "ada", file)).Status);
    }, async client =>
    {
        var permissions = await RowsAsync(client, "adx_entitypermissions?$select=adx_entitylogicalname&$filter=adx_entitylogicalname eq 'annotation'");
        Assert.NotEmpty(permissions);
        foreach (var permission in permissions) (await client.DeleteAsync($"adx_entitypermissions({permission.GetProperty("adx_entitypermissionid").GetGuid():D})", Token)).EnsureSuccessStatusCode();
    });

    [Theory]
    [InlineData("customers")]
    [InlineData("partners")]
    public async Task The_marker_of_the_site_is_read_and_written(string portal)
    {
        const string marker = "*PORTAL*", name = "KnowledgeManagement/NotesFilter";
        var id = Guid.NewGuid();
        try
        {
            await RunAsync(portal, async world =>
            {
                Assert.Empty((await world.RunAsync("case.files.list", "ada", new { recordId = Case(1) })).Json.GetProperty("items").EnumerateArray());
                Assert.Equal("403 denied", (await world.RunAsync("case.files.download", "ada", new { recordId = Case(1), fileId = Note(4) })).Outcome);

                var uploaded = await world.RunAsync("case.files.upload", "ada", new { recordId = Case(1) }, ("New.txt", "new"u8.ToArray()));
                Assert.True(uploaded.Status == 200, uploaded.Text + world.Product.Logs);
                Assert.Equal(marker, Column(await world.NoteAsync(uploaded.Json.GetProperty("id").GetGuid()), "notetext"));
                Assert.Equal("New.txt", Assert.Single((await world.RunAsync("case.files.list", "ada", new { recordId = Case(1) })).Json.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
            }, async client =>
            {
                var website = (await mirage.EnvironmentAsync()).Portal(portal).WebsiteId;
                using var response = portal == "partners"
                    ? await client.PostAsJsonAsync("powerpagecomponents", new Dictionary<string, object>
                    {
                        ["powerpagecomponentid"] = id, ["name"] = name, ["powerpagecomponenttype"] = 9, ["content"] = JsonSerializer.Serialize(new { value = marker, source = 0 }),
                        ["powerpagesiteid@odata.bind"] = $"/powerpagesites({website:D})",
                    }, Token)
                    : await client.PostAsJsonAsync("adx_sitesettings", new Dictionary<string, object>
                    {
                        ["adx_sitesettingid"] = id, ["adx_name"] = name, ["adx_value"] = marker, ["adx_websiteid@odata.bind"] = $"/adx_websites({website:D})",
                    }, Token);
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Token));
            });
        }
        finally
        {
            // The reset of the environment does not know the settings of the standard data model.
            using var client = (await mirage.EnvironmentAsync()).Client();
            using var _ = await client.DeleteAsync($"{(portal == "partners" ? "powerpagecomponents" : "adx_sitesettings")}({id:D})", Token);
        }
    }

    private static Guid Case(int number) => new($"ca5e0000-0000-4000-8000-{number:x12}");

    private static Guid Contact(int number) => new($"0c000000-0000-4000-8000-{number:x12}");

    private static Guid Note(int number) => new($"07e00000-0000-4000-8000-{number:x12}");

    private static string? Column(JsonElement note, string column) => note.GetProperty(column).GetString();

    private static async Task<List<JsonElement>> RowsAsync(HttpClient client, string address)
    {
        using var response = await client.GetAsync(address, Token);
        var text = await response.Content.ReadAsStringAsync(Token);
        Assert.True(response.IsSuccessStatusCode, text);
        return [.. JsonSerializer.Deserialize<JsonElement>(text).GetProperty("value").EnumerateArray()];
    }

    /// <remarks><c>actAs</c>: what the site acts as, or null for the default.</remarks>
    private async Task RunAsync(string portal, Func<MirageWorld, Task> test, Func<HttpClient, Task>? prepare = null, string? actAs = null)
    {
        var environment = await mirage.EnvironmentAsync();
        using var client = environment.Client();
        try
        {
            if (prepare is not null) await prepare(client);
            await using var world = await MirageWorld.StartAsync(postgres, environment, portal, actAs);
            await test(world);
        }
        finally
        {
            await environment.ResetAsync();
        }
    }

    /// <summary>What a contact can do with the notes when he asks with this record. <c>Read</c> is null when the record itself is refused.</summary>
    private sealed record Expected(string Set, string Contact, int Case, int[]? Read, int[] Change);

    /// <summary>The product, whose only site is a portal of the sample environment.</summary>
    private sealed class MirageWorld(Product product, MirageEnvironment environment, string portal) : IAsyncDisposable
    {
        private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false });
        private readonly HttpClient _dataverse = environment.Client();
        private readonly Dictionary<string, string> _tokens = [];

        public Product Product => product;

        public static async Task<MirageWorld> StartAsync(PostgresFixture postgres, MirageEnvironment environment, string portal, string? actAs = null)
        {
            var settings = new Dictionary<string, string?>
            {
                ["Portaqor:Limits:PerMinute"] = "10000",
                ["Portaqor:AccessPaths:account:Target"] = "smp_case",
                ["Portaqor:AccessPaths:account:Steps:0:To"] = "account",
                ["Portaqor:AccessPaths:account:Steps:0:Via"] = "parentcustomerid",
                ["Portaqor:AccessPaths:account:Steps:1:To"] = "smp_case",
                ["Portaqor:AccessPaths:account:Steps:1:Via"] = "smp_accountid",
                ["Portaqor:AccessPaths:account:Allows:0"] = "read",
                ["Portaqor:AccessPaths:account:Allows:1"] = "write",
                ["Portaqor:AccessPaths:account:Allows:2"] = "append",
            };
            if (actAs is not null) settings[$"Portaqor:Sites:{portal}:ActAs"] = actAs;
            var product = await Product.StartAsync(
                postgres,
                p =>
                {
                    p.Files("case.files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All).Accepts(10, ".txt");
                    p.Files("path.files", "smp_case").Allow(Rule.Path("account")).Notes(Rule.Path("account")).Can(FileActions.All).Accepts(10, ".txt");
                },
                new ProductOptions
                {
                    Mirage = new MirageSites(environment, portal),
                    Settings = settings,
                });
            return new MirageWorld(product, environment, portal);
        }

        public Guid ContactId(string name) => environment.Main.Contacts[name];

        public async Task<PageAnswer> RunAsync(string operation, string contact, object input, (string Name, byte[] Content)? file = null)
        {
            if (!_tokens.TryGetValue(contact, out var token)) _tokens[contact] = token = await environment.TokenAsync(contact, portal);
            var content = file is var (name, bytes) ? NoteWorld.Form(input, name, new ByteArrayContent(bytes)) : NoteWorld.Json(input);
            using var response = await _http.SendAsync(NoteWorld.Request(product.Url, environment.Portal(portal).Origin, token, $"operations/{operation}", content, portal), Token);
            return await PageAnswer.ReadAsync(response);
        }

        /// <summary>A note with its content, read without Portaqor.</summary>
        public async Task<JsonElement> NoteAsync(Guid id) => await _dataverse.GetFromJsonAsync<JsonElement>(
            $"annotations({id:D})?$select=subject,notetext,filename,mimetype,filesize,documentbody,_objectid_value,versionnumber", Token);

        public Task<List<JsonElement>> NotesAsync() => RowsAsync(_dataverse, "annotations?$select=subject,notetext,filename,mimetype,filesize,documentbody,versionnumber");

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            _dataverse.Dispose();
            await product.DisposeAsync();
        }
    }
}
