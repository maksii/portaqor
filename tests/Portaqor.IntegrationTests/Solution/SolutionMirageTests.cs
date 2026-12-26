using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.IntegrationTests.Admin;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Solution;

/// <summary>
/// The security roles of <c>deploy/dataverse-solution</c> in the simulated Dataverse. The applications of the sample have these roles and the sample's own
/// tables, so every test on the sample runs with them.
/// </summary>
[Collection(MirageGroup.Name)]
public sealed class SolutionMirageTests(PostgresFixture postgres, MirageFixture mirage)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The messages of the Web API have names with capitals.
    private static readonly JsonSerializerOptions AsWritten = new();

    private static readonly string Folder = Repository.PathOf("deploy", "dataverse-solution");

    /// <summary>Dataverse, and Mirage with it, puts these into every role that a solution imports.</summary>
    private static readonly string[] OfEveryImportedRole = ["prvCreateSharePointData", "prvReadSharePointData", "prvReadSharePointDocument", "prvWriteSharePointData"];

    private static readonly IReadOnlyList<(string Name, Guid Id, string[] Privileges)> Roles = [.. Directory.GetFiles(Path.Combine(Folder, "Roles"), "*.xml")
        .Select(file => XDocument.Load(file).Root!)
        .Select(role => ((string)role.Attribute("name")!, Guid.Parse((string)role.Attribute("id")!), role.Descendants("RolePrivilege").Select(privilege => (string)privilege.Attribute("name")!).ToArray()))];

    /// <summary>
    /// Packed with the script of the folder and imported. The sample already has the roles, and the simulator does not fill a role again that was deleted, so a
    /// copy of the folder with other names and IDs is imported.
    /// </summary>
    [Fact]
    public async Task The_packed_solution_imports_and_gives_the_roles_their_privileges()
    {
        const string Copy = " copy";
        var renamed = Roles.Select(role => (Name: role.Name + Copy, Id: Guid.NewGuid(), Old: role)).ToList();
        var folder = Directory.CreateTempSubdirectory("portaqor-solution-").FullName;
        foreach (var file in Directory.EnumerateFiles(Folder, "*.*", SearchOption.AllDirectories).Where(file => file.EndsWith(".xml", StringComparison.Ordinal) || file.EndsWith("pack.mjs", StringComparison.Ordinal)))
        {
            var text = await File.ReadAllTextAsync(file, Token);
            foreach (var role in renamed) text = text.Replace(role.Old.Id.ToString("D"), role.Id.ToString("D"), StringComparison.Ordinal).Replace($"name=\"{role.Old.Name}\"", $"name=\"{role.Name}\"", StringComparison.Ordinal);
            var target = Path.Combine(folder, Path.GetRelativePath(Folder, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, text, Token);
        }

        var zip = Path.Combine(folder, "Portaqor.zip");
        var packed = await Process.RunAndCaptureTextAsync("node", [Path.Combine(folder, "pack.mjs"), zip], Token);
        Assert.True(packed.ExitStatus.ExitCode == 0, packed.StandardError);
        using var client = (await mirage.EnvironmentAsync()).Client();

        using var imported = await client.PostAsJsonAsync("ImportSolution", new
        {
            CustomizationFile = Convert.ToBase64String(await File.ReadAllBytesAsync(zip, Token)),
            OverwriteUnmanagedCustomizations = true,
            PublishWorkflows = false,
            ImportJobId = Guid.NewGuid(),
        }, AsWritten, Token);
        Assert.True(imported.IsSuccessStatusCode, await imported.Content.ReadAsStringAsync(Token));

        foreach (var role in renamed)
        {
            var row = await GetAsync(client, $"roles({role.Id:D})?$select=name");
            Assert.Equal(role.Name, (string)row["name"]!);
            var privileges = (await GetAsync(client, $"roles({role.Id:D})/roleprivileges_association?$select=name"))["value"]!.AsArray();
            Assert.Equal(role.Old.Privileges.Union(OfEveryImportedRole, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase), privileges.Select(privilege => (string)privilege!["name"]!).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
            (await client.DeleteAsync($"roles({role.Id:D})", Token)).EnsureSuccessStatusCode();
        }

        Directory.Delete(folder, recursive: true);
    }

    /// <summary>
    /// The environment of the sample was built from model.mjs, which keeps its own copy of the lists. Dataverse writes the name of a table as its schema has
    /// it, such as <c>Adx_website</c>, and reads it without regard to capitals.
    /// </summary>
    [Fact]
    public async Task The_sample_has_the_roles_of_the_solution()
    {
        using var client = (await mirage.EnvironmentAsync()).Client();
        foreach (var role in Roles)
        {
            var privileges = (await GetAsync(client, $"roles({role.Id:D})/roleprivileges_association?$select=name"))["value"]!.AsArray();
            Assert.Equal(role.Privileges.Order(StringComparer.OrdinalIgnoreCase), privileges.Select(privilege => (string)privilege!["name"]!).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Each privilege of the service role is needed: without it something answers otherwise.</summary>
    [Fact]
    public async Task Without_one_of_its_privileges_something_fails()
    {
        var environment = await mirage.EnvironmentAsync();
        using var client = environment.Client();
        var baseline = await ProbeAsync(environment);
        // Everything works with the roles as they are.
        Assert.Equal(
            "start ok\nnested yes\ncustomers list 200\ncustomers upload 200\npartners list 200\nsuppliers list 200\nsuppliers mixed 200\nsuppliers upload 200",
            baseline);

        var unneeded = new List<string>();
        foreach (var role in Roles.Where(role => role.Privileges.Length > 0))
        {
            // Portaqor needs this one only to read a system job of its own, which no line of the probe starts. The tests of the fake Dataverse prove it.
            foreach (var privilege in role.Privileges.Except(["prvReadAsyncOperation"]))
            {
                var id = (Guid)(await GetAsync(client, $"privileges?$select=privilegeid&$filter=name eq '{privilege}'"))["value"]![0]!["privilegeid"]!;
                (await client.PostAsJsonAsync($"roles({role.Id:D})/Microsoft.Dynamics.CRM.RemovePrivilegeRole", new { Privilege = new Dictionary<string, object> { ["@odata.type"] = "Microsoft.Dynamics.CRM.privilege", ["privilegeid"] = id } }, AsWritten, Token)).EnsureSuccessStatusCode();
                try
                {
                    var without = await ProbeAsync(environment);
                    TestContext.Current.TestOutputHelper?.WriteLine($"Without {privilege}: {string.Join("; ", without.Split('\n').Except(baseline.Split('\n')))}");
                    if (without == baseline) unneeded.Add(privilege);
                }
                finally
                {
                    (await client.PostAsJsonAsync($"roles({role.Id:D})/Microsoft.Dynamics.CRM.AddPrivilegesRole", new { Privileges = new[] { new { PrivilegeId = id, Depth = "Global" } } }, AsWritten, Token)).EnsureSuccessStatusCode();
                }
            }
        }

        Assert.Empty(unneeded);
        Assert.Equal(baseline, await ProbeAsync(environment));
    }

    /// <summary>One service on three portals, which reads all that the product reads, and one line per thing that it did.</summary>
    private async Task<string> ProbeAsync(MirageEnvironment environment)
    {
        var sites = new MirageSites(environment, "customers", "partners", "suppliers");
        Product product;
        try
        {
            // One site acts as the portal's user, so that the role for that is probed too.
            var acting = new Dictionary<string, string?> { ["Portaqor:Sites:suppliers:ActAs"] = "PortalUser" };
            product = await Product.StartAsync(postgres, Register, new ProductOptions { Mirage = sites, Settings = acting });
        }
        catch (Exception exception)
        {
            return $"start failed: {exception.GetType().Name}";
        }

        await using (product)
        {
            var lines = new List<string> { "start ok", $"nested {await NestedAsync(product)}" };
            await LineAsync("customers list", "customers", "ada", "case.list", new { }, null);
            await LineAsync("customers upload", "customers", "ada", "case.files.upload", new { recordId = Case(1) }, "probe.txt");
            await LineAsync("partners list", "partners", "dario", "case.list", new { }, null);
            await LineAsync("suppliers list", "suppliers", "jonas", "case.list", new { }, null);
            // A list that mixes the baseline with another rule is asked as the application, which reads what the user of the contact holds.
            await LineAsync("suppliers mixed", "suppliers", "jonas", "case.mixed", new { }, null);
            await LineAsync("suppliers upload", "suppliers", "jonas", "case.files.upload", new { recordId = Case(9) }, "probe.txt");
            return string.Join('\n', lines);

            async Task LineAsync(string name, string portal, string contact, string operation, object input, string? file)
            {
                var call = new PageCall(product.Url, portal, environment.Portal(portal).Origin, await environment.TokenAsync(contact, portal), $"operations/{operation}", input)
                {
                    File = file is null ? null : (file, "text"u8.ToArray()),
                };
                var answer = await call.SendAsync();
                lines.Add($"{name} {answer.Outcome}{(file is null && answer.Status == 200 && answer.Json.GetProperty("items").GetArrayLength() == 0 ? " empty" : "")}");
            }
        }

        static Guid Case(int number) => new($"ca5e0000-0000-4000-8000-{number:x12}");
    }

    /// <summary>Whether Portaqor learned that this Dataverse accepts a join below a join. It asks with a question that reads accounts and contacts.</summary>
    private static async Task<string> NestedAsync(Product product)
    {
        var environment = product.Services.GetRequiredService<Portaqor.Configuration.SiteRegistry>().FindEnvironment("main")!;
        var question = RowPredicate.Related("account", "accountid", "parentcustomerid", RowPredicate.Related("contact", "contactid", "primarycontactid", RowPredicate.Equal("contactid", Guid.NewGuid())));
        var planner = product.Services.GetRequiredService<QueryPlanner>();
        try
        {
            var (where, _) = await planner.FitAsync(environment, "contact", question, 0, 0, DataversePurpose.Pages, Token);
            return where.HasNestedLinks() ? "yes" : "no";
        }
        catch (PortaqorException)
        {
            return "refused";
        }
    }

    private static void Register(PortaqorBuilder p)
    {
        p.Operation<ProbeInput, Page<ProbeLine>>("case.mixed").OnList("smp_case").Allow(Rule.Any(Rule.Baseline(), Rule.Custom<OtherRows>())).Reads("smp_number").ReadOnly()
            .Handle((context, _, cancel) => context.List.QueryAsync<ProbeLine>(FetchQuery.From("smp_case").Select("smp_number").OrderBy("smp_number"), new PageRequest(null, 25), cancel));
        p.Files("case.files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All).Accepts(5, ".txt");
        p.Operation<ProbeInput, Page<ProbeLine>>("case.list").OnList("smp_case").Allow(Rule.Baseline()).Reads("smp_number").ReadOnly()
            .Handle((context, _, cancel) => context.List.QueryAsync<ProbeLine>(FetchQuery.From("smp_case").Select("smp_number").OrderBy("smp_number"), new PageRequest(null, 25), cancel));
    }

    private static async Task<JsonNode> GetAsync(HttpClient client, string address)
    {
        using var response = await client.GetAsync(address, Token);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonNode>(Token))!;
    }
}

public sealed record ProbeInput;

/// <summary>A rule of the application that names a row of its own, so that the list mixes two rules.</summary>
internal sealed class OtherRows : IAccessEvaluator
{
    public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.AllowOnly(Guid.NewGuid()));
}

public sealed record ProbeLine(string Smp_number);
