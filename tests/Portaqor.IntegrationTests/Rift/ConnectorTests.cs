using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>The data of the example in the definition.</summary>
public sealed record FlowOrder(string Number, string? EventId = null);

/// <summary>
/// The definition of the Power Automate connector in <c>deploy/power-automate</c> matches the service. Every request here is built from the definition
/// alone: address, headers, content type and body. With the API key it is what the connector sends; with an access token it is what the HTTP action of
/// a flow sends.
/// </summary>
public sealed class ConnectorTests(PostgresFixture postgres) : IDisposable
{
    private const string Key = "flow-key-0123456789-0123456789-0123456789";
    private const string Audience = "api://portaqor";
    private const string Client = "10000000-0000-0000-0000-00000000000f";
    private const string Path202 = "202";

    private static readonly string Folder = Repository.PathOf("deploy", "power-automate");
    private static readonly JsonObject Definition = JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "portaqor.swagger.json")))!.AsObject();

    private readonly RSA _issuer = RSA.Create(2048);
    private readonly string _keys = Directory.CreateTempSubdirectory("pq-connector-").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static JsonObject Operation => Definition["paths"]!["/v1/hooks/{caller}/{event}"]!["post"]!.AsObject();

    private static IEnumerable<JsonObject> Parameters => Operation["parameters"]!.AsArray().Select(parameter => parameter!.AsObject());

    private static IEnumerable<string> Statuses => Operation["responses"]!.AsObject().Select(response => response.Key);

    public void Dispose()
    {
        _issuer.Dispose();
        Directory.Delete(_keys, recursive: true);
    }

    [Fact]
    public void The_definition_keeps_the_rules_of_a_custom_connector()
    {
        // OpenAPI 2.0, under 1 MB, and header names in ASCII: what Power Automate asks of an imported definition.
        Assert.Equal("2.0", (string?)Definition["swagger"]);
        Assert.InRange(new FileInfo(Path.Combine(Folder, "portaqor.swagger.json")).Length, 1, 1_000_000);
        Assert.NotEmpty((string)Definition["info"]!["title"]!);
        Assert.NotEmpty((string)Definition["info"]!["version"]!);
        Assert.Equal(["https"], Definition["schemes"]!.AsArray().Select(scheme => (string)scheme!));

        var operations = Definition["paths"]!.AsObject().SelectMany(path => path.Value!.AsObject().Select(method => (path.Key, Operation: method.Value!.AsObject()))).ToList();
        Assert.Equal(operations.Count, operations.Select(entry => (string)entry.Operation["operationId"]!).Distinct().Count());
        foreach (var (path, operation) in operations)
        {
            var parameters = operation["parameters"]!.AsArray().Select(parameter => parameter!.AsObject()).ToList();
            Assert.Equal(
                path.Split('/').Where(segment => segment.StartsWith('{')).Select(segment => segment.Trim('{', '}')),
                parameters.Where(parameter => (string)parameter["in"]! == "path" && (bool)parameter["required"]!).Select(parameter => (string)parameter["name"]!));
            Assert.InRange(parameters.Count(parameter => (string)parameter["in"]! == "body"), 0, 1);
            Assert.All(parameters.Where(parameter => (string)parameter["in"]! != "body"), parameter => Assert.NotNull(parameter["type"]));
            Assert.All(operation["responses"]!.AsObject(), response => Assert.NotEmpty((string)response.Value!["description"]!));
        }

        var security = Definition["securityDefinitions"]!.AsObject();
        Assert.All(Definition["security"]!.AsArray().SelectMany(entry => entry!.AsObject()), use => Assert.True(security.ContainsKey(use.Key)));
        Assert.All(security, scheme => Assert.Equal("apiKey", (string?)scheme.Value!["type"]));
        Assert.All(security.Select(scheme => (string)scheme.Value!["name"]!).Concat(Parameters.Where(parameter => (string)parameter["in"]! == "header").Select(parameter => (string)parameter["name"]!)),
            header => Assert.Matches("^[A-Za-z0-9-]+$", header));
    }

    [Fact]
    public async Task The_request_of_the_connector_with_an_API_key_reaches_the_handler()
    {
        var handled = new List<FlowOrder>();
        await using var world = await StartAsync(handled);

        var caller = (string)Parameters.Single(parameter => (string)parameter["name"]! == "caller")["x-example"]!;
        var name = (string)Parameters.Single(parameter => (string)parameter["name"]! == "event")["x-example"]!;
        var first = await SendAsync(world, caller, name, (KeyHeader, Key));
        var again = await SendAsync(world, caller, name, (KeyHeader, Key));

        Assert.Equal((Path202, Path202), (first.Status, again.Status));
        Assert.Equal(first.Reference, again.Reference);
        await world.WaitForJobsAsync("succeeded", 1);
        var order = Assert.Single(handled);
        Assert.Equal(("A-1", "flow-run-0001"), (order.Number, order.EventId));
    }

    [Fact]
    public async Task The_request_of_the_HTTP_action_with_an_access_token_reaches_the_handler()
    {
        var handled = new List<FlowOrder>();
        await using var world = await StartAsync(handled);

        var answer = await SendAsync(world, "flowapp", "order.changed", ("Authorization", $"Bearer {AccessToken()}"));

        Assert.Equal(Path202, answer.Status);
        await world.WaitForJobsAsync("succeeded", 1);
        Assert.Single(handled);
    }

    [Fact]
    public async Task The_event_ID_can_come_from_the_header_of_the_definition()
    {
        await using var world = await StartAsync([]);
        var header = Parameters.Single(parameter => (string)parameter["in"]! == "header");
        var (name, example) = ((string)header["name"]!, (string)header["x-example"]!);

        var first = await SendAsync(world, "flow", "order.closed", (KeyHeader, Key), (name, example));
        var again = await SendAsync(world, "flow", "order.closed", (KeyHeader, Key), (name, example));
        var other = await SendAsync(world, "flow", "order.closed", (KeyHeader, Key), (name, "flow-run-0002"));

        Assert.Equal(first.Reference, again.Reference);
        Assert.NotEqual(first.Reference, other.Reference);
    }

    [Fact]
    public async Task Refusals_are_among_the_answers_that_the_definition_names()
    {
        await using var world = await StartAsync([], new() { ["Portaqor:Callers:flow:BodyKb"] = "1", ["Portaqor:Callers:flow:PerMinute"] = "1" });

        var wrongKey = await SendAsync(world, "flow", "order.changed", (KeyHeader, new string('x', 40)));
        var unknown = await SendAsync(world, "flow", "order.unknown", (KeyHeader, Key));
        var noNumber = await SendAsync(world, "flow", "order.changed", """{"eventId":"e"}""", (KeyHeader, Key));
        var large = await SendAsync(world, "flow", "order.changed", $$"""{"number":"{{new string('a', 2000)}}","eventId":"e"}""", (KeyHeader, Key));
        await SendAsync(world, "flow", "order.changed", (KeyHeader, Key));
        var tooMany = await SendAsync(world, "flow", "order.changed", (KeyHeader, Key));

        Assert.Equal(["401", "401", "400", "413", "503"], new[] { wrongKey, unknown, noNumber, large, tooMany }.Select(answer => answer.Status));
        Assert.All(new[] { wrongKey, unknown, noNumber, large, tooMany }, answer => Assert.Contains(answer.Status, Statuses));
        Assert.NotNull(tooMany.RetryAfter);
    }

    private static string KeyHeader => (string)Definition["securityDefinitions"]!["api_key"]!["name"]!;

    private static Task<Answered> SendAsync(RiftWorld world, string caller, string @event, params (string Name, string Value)[] headers) =>
        SendAsync(world, caller, @event, Parameters.Single(parameter => (string)parameter["in"]! == "body")["schema"]!["example"]!.ToJsonString(), headers);

    /// <summary>The request that the definition describes, with the given values.</summary>
    private static async Task<Answered> SendAsync(RiftWorld world, string caller, string @event, string body, params (string Name, string Value)[] headers)
    {
        var path = Definition["paths"]!.AsObject().Single().Key;
        var method = Definition["paths"]![path]!.AsObject().Single().Key;
        var address = ((string)Definition["basePath"]!).TrimEnd('/') + path.Replace("{caller}", Uri.EscapeDataString(caller), StringComparison.Ordinal)
            .Replace("{event}", Uri.EscapeDataString(@event), StringComparison.Ordinal);

        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var request = new HttpRequestMessage(new HttpMethod(method.ToUpperInvariant()), new Uri(world.Product.Url, address))
        {
            Content = new StringContent(body, Encoding.UTF8, (string)Definition["consumes"]!.AsArray().Single()!),
        };
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        using var response = await client.SendAsync(request, Token);

        var status = ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains(response.Content.Headers.ContentType?.MediaType, Definition["produces"]!.AsArray().Select(type => (string)type!));
        string? reference = null;
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!.AsObject();
            // Exactly the members that the definition gives to later steps of a flow.
            Assert.Equal(Operation["responses"]![Path202]!["schema"]!["properties"]!.AsObject().Select(member => member.Key), answer.Select(member => member.Key));
            reference = (string)answer["reference"]!;
        }

        return new Answered(status, reference, response.Headers.RetryAfter?.Delta);
    }

    private Task<RiftWorld> StartAsync(List<FlowOrder> handled, Dictionary<string, string?>? settings = null)
    {
        var publicKey = Path.Combine(_keys, "issuer.pem");
        File.WriteAllText(publicKey, _issuer.ExportSubjectPublicKeyInfoPem());
        var all = new Dictionary<string, string?>
        {
            ["Portaqor:Callers:flow:KeyHashes:0"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))}",
            ["Portaqor:Callers:flowapp:Issuer"] = "urn:own-issuer",
            ["Portaqor:Callers:flowapp:Audience"] = Audience,
            ["Portaqor:Callers:flowapp:ClientIds:0"] = Client,
            ["Portaqor:Callers:flowapp:PublicKeys:0"] = publicKey,
        };
        foreach (var (name, value) in settings ?? []) all[name] = value;

        return RiftWorld.StartAsync(postgres, p =>
        {
            // As the guide of the connector registers it.
            var flow = p.Caller("flow", CallerSignIn.ApiKey("x-api-key"));
            flow.Event<FlowOrder>("order.changed").EventId(order => order.EventId).Handle((_, order, _) =>
            {
                lock (handled) handled.Add(order);
                return Task.CompletedTask;
            });
            flow.Event<FlowOrder>("order.closed").EventIdHeader("x-event-id").Handle((_, _, _) => Task.CompletedTask);
            p.Caller("flowapp", CallerSignIn.OAuth()).Event<FlowOrder>("order.changed").EventId(order => order.EventId).Handle((_, order, _) =>
            {
                lock (handled) handled.Add(order);
                return Task.CompletedTask;
            });
        }, all, runsJobs: true);
    }

    private string AccessToken() => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = "urn:own-issuer",
        Audience = Audience,
        Expires = DateTime.UtcNow.AddMinutes(5),
        Claims = new Dictionary<string, object> { ["azp"] = Client },
        SigningCredentials = new SigningCredentials(new RsaSecurityKey(_issuer), SecurityAlgorithms.RsaSha256),
    });

    private sealed record Answered(string Status, string? Reference, TimeSpan? RetryAfter);
}
