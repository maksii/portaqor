using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Portaqor.TestKit;

/// <summary>One portal of the simulated environment.</summary>
/// <param name="Origin">Address of the site.</param>
/// <param name="Issuer">Issuer in its tokens.</param>
/// <param name="ClientId">Registered client ID.</param>
/// <param name="WebsiteId">ID of the website row.</param>
/// <param name="PublicKey">Address of the public signing key.</param>
/// <param name="PublicKeys">Both public keys, <c>a</c> and <c>b</c>, of a portal that can change its key. Only <c>field</c> can.</param>
/// <param name="DataModel"><c>standard</c> or <c>enhanced</c>.</param>
/// <param name="EnhancedAuthorization">True when Dataverse enforces the permissions of mapped users.</param>
public sealed record MiragePortal(Uri Origin, string Issuer, string ClientId, Guid WebsiteId, Uri PublicKey, IReadOnlyDictionary<string, string>? PublicKeys,
    string DataModel, bool EnhancedAuthorization);

/// <summary>One Dataverse organization of the simulated environment.</summary>
/// <param name="TenantId">Entra tenant.</param>
/// <param name="OrganizationId">Organization ID.</param>
/// <param name="Dataverse">Address of the organization.</param>
/// <param name="ManagedIdentity">Address that gives tokens to applications.</param>
/// <param name="StaffAuthority">Entra authority for staff, over TLS.</param>
/// <param name="CertificateAuthority">Address of the certificate that signs the TLS certificate.</param>
/// <param name="Identities">Client IDs by name: <c>pages</c>, <c>jobs</c>, <c>staffcheck</c>, <c>noimpersonation</c>, <c>setup</c>.</param>
/// <param name="AdminClientId">Client ID of the administration page.</param>
/// <param name="Staff">Entra object IDs by name.</param>
/// <param name="Contacts">Contact IDs by name.</param>
/// <param name="Portals">Portals by name.</param>
public sealed record MirageOrganization(Guid TenantId, Guid OrganizationId, Uri Dataverse, Uri ManagedIdentity, Uri StaffAuthority, Uri CertificateAuthority,
    IReadOnlyDictionary<string, Guid> Identities, string? AdminClientId, IReadOnlyDictionary<string, Guid> Staff, IReadOnlyDictionary<string, Guid> Contacts,
    IReadOnlyDictionary<string, MiragePortal> Portals);

/// <summary>
/// The running sample environment: portals and Dataverse organizations simulated by Mirage. Mirage is a separate program that is started, never
/// linked. Names of contacts, portals and roles are those of <c>samples/environment</c>.
/// </summary>
public sealed class MirageEnvironment : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _work;
    private readonly List<string> _output = [];
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    private Uri _control = null!;

    private MirageEnvironment(Process process, string work)
    {
        _process = process;
        _work = work;
    }

    /// <summary>Organizations by name: <c>main</c> and, when asked for, <c>second</c>.</summary>
    public IReadOnlyDictionary<string, MirageOrganization> Organizations { get; private set; } = new Dictionary<string, MirageOrganization>();

    /// <summary>The first organization.</summary>
    public MirageOrganization Main => Organizations["main"];

    /// <summary>Address of the backend that the portals and the staff application know. Nothing listens there.</summary>
    public Uri Backend { get; private set; } = null!;

    /// <summary>What the simulator printed.</summary>
    public IReadOnlyList<string> Output
    {
        get
        {
            lock (_output) return [.. _output];
        }
    }

    /// <summary>Path of Paqvilo from <c>PORTAQOR_PAQVILO</c> or the package installed by <c>eng/install-paqvilo.sh</c>.</summary>
    internal static string? FindPaqvilo()
    {
        if (Environment.GetEnvironmentVariable("PORTAQOR_PAQVILO") is not { Length: > 0 } path)
            return Repository.FindAbove(".portaqor/simulator/node_modules/paqvilo/bin/paqvilo.mjs");
        // Test runners can change the working directory to the assembly folder.
        if (!Path.IsPathRooted(path) && !File.Exists(path)) path = Repository.PathOf(path);
        return File.Exists(path) ? path : null;
    }

    /// <summary>Starts an environment on free ports and waits until it is ready.</summary>
    /// <param name="paqvilo">Path of <c>paqvilo.mjs</c>.</param>
    /// <param name="organizations">Which organizations.</param>
    /// <param name="page">An HTML file that every portal then has at <c>/my-page</c>.</param>
    /// <param name="recordFilterDelaySeconds">
    /// How long a portal with enhanced authorization keeps its security roles and record filters after a permission or a role changed, as a real one does for
    /// some minutes. 0 applies a change at once.
    /// </param>
    public static async Task<MirageEnvironment> StartAsync(string paqvilo, string organizations = "main,second", string? page = null, int recordFilterDelaySeconds = 0)
    {
        for (var attempt = 1; ; attempt++)
        {
            var environment = await TryStartAsync(paqvilo, organizations, page, recordFilterDelaySeconds);
            // Another program can take a port between the choice and the start. Then everything ends at once.
            if (environment is not null) return environment;
            if (attempt == 3) throw new InvalidOperationException("The ports of Mirage were taken three times.");
        }
    }

    private static async Task<MirageEnvironment?> TryStartAsync(string paqvilo, string organizations, string? page, int recordFilterDelaySeconds)
    {
        var work = Directory.CreateTempSubdirectory("pq-mirage-").FullName;
        var start = new ProcessStartInfo("node")
        {
            ArgumentList =
            {
                Repository.PathOf("samples", "environment", "mirage", "start.mjs"), "--ports", "auto", "--organizations", organizations, "--work", work, "--paqvilo", paqvilo,
            },
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        if (page is not null) start.Environment["SAMPLE_PAGE"] = page;
        start.Environment["SAMPLE_RECORD_FILTER_DELAY"] = recordFilterDelaySeconds > 0 ? recordFilterDelaySeconds.ToString(CultureInfo.InvariantCulture) : "";
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) start.KillOnParentExit = true;
        var environment = new MirageEnvironment(new Process { StartInfo = start }, work);
        environment._process.OutputDataReceived += (_, line) => environment.Keep(line.Data);
        environment._process.ErrorDataReceived += (_, line) => environment.Keep(line.Data);
        environment._process.Start();
        // Mirage stops answering when it inherits the input of a test runner.
        environment._process.StandardInput.Close();
        environment._process.BeginOutputReadLine();
        environment._process.BeginErrorReadLine();

        // The file appears when every portal and organization answers.
        var file = Path.Combine(work, "environment.json");
        for (var watch = Stopwatch.StartNew(); watch.Elapsed < TimeSpan.FromMinutes(4) && !environment._process.HasExited; await Task.Delay(100))
        {
            if (!File.Exists(file)) continue;
            var description = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
            environment._control = new Uri((string)description["control"]!);
            environment.Backend = new Uri((string)description["backend"]!);
            environment.Organizations = description["organizations"].Deserialize<Dictionary<string, MirageOrganization>>(JsonSerializerOptions.Web)!;
            return environment;
        }
        await environment.DisposeAsync();
        var lines = environment.Output;
        return lines.Any(PortTaken) ? null
            : throw new InvalidOperationException($"Mirage did not become ready:\n{string.Join('\n', lines.TakeLast(30))}");
    }

    private static bool PortTaken(string line)
    {
        if (line.Contains("EADDRINUSE", StringComparison.Ordinal)) return true;
        // Paqvilo 1.0 reports a busy listener as MIRAGE_FAILED, the same code as other startup failures.
        if (!line.Contains("MIRAGE_FAILED", StringComparison.Ordinal)) return false;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject root || root["ok"]?.GetValueKind() != JsonValueKind.False
                || root["error"] is not JsonObject error || error["code"]?.ToString() != "MIRAGE_FAILED"
                || error["message"] is not JsonValue message || !message.TryGetValue<string>(out var text)) return false;

            const string prefix = "Port ";
            var end = text.IndexOf(" is already in use.", StringComparison.Ordinal);
            return end > prefix.Length && text.StartsWith(prefix, StringComparison.Ordinal)
                && ushort.TryParse(text.AsSpan(prefix.Length, end - prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port != 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void Keep(string? line)
    {
        if (line is null) return;
        lock (_output) _output.Add(line);
    }

    // ------------------------------------------------------------------------------------------------ portals

    private (MirageOrganization Organization, MiragePortal Portal) Find(string portal)
    {
        foreach (var organization in Organizations.Values)
            if (organization.Portals.TryGetValue(portal, out var found)) return (organization, found);
        throw new ArgumentException($"There is no portal '{portal}'.");
    }

    /// <summary>A portal by name.</summary>
    public MiragePortal Portal(string name) => Find(name).Portal;

    /// <summary>The public signing key of a portal, as PEM.</summary>
    public Task<string> PublicKeyAsync(string portal) => _http.GetStringAsync(Portal(portal).PublicKey);

    /// <summary>Signs a contact in without a browser and returns the value for a <c>Cookie</c> header.</summary>
    public async Task<string> SignInAsync(string contact, string portal) => (string)(await CommandAsync("cookie", contact, portal))!;

    /// <summary>The answer of the portal's token address, for a contact or for a visitor who is not signed in.</summary>
    public async Task<HttpResponseMessage> RequestTokenAsync(string? contact, string portal, IReadOnlyDictionary<string, string>? parameters = null)
    {
        var site = Portal(portal);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(site.Origin, "/_services/auth/token"))
        {
            Content = new FormUrlEncodedContent(parameters ?? new Dictionary<string, string>
            {
                ["client_id"] = site.ClientId, ["response_type"] = "token", ["state"] = "test", ["nonce"] = Guid.NewGuid().ToString("N")[..16],
            }),
        };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        if (contact is not null) request.Headers.Add("Cookie", await SignInAsync(contact, portal));
        return await _http.SendAsync(request);
    }

    /// <summary>The portal's token for a contact.</summary>
    public async Task<string> TokenAsync(string contact, string portal)
    {
        using var response = await RequestTokenAsync(contact, portal);
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadAsStringAsync()).Trim();
        return token.Length > 0 ? token : throw new InvalidOperationException($"{portal} gave no token for {contact}.");
    }

    // ------------------------------------------------------------------------------------------------ Dataverse

    /// <summary>A client of the Web API that signs in as an application. Addresses are relative to <c>/api/data/v9.2/</c>.</summary>
    public HttpClient Client(string identity = "setup", string organization = "main") =>
        new(new IdentityHandler(this, identity, organization)) { BaseAddress = new Uri(Organizations[organization].Dataverse, "/api/data/v9.2/") };

    /// <summary>A token of Dataverse for an application, such as <c>pages</c> or <c>jobs</c>.</summary>
    public async Task<string> ApplicationTokenAsync(string identity, string organization = "main", CancellationToken cancellationToken = default)
    {
        var place = Organizations[organization];
        var resource = Uri.EscapeDataString(place.Dataverse.GetLeftPart(UriPartial.Authority));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{place.ManagedIdentity}?api-version=2018-02-01&resource={resource}&client_id={place.Identities[identity]:D}") { Headers = { { "Metadata", "true" } } };
        using var response = await _http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return (string)(await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken))!["access_token"]!;
    }

    private sealed class IdentityHandler(MirageEnvironment mirage, string identity, string organization) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        private string? _token;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _token ??= await mirage.ApplicationTokenAsync(identity, organization, cancellationToken);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            return await base.SendAsync(request, cancellationToken);
        }
    }

    // ------------------------------------------------------------------------------------------------ administration

    /// <summary>Gives a contact a web role. Portal and Dataverse see it at once.</summary>
    public Task GrantAsync(string contact, string portal, string role) => CommandAsync("grant", contact, portal, role);

    /// <summary>Takes a web role from a contact.</summary>
    public Task RevokeAsync(string contact, string portal, string role) => CommandAsync("revoke", contact, portal, role);

    /// <summary>Changes rights of a table permission, such as <c>{"read":false}</c>. Null restores the original.</summary>
    public Task SetPermissionAsync(string portal, string permission, string? changes = null) =>
        CommandAsync("permission", portal, permission, changes is null ? null : JsonNode.Parse(changes));

    /// <summary>Makes sure that a contact has a mapped Dataverse user on a portal with enhanced authorization, and returns the ID of that user.</summary>
    /// <param name="contact">Name of the contact.</param>
    /// <param name="portal">Name of the portal.</param>
    /// <param name="website">True fills the website of the mapping, false empties it, null leaves it.</param>
    public async Task<Guid> MapUserAsync(string contact, string portal, bool? website = null) =>
        Guid.Parse((string)(await CommandAsync("mapping", contact, portal, website is null ? null : website.Value ? "filled" : "empty"))!["user"]!);

    /// <summary>Lets the portal <c>field</c> sign with its key <c>a</c> or <c>b</c>, as after a certificate was replaced.</summary>
    public Task UseSigningKeyAsync(string portal, string key) => CommandAsync("signing-key", portal, key);

    /// <summary>Gives every application 429 after this many requests in five minutes. Null removes the limit.</summary>
    public Task ThrottleAsync(int? requests, string organization = "main") => CommandAsync("throttle", requests is null ? "off" : requests, organization);

    /// <summary>
    /// Lets Dataverse post every create, update and delete of a table to a loopback address. The header with the key is <c>x-portaqor-key: invented-webhook-key-for-tests-only</c>.
    /// </summary>
    public Task AddWebhookAsync(Uri url, string table = "smp_case", string organization = "main") => CommandAsync("webhook", url.ToString(), table, organization);

    /// <summary>Registers all webhooks of the sample at <c>/v1/hooks/dataverse/…</c> of a backend.</summary>
    public Task AddSampleWebhooksAsync(Uri backend, string organization = "main") => CommandAsync("webhooks", backend.ToString().TrimEnd('/'), organization);

    /// <summary>Restores rows, roles and permissions, and removes webhooks, the request limit and faults. Keys, sessions and users stay.</summary>
    public Task ResetAsync() => CommandAsync("reset");

    /// <summary>Starts all organizations again from scratch. Nobody is signed in afterwards.</summary>
    public Task RestartAsync() => CommandAsync("restart");

    /// <summary>Runs any command of <c>samples/environment/tools.mjs</c> and returns its result.</summary>
    public async Task<JsonNode?> CommandAsync(string command, params JsonNode?[] arguments)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_control, command)) { Content = JsonContent.Create(new JsonArray(arguments)), Headers = { { "X-Sample", "1" } } };
        // A restart takes some time.
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        using var response = await _http.SendAsync(request, limit.Token);
        var text = await response.Content.ReadAsStringAsync(limit.Token);
        return response.IsSuccessStatusCode ? JsonNode.Parse(text) : throw new InvalidOperationException($"{command}: {text}\n{string.Join('\n', Output.TakeLast(15))}");
    }

    /// <summary>
    /// Stops every process of Mirage in the middle of whatever it does, as a paused container: connections stay open, new ones are accepted, and
    /// nothing answers. Dispose the result to let them go on. Nothing else of this environment works in between.
    /// </summary>
    public IDisposable Freeze() => new Frozen(ProcessFreezer.Tree(_process.Id));

    private sealed class Frozen : IDisposable
    {
        private readonly Process[] _processes;
        private int _isResumed;

        public Frozen(Process[] processes)
        {
            _processes = processes;
            foreach (var process in processes) ProcessFreezer.Freeze(process);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isResumed, 1) != 0) return;
            foreach (var process in _processes)
            {
                ProcessFreezer.Resume(process);
                process.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync();
        _process.Dispose();
        _http.Dispose();
        try
        {
            Directory.Delete(_work, recursive: true);
        }
        catch (IOException)
        {
            // A virus scanner can hold a file for a moment. The folder is temporary anyway.
        }
    }
}
