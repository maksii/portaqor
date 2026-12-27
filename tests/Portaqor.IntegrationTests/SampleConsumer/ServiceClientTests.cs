using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.IntegrationTests.Admin;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.SampleConsumer;

/// <summary>The sample that uses Microsoft's SDK in a handler, run as a program against Mirage.</summary>
[Collection(MirageGroup.Name)]
public sealed class ServiceClientTests(PostgresFixture postgres, MirageFixture mirage)
{
    private const string Own = "ca5e0000-0000-4000-8000-000000000002";
    private const string OfAnother = "ca5e0000-0000-4000-8000-000000000001";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_SDK_reads_and_writes_with_early_bound_classes_after_the_check_on_the_record()
    {
        var environment = await mirage.EnvironmentAsync();
        var sites = new MirageSites(environment, "customers");
        // Only for its settings and its database. It is never started.
        await using var product = await Product.BuildAsync(postgres, _ => { }, new ProductOptions { Mirage = sites });
        var settings = product.Services.GetRequiredService<IConfiguration>().AsEnumerable().Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value);
        settings.Remove("urls");
        settings["ASPNETCORE_ENVIRONMENT"] = "Production";
        var main = environment.Organizations["main"];
        var dataverse = main.Dataverse.GetLeftPart(UriPartial.Authority);
        settings["Sample:SignIn:Method"] = "ManagedIdentity";
        settings["Sample:SignIn:IdentityEndpoint"] = dataverse;
        settings["Sample:SignIn:Pages:ClientId"] = main.Identities["pages"].ToString("D");
        settings["Sample:SignIn:Jobs:ClientId"] = main.Identities["jobs"].ToString("D");
        // The SDK drops the port of a plain HTTP address. Through a proxy at that address, its requests still arrive.
        settings["http_proxy"] = dataverse;
        settings["no_proxy"] = "";
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var program = Repository.PathOf("samples", "Sample.ServiceClient", "bin", output.Parent!.Name, output.Name, "Sample.ServiceClient.dll");
        try
        {
            // Other test processes also serve /health/ready. Keep this host on the port set aside for this Mirage environment.
            await using var host = await ProductProcess.StartAsync(program, settings, port: environment.Backend.Port);
            Assert.Equal(environment.Backend.Port, host.Url.Port);
            using var client = await sites.ClientAsync(host.Url, "bram", "customers");

            async Task<HttpResponseMessage> CommentAsync(string caseId)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/customers/operations/case.comment") { Content = JsonContent.Create(new { caseId, text = "Seen with the SDK." }) };
                request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
                return await client.SendAsync(request, Token);
            }

            // Bram reads this case of his account, but changes only his own: the rule refuses before the handler and its SDK run.
            using var refused = await CommentAsync(OfAnother);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal(environment.Portal("customers").Origin.GetLeftPart(UriPartial.Authority), Assert.Single(refused.Headers.GetValues("Access-Control-Allow-Origin")));
            var problem = (await refused.Content.ReadFromJsonAsync<JsonObject>(Token))!;
            Assert.Equal("denied", (string?)problem["code"]);
            var denial = await host.WaitForLineAsync($"Reference {problem["reference"]},");
            Assert.Contains("No row with this ID fits the rules.", denial, StringComparison.Ordinal);
            Assert.DoesNotContain(host.Output, line => line.Contains("Comments with Microsoft's SDK", StringComparison.Ordinal));

            using var answer = await CommentAsync(Own);
            Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{await answer.Content.ReadAsStringAsync(Token)}\n{string.Join('\n', host.Output.TakeLast(30))}");
            var added = (await answer.Content.ReadFromJsonAsync<JsonObject>(Token))!;
            // Read with an early-bound class.
            Assert.Equal("Leaking valve", (string?)added["caseTitle"]);

            // Written with one.
            using var web = environment.Client();
            var row = await web.GetFromJsonAsync<JsonObject>($"smp_comments({added["id"]})?$select=smp_name,smp_text,_smp_caseid_value", Token);
            Assert.Equal(("Leaking valve", "Seen with the SDK.", Own), ((string?)row!["smp_name"], (string?)row["smp_text"], (string?)row["_smp_caseid_value"]));

            // The unrestricted access is logged with its reason.
            await Eventually.TrueAsync(() => host.Output.Any(line => line.Contains("Comments with Microsoft's SDK", StringComparison.Ordinal)));
        }
        finally
        {
            await environment.ResetAsync();
        }
    }
}
