using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Portaqor.TestKit.Tests;

/// <summary>Compares <see cref="FakePortal"/> and the permission oracle of <see cref="PowerPagesSite"/> with the portals of Mirage.</summary>
[Collection("Mirage")]
public sealed class PortalComparisonTests(MirageFixture mirage)
{
    private static JsonObject Part(string token, int index) =>
        JsonNode.Parse(Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(token.Split('.')[index])))!.AsObject();

    /// <summary>Names and types of a document, without the values.</summary>
    private static string Shape(JsonNode? node) => node switch
    {
        JsonObject json => $"{{{string.Join(",", json.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}:{Shape(p.Value)}"))}}}",
        JsonArray list => $"[{string.Join(",", list.Select(Shape))}]",
        null => "null",
        _ => node.GetValueKind().ToString(),
    };

    [Fact]
    public async Task A_token_has_the_same_fields()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var fake = await new FakePortal("portaqor").StartAsync();
        var real = await environment.TokenAsync("ada", "customers");
        var ours = fake.Create(new PortalContact(environment.Main.Contacts["ada"]), "0123456789abcdef").Sign();

        Assert.Equal(Shape(Part(real, 0)), Shape(Part(ours, 0)));
        Assert.Equal(Shape(Part(real, 1)), Shape(Part(ours, 1)));
        Assert.Equal((string?)Part(real, 1)["sub"], (string?)Part(ours, 1)["sub"]);
        Assert.Equal((long)Part(real, 1)["exp"]! - (long)Part(real, 1)["iat"]!, (long)Part(ours, 1)["exp"]! - (long)Part(ours, 1)["iat"]!);
    }

    [Theory]
    [InlineData("signed in", true, "portaqor", "token", "state", "nonce")]
    [InlineData("client in capitals", true, "PORTAQOR", "token", "state", "nonce")]
    [InlineData("no client", true, "", "token", "state", "nonce")]
    [InlineData("other client", true, "nobody", "token", "state", "nonce")]
    [InlineData("long client", true, "1234567890123456789012345678901234567", "token", "state", "nonce")]
    [InlineData("long state", true, "portaqor", "token", "123456789012345678901", "nonce")]
    [InlineData("long nonce", true, "portaqor", "token", "state", "123456789012345678901")]
    [InlineData("other flow", true, "portaqor", "code", "state", "nonce")]
    [InlineData("signed out", false, "portaqor", "token", "state", "nonce")]
    [InlineData("signed out with a wrong client", false, "nobody", "token", "state", "nonce")]
    public async Task The_token_address_answers_the_same(string name, bool signedIn, string client, string type, string state, string nonce)
    {
        var environment = await mirage.EnvironmentAsync();
        await using var fake = await new FakePortal("portaqor").StartAsync();
        var parameters = new Dictionary<string, string> { ["client_id"] = client, ["response_type"] = type, ["state"] = state, ["nonce"] = nonce };
        using var real = await environment.RequestTokenAsync(signedIn ? "ada" : null, "customers", parameters);

        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, fake.TokenUrl) { Content = new FormUrlEncodedContent(parameters) };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        if (signedIn) request.Headers.Add("Cookie", fake.SignIn(new PortalContact(environment.Main.Contacts["ada"])));
        using var ours = await http.SendAsync(request);

        Assert.True(await DescribeAsync(real) is var expected && await DescribeAsync(ours) == expected, $"{name}\nfake:   {await DescribeAsync(ours)}\nmirage: {expected}");
    }

    private static async Task<string> DescribeAsync(HttpResponseMessage response)
    {
        var body = (await response.Content.ReadAsStringAsync()).Trim();
        var headers = string.Join(' ', new[] { "state", "expires_in" }.Select(h => $"{h}={(response.Headers.TryGetValues(h, out var v) ? v.Single() : "none")}"));
        var content = body.StartsWith('{') ? $"{JsonNode.Parse(body)!["ErrorId"]}" : body.Length == 0 ? "empty"
            : $"token for {Part(body, 1)["aud"]} with {Part(body, 0)["nonce"]}";
        return $"{(int)response.StatusCode} {response.Content.Headers.ContentType} {headers} signed-out={response.Headers.Contains("X-Responded-JSON")} {content}";
    }

    /// <summary>
    /// Every contact reads every table through each portal. The oracle must see the same rows, except where Portaqor is stricter than Power Pages by design:
    /// it wants a role from every level of a chain that lists roles. Bram has only the role of one level for comments, so there the oracle may see less but never more.
    /// </summary>
    [Fact]
    public async Task The_oracle_sees_the_same_rows_as_the_portals()
    {
        var environment = await mirage.EnvironmentAsync();
        var (fake, sites) = await SampleWorld.LoadWithSitesAsync();
        await using var _ = fake;
        using var http = new HttpClient();
        var compared = 0;
        foreach (var (portal, site) in sites)
            foreach (var (contact, id) in environment.Main.Contacts.Where(c => c.Key != "farid"))
            {
                var cookie = await environment.SignInAsync(contact, portal);
                foreach (var table in new[] { "smp_case", "smp_workorder", "smp_order", "smp_comment", "smp_location", "contact", "account" })
                {
                    var key = $"{table}id";
                    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(environment.Portal(portal).Origin, $"/_api/{table}s?$select={key}"));
                    request.Headers.Add("Cookie", cookie);
                    using var response = await http.SendAsync(request);
                    // A table without any permission is refused as a whole.
                    var rows = response.IsSuccessStatusCode
                        ? JsonNode.Parse(await response.Content.ReadAsStringAsync())!["value"]!.AsArray().Select(row => (Guid)row![key]!).ToHashSet() : [];
                    var allowed = site.Allowed(id, Rights.Read, table);
                    if ((portal, contact, table) is ("customers", "bram", "smp_comment")) Assert.Subset(rows, allowed.ToHashSet());
                    else Assert.True(rows.SetEquals(allowed), $"{contact} on {portal}, {table}: Mirage {string.Join(' ', rows.Order())}, oracle {string.Join(' ', allowed.Order())}");
                    compared += rows.Count;
                }
            }
        Assert.True(compared > 50, $"Only {compared} rows were seen.");
        // An inactive contact has nothing, whatever the roles are.
        Assert.Empty(sites["customers"].Allowed(environment.Main.Contacts["farid"], Rights.Read, "smp_case"));
    }
}
