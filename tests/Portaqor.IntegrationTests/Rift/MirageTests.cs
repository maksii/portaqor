using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.IntegrationTests.Admin;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Webhooks and change tracking of the simulated Dataverse, with the whole product.</summary>
[Collection(MirageGroup.Name)]
public sealed partial class MirageTests(PostgresFixture postgres, MirageFixture mirage)
{
    // Keys of the sample environment, which is invented.
    private const string KeyHeader = "x-portaqor-key";
    private const string Key = "invented-webhook-key-for-tests-only";

    private static readonly Guid Case = new("ca5e0000-0000-4000-8000-000000000004");

    private static readonly string KeyHash = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))}";

    private readonly ConcurrentQueue<DataverseChange> _handled = new();
    private Func<EventContext, DataverseChange, CancellationToken, Task> _handler = (_, _, _) => Task.CompletedTask;

    [Fact]
    public async Task A_change_of_another_application_arrives_and_the_answer_of_the_handler_does_not()
    {
        _handler = (context, change, token) => context.AsApplication("The test changes the row that it hears of.").UpdateAsync("smp_case", change.Row.Id, new { smp_description = "FROM-THE-HANDLER" }, token);
        await RunAsync("smp_case", "partners", async (environment, world, relay) =>
        {
            await PatchAsync(environment, "setup", new { smp_title = "Changed by another application" });

            await Eventually.TrueAsync(() => relay.Deliveries.Count == 2, TimeSpan.FromSeconds(30));
            await world.WaitForJobsAsync("succeeded", 1);
            Assert.Contains(relay.Deliveries, delivery => delivery.Body.Contains("FROM-THE-HANDLER", StringComparison.Ordinal));
            Assert.All(relay.Deliveries, delivery => Assert.Equal(202, delivery.Status));
            Assert.Equal((1, 1), await world.CountAsync());
            Assert.Equal(new RowReference("smp_case", Case), Assert.Single(_handled).Row);
        });
    }

    /// <summary>The sample's plug-in answers a new title with a comment and with a change of the case itself, see <c>samples/environment/mirage</c>.</summary>
    [Fact]
    public async Task What_a_plug_in_changes_after_a_change_of_Portaqor_arrives()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var relay = await HookRelay.StartAsync();
        try
        {
            await using var world = await RiftWorld.StartAsync(postgres, p =>
            {
                p.Operation<None, None>("retitle").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, token) =>
                {
                    await context.AsApplication("The test changes a title.").UpdateAsync("smp_case", Case, new { smp_title = "Retitled by Portaqor" }, token);
                    return None.Value;
                });
                p.Caller("dataverse", CallerSignIn.ApiKey(KeyHeader)).DataverseEvent("changed").Handle((_, change, _) =>
                {
                    _handled.Enqueue(change);
                    return Task.CompletedTask;
                });
            }, Options(environment, "partners"));
            relay.Target = world.Product.Url;
            foreach (var table in (string[])["smp_case", "smp_comment"]) await environment.AddWebhookAsync(new Uri(relay.Url, "/v1/hooks/dataverse/changed"), table);
            await environment.CommandAsync("plugin");
            using var client = await new MirageSites(environment).ClientAsync(world.Product, "dario", "partners");
            client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

            using var answer = await client.PostAsJsonAsync("/v1/partners/operations/retitle", new { }, RiftWorld.Token);
            Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync(RiftWorld.Token));

            // Three deliveries: the change of Portaqor itself, which is left out, and the two of the plug-in.
            await Eventually.TrueAsync(() => relay.Deliveries.Count == 3, TimeSpan.FromSeconds(30));
            await world.WaitForJobsAsync("succeeded", 2);
            Assert.All(relay.Deliveries, delivery => Assert.Equal(202, delivery.Status));
            Assert.Equal((2, 2), await world.CountAsync());
            var comment = Assert.Single(_handled, change => change.Row.Table == "smp_comment");
            var again = Assert.Single(_handled, change => change.Row.Table == "smp_case");
            Assert.Equal(("Create", "Update", Case), (comment.Message, again.Message, again.Row.Id));
            Assert.Contains("smp_description", again.Columns);
            Assert.DoesNotContain("smp_title", again.Columns);
        }
        finally
        {
            await environment.ResetAsync();
        }
    }

    [Fact]
    public async Task The_second_attempt_of_Dataverse_has_the_same_key() => await RunAsync("smp_case", "partners", async (environment, world, relay) =>
    {
        // The event is stored, and Dataverse does not learn of it.
        relay.LoseNextAnswer();

        await PatchAsync(environment, "setup", new { smp_title = "Sent twice" });

        await Eventually.TrueAsync(() => relay.Deliveries.Count == 2, TimeSpan.FromSeconds(30));
        await world.WaitForJobsAsync("succeeded", 1);
        Assert.Equal([(202, true), (202, false)], relay.Deliveries.Select(delivery => (delivery.Status, delivery.IsLost)));
        Assert.Equal((1, 1), await world.CountAsync());
        Assert.Single(_handled);
    });

    [Fact]
    public async Task A_message_that_lost_its_content_leads_to_the_row()
    {
        var subjects = new ConcurrentQueue<string?>();
        _handler = async (context, change, token) =>
        {
            Assert.Empty(change.Columns);
            subjects.Enqueue((await context.AsApplication("The message was too large.").ReadAsync(change.Row.Table, change.Row.Id, ["subject"], token))?.Get<string>("subject"));
        };
        await RunAsync("annotation", "partners", async (environment, world, relay) =>
        {
            using var client = environment.Client();
            using var response = await client.PostAsJsonAsync("annotations", new Dictionary<string, object>
            {
                // The limit counts bytes, and the content of a file is not part of the message.
                ["subject"] = "A large note", ["notetext"] = new string('€', 99_000), ["objectid_smp_case@odata.bind"] = $"/smp_cases({Case:D})",
            }, RiftWorld.Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(RiftWorld.Token));

            await world.WaitForJobsAsync("succeeded", 1);
            Assert.True(Assert.Single(relay.Deliveries).IsCut);
            Assert.Equal(["A large note"], subjects);
        });
    }

    [Fact]
    public async Task A_change_by_Portaqor_is_told_apart_from_one_by_the_mapped_user_on_the_portal() => await RunAsync("smp_case", "suppliers", async (environment, world, relay) =>
    {
        var row = new Guid("ca5e0000-0000-4000-8000-000000000009");
        await environment.MapUserAsync("jonas", "suppliers");

        // Portaqor writes as its application user, and the portal as the user that it made for the contact.
        await PatchAsync(environment, "pages", new { smp_title = "BY-PORTAQOR" }, row);
        await PatchOnPortalAsync(environment, "jonas", "suppliers", row, new { smp_title = "ON-THE-PORTAL" });

        await Eventually.TrueAsync(() => relay.Deliveries.Count == 2, TimeSpan.FromSeconds(30));
        await world.WaitForJobsAsync("succeeded", 1);
        Assert.All(relay.Deliveries, delivery => Assert.Equal(202, delivery.Status));
        // Both changed the same row, and the event ID shows which of them was stored.
        var arrived = await world.ScalarAsync<string>("SELECT event_id FROM portaqor.incoming_event");
        var body = JsonSerializer.Deserialize<JsonElement>(relay.Deliveries.Single(delivery => delivery.Body.Contains("ON-THE-PORTAL", StringComparison.Ordinal)).Body);
        Assert.Contains(body.GetProperty("OperationId").GetGuid().ToString("D"), arrived, StringComparison.Ordinal);
        Assert.Equal((1, 1), await world.CountAsync());
    });

    [Fact]
    public async Task A_webhook_about_a_role_makes_the_next_call_refused_at_once()
    {
        var environment = await mirage.EnvironmentAsync();
        try
        {
            await using var world = await RiftWorld.StartAsync(postgres, p =>
            {
                p.Operation<None, string>("manage").WithoutRecord("test").Allow(Rule.Roles("Case Manager")).ReadOnly().Handle((_, _, _) => Task.FromResult("done"));
                // A link names the row that it starts from, which is the role. Whose it was is not known, so the whole site is read again.
                p.Caller("dataverse", CallerSignIn.ApiKey(KeyHeader)).DataverseEvent("roles-changed").Handle(async (context, change, token) =>
                {
                    _handled.Enqueue(change);
                    foreach (var site in context.Sites) await context.Access.ClearSiteAsync(site.Name, token);
                });
            }, Options(environment, "customers"));
            await environment.CommandAsync("webhook", new Uri(world.Product.Url, "/v1/hooks/dataverse/roles-changed").AbsoluteUri, null, "main", new JsonArray("Associate", "Disassociate"));
            using var client = await new MirageSites(environment).ClientAsync(world.Product, "ada", "customers");
            Assert.Equal(HttpStatusCode.OK, await CallAsync());

            await environment.RevokeAsync("ada", "customers", "Case Manager");

            await Eventually.TrueAsync(() => !_handled.IsEmpty, TimeSpan.FromSeconds(30));
            await world.WaitForJobsAsync("succeeded", 1);
            Assert.Equal(HttpStatusCode.Forbidden, await CallAsync());

            async Task<HttpStatusCode> CallAsync()
            {
                using var answer = await client.PostAsJsonAsync("/v1/customers/operations/manage", new { }, RiftWorld.Token);
                return answer.StatusCode;
            }
        }
        finally
        {
            await environment.ResetAsync();
        }
    }

    [Fact]
    public async Task A_catch_up_finds_what_happened_while_Portaqor_was_off()
    {
        var environment = await mirage.EnvironmentAsync();
        var copy = new ConcurrentDictionary<Guid, string>();
        var pages = new ConcurrentQueue<ChangeSet>();
        var seen = new HashSet<Guid>();
        void Register(PortaqorBuilder p) => p.CatchUp("orders", "smp_order").Reads("smp_number", "smp_total").Every("0 3 1 1 *").Handle((_, page, _) =>
        {
            pages.Enqueue(page);
            foreach (var row in page.Changed) copy[row.Id] = $"{row.Get<string>("smp_number")} {row.Get<decimal?>("smp_total")?.ToString("0.##", CultureInfo.InvariantCulture)}";
            foreach (var id in page.Deleted) copy.TryRemove(id, out _);
            seen.UnionWith(page.Changed.Select(row => row.Id));
            if (!page.IsLast) return Task.CompletedTask;
            if (page.FullRead)
            {
                foreach (var id in copy.Keys.Except(seen)) copy.TryRemove(id, out _);
            }

            seen.Clear();
            return Task.CompletedTask;
        });
        try
        {
            string database;
            var options = new ProductOptions { Mirage = new MirageSites(environment, "partners") };
            await using (var world = await RiftWorld.StartAsync(postgres, Register, options))
            {
                database = world.Product.Database;
                await CatchUpAsync(world, 1);
                Assert.All(pages, page => Assert.True(page.FullRead));
                Assert.NotEmpty(copy);
                Assert.Equal(await OrdersAsync(environment), copy.OrderBy(row => row.Key));
            }

            // Portaqor is off.
            pages.Clear();
            using (var client = environment.Client())
            {
                var gone = copy.Keys.Order().First();
                (await client.DeleteAsync($"smp_orders({gone:D})", RiftWorld.Token)).EnsureSuccessStatusCode();
                (await client.PatchAsJsonAsync($"smp_orders({copy.Keys.Order().Last():D})", new { smp_total = 4711 }, RiftWorld.Token)).EnsureSuccessStatusCode();
                (await client.PostAsJsonAsync("smp_orders", new { smp_number = "SO-9999", smp_total = 1 }, RiftWorld.Token)).EnsureSuccessStatusCode();
            }

            await using (var world = await RiftWorld.StartAsync(postgres, Register, options with { Database = database }))
            {
                await CatchUpAsync(world, 2);
                Assert.All(pages, page => Assert.False(page.FullRead));
                Assert.Equal((2, 1), (pages.Sum(page => page.Changed.Count), pages.Sum(page => page.Deleted.Count)));
                Assert.Equal(await OrdersAsync(environment), copy.OrderBy(row => row.Key));

                // Another organization in the same place knows nothing of the position.
                pages.Clear();
                await environment.RestartAsync();
                await CatchUpAsync(world, 3);
                Assert.All(pages, page => Assert.True(page.FullRead));
                Assert.Equal(await OrdersAsync(environment), copy.OrderBy(row => row.Key));
            }
        }
        finally
        {
            await environment.ResetAsync();
        }
    }

    private static async Task CatchUpAsync(RiftWorld world, int count)
    {
        await Eventually.PassesAsync(async () => Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")), TimeSpan.FromSeconds(20));
        var work = world.Product.Services.GetRequiredService<WorkUnits>().Begin();
        world.Product.Services.GetRequiredService<IJobControl>().RunSchedule(work, "catchup:orders");
        await work.CommitAsync(RiftWorld.Token);
        await world.WaitForJobsAsync("succeeded", count);
    }

    private static async Task<IEnumerable<KeyValuePair<Guid, string>>> OrdersAsync(MirageEnvironment environment)
    {
        using var client = environment.Client();
        var rows = (await client.GetFromJsonAsync<JsonElement>("smp_orders?$select=smp_number,smp_total", RiftWorld.Token)).GetProperty("value").EnumerateArray();
        return rows.Select(row => KeyValuePair.Create(row.GetProperty("smp_orderid").GetGuid(),
            $"{row.GetProperty("smp_number").GetString()} {(row.GetProperty("smp_total") is { ValueKind: JsonValueKind.Number } total ? total.GetDecimal().ToString("0.##", CultureInfo.InvariantCulture) : null)}")).OrderBy(row => row.Key).ToList();
    }

    private async Task RunAsync(string table, string portal, Func<MirageEnvironment, RiftWorld, HookRelay, Task> test)
    {
        var environment = await mirage.EnvironmentAsync();
        await using var relay = await HookRelay.StartAsync();
        await using var world = await RiftWorld.StartAsync(postgres, p => p.Caller("dataverse", CallerSignIn.ApiKey(KeyHeader)).DataverseEvent("changed").Handle(async (context, change, token) =>
        {
            _handled.Enqueue(change);
            await _handler(context, change, token);
        }), Options(environment, portal));
        relay.Target = world.Product.Url;
        try
        {
            await environment.AddWebhookAsync(new Uri(relay.Url, "/v1/hooks/dataverse/changed"), table);
            await test(environment, world, relay);
        }
        finally
        {
            await environment.ResetAsync();
        }
    }

    private static ProductOptions Options(MirageEnvironment environment, string portal) => new()
    {
        Mirage = new MirageSites(environment, portal), Settings = new Dictionary<string, string?> { ["Portaqor:Callers:dataverse:KeyHashes"] = KeyHash },
    };

    private static async Task PatchAsync(MirageEnvironment environment, string identity, object values, Guid? row = null)
    {
        using var client = environment.Client(identity);
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"smp_cases({row ?? Case:D})") { Content = JsonContent.Create(values) };
        using var response = await client.SendAsync(request, RiftWorld.Token);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(RiftWorld.Token));
    }

    /// <summary>As the page of a portal does it, with the form token of the portal.</summary>
    private static async Task PatchOnPortalAsync(MirageEnvironment environment, string contact, string portal, Guid row, object values)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false }) { BaseAddress = environment.Portal(portal).Origin };
        var cookie = await environment.SignInAsync(contact, portal);
        using var asking = new HttpRequestMessage(HttpMethod.Get, "/_layout/tokenhtml") { Headers = { { "Cookie", cookie } } };
        using var form = await client.SendAsync(asking, RiftWorld.Token);
        var token = FormToken().Match(await form.Content.ReadAsStringAsync(RiftWorld.Token)).Groups[1].Value;
        if (form.Headers.TryGetValues("Set-Cookie", out var more)) cookie = string.Join("; ", [cookie, .. more.Select(entry => entry.Split(';')[0])]);
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/_api/smp_cases({row:D})")
        {
            Content = JsonContent.Create(values), Headers = { { "Cookie", cookie }, { "__RequestVerificationToken", token } },
        };
        using var response = await client.SendAsync(request, RiftWorld.Token);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(RiftWorld.Token));
    }

    [GeneratedRegex("value=\"([^\"]+)\"")]
    private static partial Regex FormToken();
}
