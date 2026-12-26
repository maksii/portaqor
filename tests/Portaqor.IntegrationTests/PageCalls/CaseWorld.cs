using CrashHost;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>The product with all its modules as they are, one case, and Ada who may change it.</summary>
internal sealed class CaseWorld
{
    public static readonly Guid Ada = Guid.Parse("0c000000-0000-4000-8000-00000000000a");
    public static readonly Guid Case = Guid.Parse("0a000000-0000-4000-8000-00000000000a");

    /// <summary>The role of the site that was prepared last.</summary>
    public Guid Role { get; private set; }

    public Task<Product> StartAsync(PostgresFixture postgres, Dictionary<string, string?>? settings = null) =>
        Product.StartAsync(postgres, Registrations.Add, new ProductOptions { Settings = settings ?? [], Prepare = Prepare });

    public void Prepare(ProductSite site)
    {
        site.Dataverse.Table("smp_Case", table => table.Text("smp_Note").Lookup("smp_ContactId", "contact", "smp_contact_smp_case"), name: "smp_Title");
        site.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
        site.Dataverse.Add("smp_case", Case, new { smp_title = "Pump", smp_contactid = Ada });
        Role = site.Website.Role("Agent");
        site.Website.Permission("own cases", "smp_case", Scope.Contact, Rights.Read | Rights.Write, [Role], "smp_contact_smp_case");
        site.Website.Assign(Ada, Role);
    }

    public static int WritesOf(FakeDataverse dataverse) => dataverse.Requests.Writes.Count(write => write.Table == "smp_case");

    /// <summary>Calls <c>case.note</c> as Ada.</summary>
    public static Task<PageAnswer> RunAsync(ProductSite site, Uri host, Note input, string key, string operation = "case.note") =>
        new PageCall(host, site.Name, site.Portal.Url, site.Portal.Token(Ada), $"operations/{operation}", input) { Key = key }.SendAsync();
}
