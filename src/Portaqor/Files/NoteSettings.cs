using System.Text.Json;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Tether;
using Portaqor.Threshold;

namespace Portaqor.Files;

/// <summary>
/// Settings outside Portaqor that decide about notes: the limits of each environment and the marker of each site. Kept for a minute. What cannot be
/// read is not remembered, and the operation then fails. Singleton.
/// </summary>
internal sealed class NoteSettings
{
    /// <summary>Notes whose text starts with this are for the portal, unless the site says something else.</summary>
    public const string DefaultMarker = "*WEB*";

    /// <summary>Name of the site setting for another marker.</summary>
    public const string MarkerSetting = "KnowledgeManagement/NotesFilter";

    private const int SiteSettingType = 9;
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);

    private readonly IApplicationConnection _dataverse;
    private readonly ITableCatalog _catalog;
    private readonly Registrations _registrations;
    private readonly Notices _notices;
    private readonly FactCache<EnvironmentRuntime, NoteLimits> _limits;
    private readonly FactCache<SiteRuntime, Marker> _markers;

    public NoteSettings(IApplicationConnection dataverse, ITableCatalog catalog, Registrations registrations, Notices notices, TimeProvider time)
    {
        (_dataverse, _catalog, _registrations, _notices) = (dataverse, catalog, registrations, notices);
        _limits = new(time, int.MaxValue, _ => 1, (keys, purpose, token) => ReadEachAsync(keys, key => ReadLimitsAsync(key, purpose, token)));
        _markers = new(time, int.MaxValue, _ => 1, (keys, purpose, token) => ReadEachAsync(keys, key => ReadMarkerAsync(key, purpose, token)));
    }

    public async ValueTask<NoteLimits> LimitsAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) =>
        (await _limits.GetAsync(environment, MaxAge, DataversePurpose.Pages, cancellationToken)).Value;

    /// <summary>What the text of a note starts with when contacts may see it. A setting that is not clear refuses everybody.</summary>
    public async ValueTask<string> MarkerAsync(SiteRuntime site, CancellationToken cancellationToken)
    {
        var marker = (await _markers.GetAsync(site, MaxAge, DataversePurpose.Pages, cancellationToken)).Value;
        return marker.Text ?? throw new PortaqorException(ErrorCode.Denied, $"The site '{site.Name}' has no usable marker for notes: {marker.Problem}");
    }

    private static async Task<IReadOnlyDictionary<TKey, Fact<T>>> ReadEachAsync<TKey, T>(IReadOnlyList<TKey> keys, Func<TKey, Task<T>> read) where TKey : notnull
    {
        var facts = new Dictionary<TKey, Fact<T>>(keys.Count);
        foreach (var key in keys) facts.Add(key, new Fact<T>(await read(key)));
        return facts;
    }

    private async Task<NoteLimits> ReadLimitsAsync(EnvironmentRuntime environment, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var query = FetchQuery.From("organization").Select("maxuploadfilesize", "blockedattachments", "blockedmimetypes", "allowedmimetypes");
        var limits = await _dataverse.QueryAsync(environment, query, purpose, cancellationToken) is [var only]
            ? NoteLimits.From(only)
            : throw new PortaqorException(ErrorCode.Failed, $"The settings of the environment '{environment.Name}' cannot be read.");
        _notices.Set($"files/limits/{environment.Name}", [.. Uploads(environment).SelectMany(operation => Problems(operation, limits))], environment);
        return limits;
    }

    private IEnumerable<OperationDefinition> Uploads(EnvironmentRuntime environment) =>
        _registrations.Operations.Values.Where(operation => operation is { IsFileAction: true, File: not null } && operation.Sites.Any(site => site.Environment == environment));

    private static IEnumerable<string> Problems(OperationDefinition operation, NoteLimits limits)
    {
        if (operation.File!.MaxBytes > limits.MaxBytes)
            yield return $"{operation.Label} accepts files up to {operation.File.MaxBytes} bytes, but the environment takes at most {limits.MaxBytes}. An administrator can raise the maximum file size for attachments.";
        foreach (var extension in operation.File.Extensions.Order(StringComparer.Ordinal))
        {
            if (limits.Problem(extension) is { } problem) yield return $"{operation.Label}: {problem}";
        }
    }

    /// <summary>The setting is a row of its own in the standard data model, and JSON in a component in the enhanced one.</summary>
    private async Task<Marker> ReadMarkerAsync(SiteRuntime site, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var environment = site.Environment;
        var found = await _catalog.FindAsync(environment, "powerpagesite", cancellationToken) is not null
            && await _dataverse.QueryAsync(environment, FetchQuery.From("powerpagesite").Select("powerpagesiteid").Where("powerpagesiteid", Comparison.Equal, site.WebsiteId), purpose, cancellationToken) is [_]
            ? await EnhancedAsync(site, purpose, cancellationToken)
            : await StandardAsync(site, purpose, cancellationToken);
        // Dataverse also finds names that differ in accents or in spaces at the end.
        var settings = found.Where(setting => string.Equals(setting.Name, MarkerSetting, StringComparison.OrdinalIgnoreCase)).ToList();
        var marker = settings switch
        {
            [] => new Marker(DefaultMarker, null),
            [var only] => Judge(only),
            _ => new Marker(null, "it exists several times."),
        };
        _notices.Set($"files/marker/{site.Name}", marker.Problem is { } problem ? [$"File operations are refused: the site setting {MarkerSetting} is not usable, because {problem}"] : [], site.Environment, site);
        return marker;
    }

    private static Marker Judge(Setting setting) => setting switch
    {
        { IsActive: false } => new Marker(null, "it is inactive. Delete it to use the default."),
        { IsInline: false } => new Marker(null, "its value comes from an environment variable."),
        { Value: not { Length: >= 3 } } => new Marker(null, "it has fewer than 3 characters."),
        { Value: { } value } when value.AsSpan().Trim().Length != value.Length => new Marker(null, "it starts or ends with white space."),
        _ => new Marker(setting.Value, null),
    };

    private async Task<List<Setting>> StandardAsync(SiteRuntime site, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        // Without the table nobody knows whether the site has another marker.
        var table = await _catalog.FindAsync(site.Environment, "adx_sitesetting", cancellationToken)
            ?? throw new PortaqorException(ErrorCode.Failed, $"The site settings of '{site.Name}' cannot be read.");
        // Older versions of the portal have no other source than the value itself.
        var hasSource = table.Columns.ContainsKey("adx_source");
        var query = FetchQuery.From(table.Name).Select("adx_name", "adx_value", "statecode")
            .Where("adx_websiteid", Comparison.Equal, site.WebsiteId).Where("adx_name", Comparison.Equal, MarkerSetting);
        if (hasSource) query = query.Select("adx_source");
        var rows = await _dataverse.QueryAsync(site.Environment, query, purpose, cancellationToken);
        return
        [
            .. rows.Select(row => new Setting(
                row.Get<string>("adx_name"), row.Get<string>("adx_value"), row.Get<int?>("statecode") is 0, !hasSource || row.Get<int?>("adx_source") is null or 0)),
        ];
    }

    private async Task<List<Setting>> EnhancedAsync(SiteRuntime site, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var query = FetchQuery.From("powerpagecomponent").Select("name", "content", "statecode")
            .Where("powerpagesiteid", Comparison.Equal, site.WebsiteId).Where("powerpagecomponenttype", Comparison.Equal, SiteSettingType)
            .Where("name", Comparison.Equal, MarkerSetting);
        var rows = await _dataverse.QueryAsync(site.Environment, query, purpose, cancellationToken);
        return [.. rows.Select(row => FromContent(row.Get<string>("name"), row.Get<int?>("statecode") is 0, row.Get<string>("content") ?? ""))];
    }

    private static Setting FromContent(string? name, bool isActive, string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
            var root = document.RootElement;
            var isInline = !root.TryGetProperty("source", out var source) || source.ValueKind is JsonValueKind.Null || (source.TryGetInt32(out var number) && number == 0);
            return new Setting(name, root.TryGetProperty("value", out var value) ? value.GetString() : null, isActive, isInline);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Without a value it is refused.
            return new Setting(name, null, isActive, true);
        }
    }

    /// <summary>Exactly one member is set.</summary>
    private sealed record Marker(string? Text, string? Problem);

    private sealed record Setting(string? Name, string? Value, bool IsActive, bool IsInline);
}

/// <summary>
/// Reads the settings of notes before the first call, so that staff learn about a mistake at the start. Whatever is wrong refuses the file
/// operations and nothing else, so it is no error of the start.
/// </summary>
internal sealed class NotesCheck(NoteSettings settings, Registrations registrations) : IEnvironmentCheck
{
    public int Order => 60;

    public async Task CheckAsync(StartupReport report, EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        var sites = registrations.Operations.Values.Where(operation => operation.IsFileAction).SelectMany(operation => operation.Sites)
            .Where(site => site.Environment == environment).Distinct().ToList();
        if (sites.Count == 0) return;
        await settings.LimitsAsync(environment, cancellationToken);
        foreach (var site in sites)
        {
            try
            {
                await settings.MarkerAsync(site, cancellationToken);
            }
            catch (PortaqorException exception) when (exception.Code is ErrorCode.Denied)
            {
                // It is among the notices already.
            }
        }
    }
}
