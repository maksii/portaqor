using Microsoft.Extensions.Hosting;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Pipeline;

/// <summary>
/// What a developer reads when a page uses a name that nobody registered. Only in the environment "Development": everywhere else such a name answers
/// exactly like one that the caller may not use, or strangers could find out which names exist.
/// </summary>
internal sealed class UnknownNames(Registrations registrations, IHostEnvironment environment, PortaqorSettings settings)
{
    private const int LongestName = 100;

    public bool Enabled => environment.IsDevelopment() && !settings.HideDevelopmentHints;

    /// <summary>For <see cref="PageRoute.Hint"/>. Null outside Development.</summary>
    public Func<SiteRuntime, string>? OfOperation(string? name) => Hint(name, "operation", (name, _) =>
        registrations.Operations.ContainsKey(name) ? null
        : registrations.Jobs.ContainsKey(name) ? $"'{name}' is a job. Start it with startJob."
        : $"No operation '{name}' is registered.");

    public Func<SiteRuntime, string>? OfJob(string? name) => Hint(name, "job", (name, site) =>
        registrations.Jobs.TryGetValue(name, out var job) ? job.Sites.Contains(site) && !job.StartableByPages ? $"Pages cannot start the job '{name}', because its registration has no StartableByPages." : null
        : registrations.Operations.ContainsKey(name) ? $"'{name}' is an operation. Call it with run."
        : $"No job '{name}' is registered.");

    /// <param name="name">From the address.</param>
    /// <param name="kind">As in the label of a registration.</param>
    /// <param name="find">Null when the name is registered, but not for this site.</param>
    private Func<SiteRuntime, string>? Hint(string? name, string kind, Func<string, SiteRuntime, string?> find)
    {
        if (name is null || !Enabled) return null;
        return site =>
        {
            var text = IsDisabled(name, kind) ? $"Portaqor:Disabled switches the {kind} '{name}' off."
                : name.Length > LongestName ? $"No {kind} has such a long name."
                : find(name, site) ?? $"The {kind} '{name}' is not registered for the site '{site.Name}'.";
            return $"{text} Only Development says this.";
        };
    }

    private bool IsDisabled(string name, string kind) => registrations.Disabled.Any(label =>
        label == $"{kind} {name}" || (kind == "operation" && label.StartsWith("files ", StringComparison.Ordinal) && name.StartsWith($"{label["files ".Length..]}.", StringComparison.Ordinal)));
}
