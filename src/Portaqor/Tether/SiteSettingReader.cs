using System.Text.Json;
using Portaqor.Configuration;

namespace Portaqor.Tether;

/// <summary>
/// Reads settings that a maker keeps with the portal, such as <c>ImplicitGrantFlow/RegisteredClientId</c>. In the standard data model each one is a row
/// of its own, and in the enhanced one JSON in a component. Singleton.
/// </summary>
internal sealed class SiteSettingReader(IApplicationConnection dataverse, ITableCatalog catalog)
{
    private const int SiteSettingType = 9;

    /// <summary>Every row with one of these names, so a name can come several times or not at all.</summary>
    /// <exception cref="PortaqorException">They cannot be read.</exception>
    public async Task<IReadOnlyList<SiteSetting>> ReadAsync(SiteRuntime site, IReadOnlyList<string> names, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var environment = site.Environment;
        var found = await catalog.FindAsync(environment, "powerpagesite", cancellationToken) is not null
            && await dataverse.QueryAsync(environment, FetchQuery.From("powerpagesite").Select("powerpagesiteid").Where("powerpagesiteid", Comparison.Equal, site.WebsiteId), purpose, cancellationToken) is [_]
            ? await EnhancedAsync(site, names, purpose, cancellationToken)
            : await StandardAsync(site, names, purpose, cancellationToken);
        // Dataverse also finds names that differ in accents or in spaces at the end.
        return [.. found.Where(setting => names.Contains(setting.Name, StringComparer.OrdinalIgnoreCase))];
    }

    private async Task<IEnumerable<SiteSetting>> StandardAsync(SiteRuntime site, IReadOnlyList<string> names, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        // Without the table nobody knows what the site has.
        var table = await catalog.FindAsync(site.Environment, "adx_sitesetting", cancellationToken)
            ?? throw new PortaqorException(ErrorCode.Failed, $"The site settings of '{site.Name}' cannot be read.");
        // Older versions of the portal have no other source than the value itself.
        var hasSource = table.Columns.ContainsKey("adx_source");
        var query = FetchQuery.From(table.Name).Select("adx_name", "adx_value", "statecode")
            .Where("adx_websiteid", Comparison.Equal, site.WebsiteId).Where("adx_name", Comparison.In, names);
        if (hasSource) query = query.Select("adx_source");
        var rows = await dataverse.QueryAsync(site.Environment, query, purpose, cancellationToken);
        return rows.Select(row => new SiteSetting(
            row.Get<string>("adx_name"), row.Get<string>("adx_value"), row.Get<int?>("statecode") is 0, !hasSource || row.Get<int?>("adx_source") is null or 0));
    }

    private async Task<IEnumerable<SiteSetting>> EnhancedAsync(SiteRuntime site, IReadOnlyList<string> names, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var query = FetchQuery.From("powerpagecomponent").Select("name", "content", "statecode")
            .Where("powerpagesiteid", Comparison.Equal, site.WebsiteId).Where("powerpagecomponenttype", Comparison.Equal, SiteSettingType)
            .Where("name", Comparison.In, names);
        var rows = await dataverse.QueryAsync(site.Environment, query, purpose, cancellationToken);
        return rows.Select(row => FromContent(row.Get<string>("name"), row.Get<int?>("statecode") is 0, row.Get<string>("content") ?? ""));
    }

    private static SiteSetting FromContent(string? name, bool isActive, string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
            var root = document.RootElement;
            var isInline = !root.TryGetProperty("source", out var source) || source.ValueKind is JsonValueKind.Null || (source.TryGetInt32(out var number) && number == 0);
            return new SiteSetting(name, root.TryGetProperty("value", out var value) ? value.GetString() : null, isActive, isInline);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return new SiteSetting(name, null, isActive, true) { IsReadable = false };
        }
    }
}

/// <summary>One row of a setting.</summary>
/// <param name="Name">As the maker wrote it.</param>
/// <param name="Value">Null when it has none.</param>
/// <param name="IsActive">False: somebody has deactivated the row.</param>
/// <param name="IsInline">False: the value comes from an environment variable, which nobody reads here.</param>
internal sealed record SiteSetting(string? Name, string? Value, bool IsActive, bool IsInline)
{
    /// <summary>False when the row is not in the form of a setting.</summary>
    public bool IsReadable { get; init; } = true;
}
