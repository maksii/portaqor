using Microsoft.Extensions.Configuration;
using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Definitions;

/// <summary>The part of a registration model used to generate TypeScript. Never used to serve requests.</summary>
internal sealed record BrowserRegistrations(
    IReadOnlyDictionary<string, OperationDefinition> Operations,
    IReadOnlyDictionary<string, JobDefinition> Jobs,
    IReadOnlyDictionary<string, ScopeDefinition> Scopes,
    IReadOnlyDictionary<string, MessageDefinition> Messages,
    IReadOnlyDictionary<string, StateDefinition> States)
{
    public BrowserRegistrations(Registrations all) : this(all.Operations, all.Jobs, all.Scopes, all.Messages, all.States) { }
}

internal sealed partial class RegistrationsBuilder
{
    /// <summary>
    /// A host with incomplete runtime settings can still describe its page API. Validate the same calls, generated file actions,
    /// scopes and names and apply the same switches, without creating services, running schedules or accepting an incomplete model for use.
    /// </summary>
    public static (BrowserRegistrations Registrations, SiteRegistry Sites) ForContract(
        PortaqorBuilder registered, PortaqorSettings settings, IConfiguration configuration, IServiceProvider services)
    {
        var problems = new List<string>();
        var reader = new SettingsReader(configuration, "Portaqor", new SettingsFindings(problems, []));
        settings = settings with { Disabled = SettingsLoader.Disabled(reader, problems) };
        var sites = ContractSites(registered, settings, problems);
        var builder = new RegistrationsBuilder(registered, settings, sites, services, problems, contractOnly: true);
        foreach (var stamp in registered.Stamps) builder.Stamp(stamp);
        var (operations, jobs, _, scopes, messages, states) = builder.Browser();
        if (problems.Count != 0) throw new PortaqorStartupException([.. problems.Distinct(StringComparer.Ordinal)]);
        foreach (var name in jobs.Keys.Where(builder.JobDisabled).ToArray()) jobs.Remove(name);
        return (new BrowserRegistrations(operations, jobs, scopes, messages, states), sites);
    }

    private static SiteRegistry ContractSites(PortaqorBuilder registered, PortaqorSettings settings, List<string> problems)
    {
        // Only site names and their grouping matter here. A contract never opens a connection.
        var sites = settings.Sites.Where(site => site.Name.Length > 0).ToList();
        if (sites.Count == 0)
        {
            var names = registered.Calls.SelectMany(call => (call.Sites ?? []).Concat(call.SharedWith))
                .Concat(registered.Scopes.SelectMany(scope => (scope.Sites ?? []).Concat(scope.SharedWith)));
            foreach (var name in names.Distinct(StringComparer.Ordinal).OfType<string>())
                sites.Add(new SiteSettings(name, "", "", Guid.Empty, default, default, [], [], "", []));
        }

        foreach (var site in sites)
            if (!Names.IsRegistration(site.Name) || site.Name == "hooks") problems.Add($"'{site.Name}' is not a valid site name.");
        var environments = sites.Select(site => site.Environment).Distinct(StringComparer.Ordinal)
            .Select((name, index) => new EnvironmentSettings(name, new Uri("about:blank"), index == 0)).ToList();
        return new SiteRegistry(settings with { Sites = sites, Environments = environments });
    }
}
