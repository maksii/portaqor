namespace Sample.Hosting;

/// <summary>One Dataverse environment and the portals of the settings that are on it.</summary>
/// <param name="Name">As in <c>Portaqor:Environments</c>.</param>
/// <param name="Sites">The names in <c>Portaqor:Sites</c>.</param>
/// <param name="Primary">Staff roles are read there, and its names of work have no suffix.</param>
public sealed record SampleEnvironment(string Name, string[] Sites, bool Primary)
{
    /// <summary>A schedule, a catch-up or a caller belongs to one environment, so its name must differ from that of the others.</summary>
    public string Suffix => Primary ? "" : $"-{Name}";
}

/// <summary>Reads from the settings which portals there are. Work that needs no page is registered once for each environment.</summary>
public static class SampleSites
{
    public static SampleEnvironment[] Read(IConfiguration settings)
    {
        var environments = settings.GetSection("Portaqor:Environments").GetChildren().ToList();
        var primary = environments.Count > 1
            ? environments.FirstOrDefault(entry => string.Equals(entry["Primary"], "true", StringComparison.OrdinalIgnoreCase))?.Key
            : environments.SingleOrDefault()?.Key ?? settings["Portaqor:Dataverse:Name"] ?? "main";

        var sites = settings.GetSection("Portaqor:Sites").GetChildren().Select(site => (Name: site.Key, Environment: site["Environment"])).ToList();
        if (settings["Portaqor:Site:Name"] is { } single) sites.Add((single, settings["Portaqor:Site:Environment"]));

        return
        [
            .. sites.GroupBy(site => site.Environment ?? primary ?? "", site => site.Name, StringComparer.Ordinal)
                .Select(group => new SampleEnvironment(group.Key, [.. group], group.Key == primary))
                .OrderBy(environment => environment.Name, StringComparer.Ordinal),
        ];
    }
}
