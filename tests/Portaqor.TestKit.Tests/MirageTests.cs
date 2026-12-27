using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Portaqor.TestKit.Tests;

/// <summary>The commands that other test projects use to change the simulated environment.</summary>
[Collection("Mirage")]
public sealed class MirageTests(MirageFixture mirage)
{
    private const string Cases = "/_api/smp_cases?$select=smp_number";

    [Theory]
    [InlineData("Error: listen EADDRINUSE: address already in use 127.0.0.1:12345", 3)]
    [InlineData("""{"schemaVersion":1,"ok":false,"error":{"code":"MIRAGE_FAILED","message":"Port 12345 is already in use. Pass --port 0 (any free port) or another --port."}}""", 3)]
    [InlineData("""{"ok":false,"error":{"code":"MIRAGE_FAILED","message":"The organization is already in use."}}""", 1)]
    [InlineData("""{"ok":false,"error":{"code":"MIRAGE_FAILED","message":"Port name is already in use."}}""", 1)]
    [InlineData("MIRAGE_FAILED: Port 12345 is already in use.", 1)]
    [InlineData("""{"ok":false,"error":{"code":"INVALID_CONFIG","message":"Port 12345 is already in use."}}""", 1)]
    public async Task Only_a_port_collision_retries_startup(string diagnostic, int attempts)
    {
        var folder = Directory.CreateTempSubdirectory("pq-start-");
        try
        {
            var program = Path.Combine(folder.FullName, "fail.mjs");
            await File.WriteAllTextAsync(program, $$"""
                import fs from 'node:fs';
                fs.appendFileSync(import.meta.filename + '.attempts', 'x');
                console.error({{JsonSerializer.Serialize(diagnostic)}});
                process.exitCode = 1;
                """);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => MirageEnvironment.StartAsync(program, "main"));
            Assert.Equal(attempts, (await File.ReadAllTextAsync(program + ".attempts")).Length);
            if (attempts == 1) Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
            else Assert.Contains("three times", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static async Task<int> CountAsync(MirageEnvironment environment, string contact, string portal)
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(environment.Portal(portal).Origin, Cases));
        request.Headers.Add("Cookie", await environment.SignInAsync(contact, portal));
        using var response = await client.SendAsync(request);
        return response.IsSuccessStatusCode ? JsonNode.Parse(await response.Content.ReadAsStringAsync())!["value"]!.AsArray().Count : 0;
    }

    /// <summary>The tutorial adds a page of its reader to the simulated portals.</summary>
    [Fact]
    public async Task A_page_of_your_own_is_at_my_page_with_the_browser_client_beside_it()
    {
        if (MirageEnvironment.FindPaqvilo() is not { } paqvilo) { Requirement.Missing("Paqvilo was not found. docs/guides/paqvilo.md says how to get it."); return; }
        var built = Repository.PathOf("src", "client", "dist");
        if (!Directory.Exists(built) || Directory.GetFiles(built, "portaqor-client-*.js").Length == 0) { Requirement.Missing("There is no built browser client. Run 'npm ci && npm run build' in src/client first."); return; }
        var folder = Directory.CreateTempSubdirectory("pq-page-").FullName;
        try
        {
            var page = Path.Combine(folder, "page.html");
            await File.WriteAllTextAsync(page, "<!doctype html><title>Mine</title><p>A page of the developer</p>");
            await using var environment = await MirageEnvironment.StartAsync(paqvilo, "main", page);
            using var client = new HttpClient();
            var origin = environment.Portal("customers").Origin;

            Assert.Contains("A page of the developer", await client.GetStringAsync(new Uri(origin, "/my-page")), StringComparison.Ordinal);
            Assert.Contains("createClient", await client.GetStringAsync(new Uri(origin, "/portaqor-client.js")), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The guides name the program by a path from the folder of the reader.</summary>
    [Fact]
    public async Task The_simulator_starts_with_a_relative_path_of_Paqvilo()
    {
        if (MirageEnvironment.FindPaqvilo() is not { } paqvilo) { Requirement.Missing("Paqvilo was not found. docs/guides/paqvilo.md says how to get it."); return; }

        await using var environment = await MirageEnvironment.StartAsync(Path.GetRelativePath(Environment.CurrentDirectory, paqvilo), "main");

        Assert.NotNull(environment.Portal("customers").Origin);
        Assert.InRange(environment.Portal("customers").Origin.Port, 11000, 19999);
    }

    [Fact]
    public async Task Roles_and_permissions_change_and_come_back()
    {
        var environment = await mirage.EnvironmentAsync();
        var before = await CountAsync(environment, "cleo", "customers");
        await environment.GrantAsync("cleo", "customers", "Case Reader");
        var reader = await CountAsync(environment, "cleo", "customers");
        Assert.True(reader > before);
        await environment.SetPermissionAsync("customers", "Account cases read", """{"read":false}""");
        Assert.Equal(before, await CountAsync(environment, "cleo", "customers"));
        await environment.SetPermissionAsync("customers", "Account cases read");
        Assert.Equal(reader, await CountAsync(environment, "cleo", "customers"));
        await environment.RevokeAsync("cleo", "customers", "Case Reader");
        Assert.Equal(before, await CountAsync(environment, "cleo", "customers"));
    }

    [Fact]
    public async Task Dataverse_can_be_throttled_and_reset()
    {
        var environment = await mirage.EnvironmentAsync();
        using var client = environment.Client("pages");
        await environment.ThrottleAsync(1);
        await Eventually.TrueAsync(async () => (await client.GetAsync("WhoAmI")).StatusCode == HttpStatusCode.TooManyRequests);
        await environment.ThrottleAsync(null);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("WhoAmI")).StatusCode);

        using var setup = environment.Client();
        (await setup.PostAsync("smp_tags", new StringContent("""{"smp_name":"Left over"}""", Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
        await environment.ResetAsync();
        Assert.DoesNotContain("Left over", await setup.GetStringAsync("smp_tags?$select=smp_name"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_contact_gets_a_mapped_user_and_a_portal_another_key()
    {
        var environment = await mirage.EnvironmentAsync();
        var user = await environment.MapUserAsync("liam", "suppliers", website: true);
        using var setup = environment.Client();
        var row = JsonNode.Parse(await setup.GetStringAsync($"powerpagesusermappings?$select=_contact_value,_siteid_value&$filter=_systemuser_value eq {user}"))!["value"]![0]!;
        Assert.Equal((environment.Main.Contacts["liam"].ToString(), environment.Portal("suppliers").WebsiteId.ToString()), ((string?)row["_contact_value"], (string?)row["_siteid_value"]));

        using var client = new HttpClient();
        var field = environment.Portal("field");
        async Task<string> KeyAsync() => (await client.GetStringAsync(field.PublicKey)).ReplaceLineEndings("\n").Trim();
        await environment.UseSigningKeyAsync("field", "b");
        Assert.Equal(field.PublicKeys!["b"].ReplaceLineEndings("\n").Trim(), await KeyAsync());
        await environment.ResetAsync();
        Assert.Equal(field.PublicKeys["a"].ReplaceLineEndings("\n").Trim(), await KeyAsync());
        Assert.Contains("BEGIN CERTIFICATE", (string?)await environment.CommandAsync("certificate"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Everything_starts_again_from_scratch()
    {
        var environment = await mirage.EnvironmentAsync();
        var before = await environment.TokenAsync("ada", "customers");
        await environment.RestartAsync();
        using var client = new HttpClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(environment.Portal("customers").PublicKey)).StatusCode);
        Assert.NotEqual(before, await environment.TokenAsync("ada", "customers"));
    }
}
