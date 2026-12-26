using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>
/// The whole product with a Dataverse that has cases with files. Ada and Bob see the same cases through their account, Eve sees none of them.
/// <c>case.files</c> asks the portal's permissions on notes, and <c>path.files</c> an access path about the record.
/// </summary>
internal sealed class NoteWorld : IAsyncDisposable
{
    public const string FirstPart = "Note created on 1/2/2026 3:04:05 PM by Somebody";

    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(2) };
    private readonly FakePortal _portal;

    private NoteWorld(FakeDataverse dataverse, FakePortal portal, PowerPagesSite site)
    {
        (Dataverse, _portal, Site) = (dataverse, portal, site);
        // Otherwise a jump ends every token.
        portal.Time = Time;
    }

    public FakeDataverse Dataverse { get; }

    public PowerPagesSite Site { get; }

    public Product Product { get; private set; } = null!;

    /// <summary>The clock of the product. A test can let it jump.</summary>
    public JumpingTime Time { get; } = new();

    public Guid Ada { get; private set; }

    public Guid Bob { get; private set; }

    public Guid Eve { get; private set; }

    /// <summary>A case of Ada's and Bob's account.</summary>
    public Guid Case { get; private set; }

    /// <summary>Another one of the same account.</summary>
    public Guid OtherCase { get; private set; }

    /// <summary>Gives everybody the cases of the account.</summary>
    public Guid CasePermission { get; private set; }

    /// <summary>Gives everybody the notes of these cases. Empty when the world has none.</summary>
    public Guid NotePermission { get; private set; }

    public static async Task<NoteWorld> StartAsync(
        PostgresFixture postgres, DataModel model = DataModel.Standard, bool isEnhanced = false, bool withNotePermission = true, int maxMb = 3, string[]? extensions = null, IFileScanner? scanner = null, string? database = null,
        Action<NoteWorld>? prepare = null, Action<PortaqorBuilder>? register = null,
        string? environment = null, string? actAs = null, string changedFor = "smp_changedfor", Action<IServiceCollection>? services = null,
        params (string Key, string Value)[] settings)
    {
        var dataverse = await new FakeDataverse("main").StartAsync();
        dataverse.Table("smp_Case", t => t.Lookup("smp_AccountId", "account", "smp_account_smp_case").Notes(), name: "smp_Title");
        dataverse.Table("smp_Task", t => t.Lookup("smp_AccountId", "account", "smp_account_smp_task").Notes(), name: "smp_Name");
        dataverse.Tables["annotation"].Text("smp_UploadedFor").Text("smp_ChangedFor");
        var world = new NoteWorld(dataverse, await new FakePortal().StartAsync(), dataverse.Site("customers", model, enhancedAuthorization: isEnhanced ? 3 : 0));
        try
        {
            world.Fill(withNotePermission, isEnhanced);
            if (isEnhanced)
            {
                foreach (var contact in (Guid[])[world.Ada, world.Bob, world.Eve]) world.Site.MapUser(contact);
            }

            prepare?.Invoke(world);
            string[] accepted = extensions ?? [".pdf", ".txt", ".html", ".svg", ".js"];
            world.Product = await Product.StartAsync(
                postgres,
                p =>
                {
                    p.Files("case.files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All).Accepts(maxMb, accepted);
                    p.Files("path.files", "smp_case").Allow(Rule.Path("account")).Notes(Rule.Path("account")).Can(FileActions.All).Accepts(maxMb, accepted);
                    p.StampOriginator("annotation", "smp_uploadedfor", changedFor);
                    register?.Invoke(p);
                },
                new ProductOptions
                {
                    Database = database,
                    Sites = [new ProductSite("customers", dataverse, world.Site, world._portal, isEnhanced ? "Enhanced" : "Standard", actAs)],
                    EnvironmentName = environment ?? Microsoft.Extensions.Hosting.Environments.Production,
                    Settings = new Dictionary<string, string?>(settings.Select(setting => KeyValuePair.Create($"Portaqor:{setting.Key}", (string?)setting.Value)))
                    {
                        ["Portaqor:AccessPaths:account:Target"] = "smp_case",
                        ["Portaqor:AccessPaths:account:Steps:0:To"] = "account",
                        ["Portaqor:AccessPaths:account:Steps:0:Via"] = "parentcustomerid",
                        ["Portaqor:AccessPaths:account:Steps:1:To"] = "smp_case",
                        ["Portaqor:AccessPaths:account:Steps:1:Via"] = "smp_accountid",
                        ["Portaqor:AccessPaths:account:Allows:0"] = "read",
                        ["Portaqor:AccessPaths:account:Allows:1"] = "write",
                        ["Portaqor:AccessPaths:account:Allows:2"] = "append",
                    },
                    Services = all =>
                    {
                        all.AddSingleton<TimeProvider>(world.Time);
                        if (scanner is not null) all.AddSingleton(scanner);
                        services?.Invoke(all);
                    },
                });
            return world;
        }
        catch
        {
            await world.DisposeAsync();
            throw;
        }
    }

    /// <summary>Calls an action, for example <c>list</c>.</summary>
    public async Task<PageAnswer> RunAsync(string action, Guid contact, object input, (string Name, byte[] Content)? file = null, string set = "case.files", CancellationToken? aborted = null)
    {
        HttpContent? content = file is var (name, bytes) ? Form(input, name, new ByteArrayContent(bytes)) : null;
        using var response = await SendAsync(action, contact, content ?? Json(input), set, aborted);
        return await PageAnswer.ReadAsync(response);
    }

    /// <summary>The same, and the body of the answer is still to be read.</summary>
    public Task<HttpResponseMessage> SendAsync(string action, Guid contact, HttpContent content, string set = "case.files", CancellationToken? aborted = null) =>
        PostAsync($"operations/{set}.{action}", contact, content, aborted);

    public Task<HttpResponseMessage> PostAsync(string path, Guid contact, HttpContent content, CancellationToken? aborted = null) => _http.SendAsync(
        Request(Product.Url, _portal.Url, _portal.Token(contact), path, content), HttpCompletionOption.ResponseHeadersRead, aborted ?? TestContext.Current.CancellationToken);

    /// <summary>The same call for another instance.</summary>
    public HttpRequestMessage Request(Uri product, Guid contact, string path, HttpContent content) => Request(product, _portal.Url, _portal.Token(contact), path, content);

    public static HttpRequestMessage Request(Uri product, Uri portal, string token, string path, HttpContent content, string site = "customers")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(product, $"/v1/{site}/{path}")) { Content = content };
        request.Headers.Add("Origin", portal.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Portaqor-Client", "1.0.0");
        request.Headers.Add("Idempotency-Key", PageWorld.NewKey());
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    public Task<PageAnswer> UploadAsync(Guid contact, string name, byte[] content, string set = "case.files") => RunAsync("upload", contact, new { recordId = Case }, (name, content), set);

    /// <summary>The names of the files that a contact sees.</summary>
    public async Task<string[]> NamesAsync(Guid contact, Guid? record = null, string set = "case.files")
    {
        var answer = await RunAsync("list", contact, new { recordId = record ?? Case }, set: set);
        Assert.True(answer.Status == 200, answer.Text + Product.Logs);
        return [.. answer.Json.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("name").GetString()!).Order(StringComparer.Ordinal)];
    }

    /// <summary>Adds a note as staff or the portal would.</summary>
    public Guid Note(string name, string text = "*WEB*", string? subject = null, Guid? of = null, string table = "smp_case", bool isDocument = true) => Dataverse.Add("annotation", new
    {
        subject = subject ?? "From staff", notetext = text, filename = name, mimetype = "application/pdf", isdocument = isDocument,
        // Dataverse makes a document of every note that has content.
        documentbody = isDocument ? Convert.ToBase64String(TestContent.Pdf(100)) : null, objectid = new Reference(table, of ?? Case),
    });

    public static string By(Guid contact, string end = "") => $"{FirstPart} [contact:{contact:D}]{end}";

    /// <summary>Everything stored about a note, to see that nothing has changed.</summary>
    public string Dump(Guid note) => Dataverse.Find("annotation", note) is { } row
        ? string.Join('|', ((string[])["subject", "notetext", "filename", "mimetype", "documentbody", "versionnumber"]).Select(name => row[name])) : "deleted";

    /// <summary>Notes in Dataverse, and temporary files in PostgreSQL.</summary>
    public async Task<(int Notes, long Files)> CountAsync() => (Dataverse.Rows("annotation").Count, await QueryAsync<long>("SELECT count(*) FROM portaqor.temporary_file"));

    public async Task<T> QueryAsync<T>(string sql)
    {
        await using var source = Npgsql.NpgsqlDataSource.Create(Product.Database);
        await using var command = source.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    public static HttpContent Json(object input) => new StringContent(JsonSerializer.Serialize(input, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");

    public static MultipartFormDataContent Form(object input, string name, HttpContent file) => new() { { Json(input), "input", "blob" }, { file, "file", name } };

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        if (Product is not null) await Product.DisposeAsync();
        await _portal.DisposeAsync();
        await Dataverse.DisposeAsync();
    }

    private void Fill(bool withNotePermission, bool isEnhanced)
    {
        var (own, foreign) = (Dataverse.Add("account", new { name = "North" }), Dataverse.Add("account", new { name = "South" }));
        Ada = Person("Ada", own);
        Bob = Person("Bob", own);
        Eve = Person("Eve", foreign);
        Case = Dataverse.Add("smp_case", new { smp_title = "Pump", smp_accountid = own });
        OtherCase = Dataverse.Add("smp_case", new { smp_title = "Valve", smp_accountid = own });
        CasePermission = Site.Permission("Cases", "smp_case", Scope.Account, isEnhanced ? Rights.Read | Rights.Append | Rights.AppendTo : Rights.Read | Rights.Append, [Site.AuthenticatedUsers], "smp_account_smp_case");
        if (withNotePermission) NotePermission = Site.Permission("Notes of cases", "annotation", Scope.Parent, Rights.All, [], "smp_case_Annotations", CasePermission);

        Guid Person(string name, Guid account) => Dataverse.Add("contact", new { firstname = name, lastname = "Example", parentcustomerid = new Reference("account", account) });
    }
}

/// <summary>The real clock, which a test can move forward. Timers keep their real speed.</summary>
internal sealed class JumpingTime : TimeProvider
{
    private long _ticks;

    public void Jump(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromTicks(Volatile.Read(ref _ticks));

    public override long GetTimestamp() => base.GetTimestamp() + (long)(TimeSpan.FromTicks(Volatile.Read(ref _ticks)).TotalSeconds * TimestampFrequency);
}

/// <summary>A request body without a length whose content is made while it is sent.</summary>
internal sealed class StreamedContent(Stream content) : HttpContent
{
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        await stream.FlushAsync();
        await content.CopyToAsync(stream, 64 * 1024);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
