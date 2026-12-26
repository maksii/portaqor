using Npgsql;
using Portaqor.Storage;

namespace Portaqor.Hosting;

/// <summary>Finds and runs the command in the arguments of the process.</summary>
internal static class CommandLine
{
    /// <summary>Wrong use of the command line, as other tools report it.</summary>
    public const int UsageError = 2;

    /// <summary>
    /// The command and its arguments, or null to serve. Arguments before a command are settings of the host, as <c>--key=value</c> or
    /// <c>--key value</c>; the host reads a value the same way.
    /// </summary>
    public static (string Name, IReadOnlyList<string> Arguments)? Parse(IReadOnlyList<string> arguments)
    {
        var first = 0;
        while (first < arguments.Count && arguments[first] is ['-' or '/', ..] setting) first += setting.Contains('=') ? 1 : 2;
        return first >= arguments.Count || arguments[first] == "serve" ? null : (arguments[first], [.. arguments.Skip(first + 1)]);
    }

    /// <summary>
    /// Why the command must not run, or null. The host has read the whole command line before, so <c>--environment</c> after a command
    /// has already chosen the settings files: the command would work on other settings than the service and still report success.
    /// </summary>
    public static string? Refusal(IReadOnlyList<string> arguments) =>
        arguments.Any(argument => argument is ['-' or '/', ..]
            && argument.TrimStart('-', '/').Split('=')[0].Equals("environment", StringComparison.OrdinalIgnoreCase))
            ? "--environment after a command is not taken, because the .NET host reads it as its own environment and loads other settings. "
                + $"Name the Dataverse environment with {CommandArguments.Environment}, and the environment of the host with the DOTNET_ENVIRONMENT variable."
            : null;

    public static async Task<int> RunAsync(
        IEnumerable<IPortaqorCommand> commands, string name, IReadOnlyList<string> arguments, TextWriter output, TextWriter errors, CancellationToken cancellationToken)
    {
        var known = commands.OrderBy(command => command.Name, StringComparer.Ordinal).ToList();
        if (known.FirstOrDefault(command => command.Name == name) is not { } command)
        {
            await errors.WriteLineAsync($"'{name}' is not a command.", cancellationToken);
            await WriteHelpAsync(known, errors, cancellationToken);
            return UsageError;
        }

        try
        {
            return await command.RunAsync(arguments, output, cancellationToken);
        }
        catch (CommandUsageException exception)
        {
            await errors.WriteLineAsync(exception.Message, cancellationToken);
            await WriteHelpAsync([command], errors, cancellationToken);
            return UsageError;
        }
        catch (PortaqorException exception)
        {
            await errors.WriteLineAsync(exception.Message, cancellationToken);
            return 1;
        }
        catch (PostgresException exception)
        {
            await errors.WriteLineAsync($"PostgreSQL answered {DatabaseErrors.Describe(exception)}", cancellationToken);
            return 1;
        }
        catch (CommitUnknownException)
        {
            await errors.WriteLineAsync(
                "The connection to PostgreSQL broke while a change was stored, so it is not known whether it was done. Look before you run the command again.", cancellationToken);
            return 1;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await errors.WriteLineAsync("The command was stopped before it ended.", CancellationToken.None);
            return 1;
        }
        catch (NpgsqlException)
        {
            await errors.WriteLineAsync("The connection to PostgreSQL is lost. Run the command again.", cancellationToken);
            return 1;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            // A connection string that cannot be read, of which the text names only the setting, or an output that cannot be written.
            await errors.WriteLineAsync(exception.Message, cancellationToken);
            return 1;
        }
    }

    private static async Task WriteHelpAsync(IEnumerable<IPortaqorCommand> commands, TextWriter errors, CancellationToken cancellationToken)
    {
        await errors.WriteLineAsync("Usage:", cancellationToken);
        foreach (var line in commands.SelectMany(command => command.Usage)) await errors.WriteLineAsync($"  {line}", cancellationToken);
    }
}
