using System.Text;
using Microsoft.Extensions.Configuration;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Hosting;

/// <summary>
/// Configuration and registrations together, judged once when the host is complete. Until then the host can still add configuration
/// sources. Modules do not use it: they ask DI for <see cref="PortaqorSettings"/>, <see cref="SiteRegistry"/> and
/// <see cref="Definitions.Registrations"/>, which are never incomplete.
/// </summary>
internal sealed class PortaqorModel
{
    public PortaqorModel(IConfiguration configuration, PortaqorBuilder registered, IServiceProvider services)
    {
        var problems = new List<string>();
        Settings = SettingsLoader.Load(configuration, problems);
        Sites = new SiteRegistry(Settings);
        Registrations = RegistrationsBuilder.Build(registered, Settings, Sites, services, problems);
        Problems = [.. problems.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Every mistake, each with its registration or its full key path. Never a secret value.</summary>
    public IReadOnlyList<string> Problems { get; }

    public PortaqorSettings Settings { get; }

    public SiteRegistry Sites { get; }

    public Registrations Registrations { get; }

    /// <summary>Returns itself, or throws with all problems.</summary>
    public PortaqorModel Require() => Problems.Count == 0 ? this : throw new PortaqorStartupException(Problems);
}

/// <summary>The service cannot start. The message lists every problem.</summary>
internal sealed class PortaqorStartupException(IReadOnlyList<string> problems) : Exception(Describe(problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;

    private static string Describe(IReadOnlyList<string> problems)
    {
        var text = new StringBuilder("Portaqor cannot start. Problems: ").Append(problems.Count).Append('.');
        foreach (var problem in problems) text.AppendLine().Append("- ").Append(problem);
        return text.ToString();
    }
}
