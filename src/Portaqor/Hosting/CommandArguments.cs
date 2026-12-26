using Portaqor.Configuration;

namespace Portaqor.Hosting;

/// <summary>Values in their order, and options such as <c>--hours N</c> anywhere between them.</summary>
internal sealed class CommandArguments
{
    /// <summary>The Dataverse environment. Not <c>--environment</c>, which the .NET host takes as its own environment.</summary>
    public const string Environment = "--dataverse-environment";

    private readonly Dictionary<string, string> _options = new(StringComparer.Ordinal);

    /// <param name="arguments">Those after the name of the command.</param>
    /// <param name="known">The options of this command. Each takes a value and can be given once.</param>
    /// <exception cref="CommandUsageException">Another option, or one without its value.</exception>
    public CommandArguments(IReadOnlyList<string> arguments, params ReadOnlySpan<string> known)
    {
        var values = new List<string>();
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            if (!argument.StartsWith("--", StringComparison.Ordinal)) values.Add(argument);
            else if (!known.Contains(argument)) throw new CommandUsageException($"{argument} is not an option of this command.");
            else if (++i == arguments.Count || !_options.TryAdd(argument, arguments[i])) throw new CommandUsageException($"{argument} needs one value.");
        }

        Values = values;
    }

    public IReadOnlyList<string> Values { get; }

    public string? this[string option] => _options.GetValueOrDefault(option);

    /// <summary>The environment that was named, or the only one.</summary>
    public string RequireEnvironment(SiteRegistry sites)
    {
        if (this[Environment] is { } name)
            return sites.FindEnvironment(name)?.Name ?? throw new CommandUsageException($"There is no environment '{name}'. Known are: {Names(sites)}.");
        return sites.Environments.Count == 1
            ? sites.Environments[0].Name
            : throw new CommandUsageException($"Name the environment with {Environment}. Known are: {Names(sites)}.");
    }

    private static string Names(SiteRegistry sites) => string.Join(", ", sites.Environments.Select(environment => environment.Name));
}
