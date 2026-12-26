namespace Portaqor.Performance;

/// <summary>
/// The invented organization and portal that every role of the lab knows: one site, contacts with rows of their own, and the two application users.
/// All IDs follow from an index, so the runner can name them without asking the fake Dataverse.
/// </summary>
internal static class World
{
    public const string Site = "customers";
    public const string Issuer = "customers.portaqor.test";
    public const string Origin = "https://customers.portaqor.test";
    public const string ClientId = "perf-client";
    public const string Table = "perf_item";
    public static readonly Guid WebsiteId = new("c1000000-0000-4000-8000-000000000001");
    public static readonly Guid PagesApplication = new("a9900000-0000-4000-8000-000000000001");
    public static readonly Guid JobsApplication = new("a9900000-0000-4000-8000-000000000002");

    /// <summary>A second portal of the same organization, for scenarios with the setting <c>sites=2</c>.</summary>
    public const string PartnerSite = "partners";
    public const string PartnerIssuer = "partners.portaqor.test";
    public const string PartnerOrigin = "https://partners.portaqor.test";
    public static readonly Guid PartnerWebsiteId = new("c1000000-0000-4000-8000-000000000002");

    public static Guid Contact(int index) => new($"00000000-0000-4000-8000-{index:x12}");

    public static Guid Item(int contact, int index) => new($"{contact:x8}-{index:x4}-4000-9000-000000000000");
}
