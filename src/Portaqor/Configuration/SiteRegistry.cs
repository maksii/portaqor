using System.Collections.Frozen;

namespace Portaqor.Configuration;

/// <summary>One Dataverse environment. There is one instance for each, so it can be a key.</summary>
internal sealed class EnvironmentRuntime(EnvironmentSettings settings)
{
    public string Name { get; } = settings.Name;

    /// <summary>Address without a path.</summary>
    public Uri Url { get; } = settings.Url;

    /// <summary>Where staff roles are read.</summary>
    public bool Primary { get; } = settings.Primary;

    /// <summary>In the order of the configuration.</summary>
    public IReadOnlyList<SiteRuntime> Sites { get; internal set; } = [];

    public override string ToString() => Name;
}

/// <summary>One portal. There is one instance for each, so a cache key with it always carries environment and site.</summary>
internal sealed class SiteRuntime(SiteSettings settings, EnvironmentRuntime environment)
{
    private readonly FrozenSet<string> _origins = settings.Origins.ToFrozenSet(StringComparer.Ordinal);

    public string Name { get; } = settings.Name;

    public EnvironmentRuntime Environment { get; } = environment;

    public Guid WebsiteId { get; } = settings.WebsiteId;

    public PermissionModel Model { get; } = settings.PermissionModel;

    public ActAs ActAs { get; } = settings.ActAs;

    /// <summary>Client ID, issuers, origins and public keys.</summary>
    public SiteSettings Settings { get; } = settings;

    /// <summary>What consumer code sees.</summary>
    public SiteInfo Info { get; } = new(settings.Name, environment.Name, settings.WebsiteId);

    /// <summary>True for an <c>Origin</c> header of this portal, however its scheme, host and default port are written.</summary>
    public bool HasOrigin(string origin) =>
        _origins.Contains(origin) || (NormalizeOrigin(origin) is { } normalized && _origins.Contains(normalized));

    /// <summary>Compare the whole input, because Uri can discard credentials, fragments and normalized path segments.</summary>
    internal static string? NormalizeOrigin(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var origin) || origin.Scheme is not ("https" or "http")
            || (origin.Scheme == "http" && !origin.IsLoopback)) return null;
        var normalized = origin.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        return text.Equals(normalized, StringComparison.OrdinalIgnoreCase)
            || (origin.IsDefaultPort && text.Equals($"{normalized}:{origin.Port}", StringComparison.OrdinalIgnoreCase)) ? normalized : null;
    }

    public override string ToString() => Name;
}

/// <summary>All environments and sites by name.</summary>
internal sealed class SiteRegistry
{
    private readonly FrozenDictionary<string, SiteRuntime> _sites;
    private readonly FrozenDictionary<string, EnvironmentRuntime> _environments;

    public SiteRegistry(PortaqorSettings settings)
    {
        Environments = [.. settings.Environments.Select(environment => new EnvironmentRuntime(environment))];
        _environments = Environments.DistinctBy(environment => environment.Name).ToFrozenDictionary(environment => environment.Name, StringComparer.Ordinal);
        Sites = [.. from site in settings.Sites where _environments.ContainsKey(site.Environment) select new SiteRuntime(site, _environments[site.Environment])];
        _sites = Sites.DistinctBy(site => site.Name).ToFrozenDictionary(site => site.Name, StringComparer.Ordinal);
        foreach (var environment in Environments) environment.Sites = [.. Sites.Where(site => site.Environment == environment)];
    }

    /// <summary>In the order of the configuration.</summary>
    public IReadOnlyList<SiteRuntime> Sites { get; }

    public IReadOnlyList<EnvironmentRuntime> Environments { get; }

    public EnvironmentRuntime Primary => Environments.First(environment => environment.Primary);

    /// <summary>Null for an unknown name. Names are compared exactly.</summary>
    public SiteRuntime? Find(string name) => _sites.GetValueOrDefault(name);

    public EnvironmentRuntime? FindEnvironment(string name) => _environments.GetValueOrDefault(name);
}
