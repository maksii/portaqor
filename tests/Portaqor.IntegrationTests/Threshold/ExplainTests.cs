using System.Net;
using System.Net.Http.Json;
using Portaqor.Definitions;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Reference = Portaqor.Testing.Reference;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Developers read why something was refused. Nobody else can.</summary>
public sealed class ExplainTests(PostgresFixture postgres)
{
    private static async Task<string> ExplainAsync(AccessWorld world, DataRules rules, Guid? contact, Guid? id = null, string? site = null) => string.Join('\n', await world.Access.ExplainAsync(
        new AccessRequest { Call = world.Call(null, contact, null, site), Rules = rules, RecordId = id, MaxAge = TimeSpan.Zero }, AccessWorld.Token));

    /// <summary>Four steps from the contact to the case. Each one is broken in turn, and the explanation names it.</summary>
    [Fact]
    public async Task The_step_of_a_path_that_fails_is_named()
    {
        await using var world = await AccessWorld.StartAsync(settings: PathTests.Settings(
            "chain", "read", "smp_access via smp_contactid | statecode = 0 | smp_validuntil is null or smp_validuntil > now", "smp_region via smp_regionid+", "smp_tag via smp_regionid", "smp_case via smp_case_tag"));
        var d = world.Dataverse;
        var ada = world.Contact();
        Guid above = d.Add("smp_region", new { smp_name = "above" }), below = d.Add("smp_region", new { smp_name = "below", smp_parentid = above });
        var grant = d.Add("smp_access", new { smp_contactid = ada, smp_regionid = above });
        var tag = d.Add("smp_tag", new { smp_name = "tag", smp_regionid = below });
        var row = d.Add("smp_case", new { smp_title = "secret title" });
        d.Link("smp_case_tag", row, tag);
        var rules = Ask.Rules(Rule.Path("chain"), Privilege.Read);

        async Task IsNamedAsync(string text, Action change, Action repair)
        {
            change();
            Assert.Contains(text, await ExplainAsync(world, rules, ada, row), StringComparison.Ordinal);
            repair();
        }

        var works = await ExplainAsync(world, rules, ada, row);
        Assert.Contains("operation test: allowed.", works, StringComparison.Ordinal);
        Assert.Contains("step 2, smp_region via smp_regionid: 1 row, 2 rows with those below.", works, StringComparison.Ordinal);
        Assert.Contains("The row is among them.", works, StringComparison.Ordinal);
        await IsNamedAsync("step 1, smp_access via smp_contactid: no. No row is linked", () => d.Update("smp_access", grant, new { smp_contactid = (Guid?)null }), () => d.Update("smp_access", grant, new { smp_contactid = ada }));
        await IsNamedAsync("step 1, smp_access via smp_contactid: no. Rows are linked, but the condition \"smp_validuntil is null or smp_validuntil > now\" leaves none",
            () => d.Update("smp_access", grant, new { smp_validuntil = DateTime.UtcNow.AddDays(-1) }), () => d.Update("smp_access", grant, new { smp_validuntil = (DateTime?)null }));
        await IsNamedAsync("step 2, smp_region via smp_regionid: no.", () => d.Update("smp_access", grant, new { smp_regionid = (Guid?)null }), () => d.Update("smp_access", grant, new { smp_regionid = above }));
        await IsNamedAsync("step 3, smp_tag via smp_regionid: no.", () => d.Update("smp_tag", tag, new { smp_regionid = (Guid?)null }), () => d.Update("smp_tag", tag, new { smp_regionid = below }));
        await IsNamedAsync("step 4, smp_case via smp_case_tag: no.", () => d.Unlink("smp_case_tag", row, tag), () => d.Link("smp_case_tag", row, tag));
        var other = d.Add("smp_case", new { smp_title = "other" });
        var missing = await ExplainAsync(world, rules, ada, other);
        Assert.Contains("The row is not among them.", missing, StringComparison.Ordinal);
        Assert.DoesNotContain("secret title", works + missing, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_child_is_explained_as_allowed_below_a_parent_without_Read()
    {
        await using var world = await AccessWorld.StartAsync();
        var d = world.Dataverse;
        var role = world.Site.Role("Agent");
        var account = d.Add("account", new { name = "North" });
        var ada = world.Contact(account, null, role);
        var row = d.Add("smp_case", new { smp_title = "case", smp_accountid = account });
        var parent = world.Site.Permission("accounts", "account", Scope.Global, Rights.Write, [role]);
        world.Site.Permission("cases", "smp_case", Scope.Parent, Rights.Read, [], "smp_account_smp_case", parent);

        Assert.Contains("operation test: allowed.", await ExplainAsync(world, Ask.Rules(Rule.Baseline(), Privilege.Read), ada, row), StringComparison.Ordinal);
        var above = await ExplainAsync(world, Ask.Rules(Rule.Baseline(), Privilege.Read, "account"), ada, account);
        Assert.Contains("operation test: denied.", above, StringComparison.Ordinal);
        Assert.Contains("'accounts' (Global): no. It does not give Read.", above, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_permission_says_why_it_does_not_help()
    {
        await using var world = await AccessWorld.StartAsync(portals: [new PortalPlan("customers"), new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced")]);
        var d = world.Dataverse;
        var site = world.Site;
        Guid role = site.Role("Agent"), other = site.Role("Manager");
        var ada = world.Contact(d.Add("account", new { name = "North" }), null, role);
        var row = d.Add("smp_case", new { smp_title = "case" });
        site.Permission("other role", "smp_case", Scope.Global, Rights.All, [other]);
        site.Permission("only create", "smp_case", Scope.Global, Rights.Create, [role]);
        site.Permission("own", "smp_case", Scope.Account, Rights.All, [role], "smp_account_smp_case");
        site.Permission("inactive", "smp_case", Scope.Global, Rights.All, [role], active: false);
        site.Permission("wrong", "smp_case", Scope.Contact, Rights.All, [role], "smp_missing");

        var text = await ExplainAsync(world, Ask.Rules(Rule.All(Rule.Baseline(), Rule.Roles("Manager")), Privilege.Write), ada, row);
        foreach (var line in new[]
        {
            "operation test: denied.", "Web roles that count: Agent, Authenticated Users. Account of the contact: found.", "Write on 'smp_case':", "All of these must allow it:", "'other role' (Global): no.",
            "'only create' (Global): no. It does not give Write.", "'own' (Account): no. The row is not linked as it says", "'inactive' (Global): no.", "'wrong' (Contact): no. Its relationship does not exist", "roles: no. The caller has none of the web roles Manager.",
        }) Assert.True(text.Contains(line, StringComparison.OrdinalIgnoreCase) || line.StartsWith("roles:", StringComparison.Ordinal), $"\"{line}\" is missing in\n{text}");
        Assert.Contains("The caller has none of the web roles Manager.", text, StringComparison.Ordinal);

        Assert.Contains("The caller is a visitor.", await ExplainAsync(world, Ask.Rules(Rule.Baseline(), Privilege.Read), null, row), StringComparison.Ordinal);
        Assert.Contains("no access at all: The contact is not active or does not exist.", await ExplainAsync(world, Ask.Rules(Rule.Baseline(), Privilege.Read), Guid.CreateVersion7(), row), StringComparison.Ordinal);
        Assert.Contains("No mapped user: The contact has no mapped user on this site.", await ExplainAsync(world, Ask.Rules(Rule.Baseline(), Privilege.Read), ada, row, "enhanced"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Development", true)]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("Rehearsal", false)]
    public async Task The_endpoint_exists_only_in_development(string environment, bool exists)
    {
        Guid ada = default, row = default;
        await using var product = await Product.StartAsync(
            postgres,
            p => p.Operation<CaseInput, None>("case.read").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Reads("smp_title").Allow(Rule.Baseline()).Handle((_, _, _) => throw new NotSupportedException()),
            new ProductOptions
            {
                EnvironmentName = environment,
                Prepare = site =>
                {
                    var d = site.Dataverse;
                    d.Table("smp_Case", t => t.Lookup("smp_AccountId", "account", "smp_account_smp_case"), name: "smp_Title");
                    var account = d.Add("account", new { name = "North" });
                    ada = d.Add("contact", new { firstname = "Ada", parentcustomerid = new Reference("account", account) });
                    row = d.Add("smp_case", new { smp_title = "case" });
                    site.Website.Permission("own", "smp_case", Scope.Account, Rights.Read, [site.Website.AuthenticatedUsers], "smp_account_smp_case");
                },
            });
        using var client = product.Client(ada);
        using var response = await client.PostAsJsonAsync("/v1/customers/explain/case.read", new { caseId = row }, AccessWorld.Token);
        var body = await response.Content.ReadAsStringAsync(AccessWorld.Token);
        if (exists)
        {
            Assert.True(response.StatusCode is HttpStatusCode.OK, body);
            Assert.Contains("(Account): no. The row is not linked as it says", body, StringComparison.Ordinal);
            // It asks who the caller is, like every other call.
            using var visitor = product.Client();
            using var refused = await visitor.PostAsJsonAsync("/v1/customers/explain/case.read", new { caseId = row }, AccessWorld.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            using var unknown = await client.PostAsJsonAsync("/v1/customers/explain/case.other", new { caseId = row }, AccessWorld.Token);
            Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
            return;
        }

        // The answer is that of any address that was never there.
        using var never = await client.PostAsJsonAsync("/v1/customers/explained/case.read", new { caseId = row }, AccessWorld.Token);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal((never.StatusCode, WithoutReference(await never.Content.ReadAsStringAsync(AccessWorld.Token))), (response.StatusCode, WithoutReference(body)));

        static string WithoutReference(string problem)
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(problem)!.AsObject();
            json.Remove("reference");
            return json.ToJsonString();
        }
    }
}
