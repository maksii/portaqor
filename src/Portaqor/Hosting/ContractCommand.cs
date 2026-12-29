using System.Text;
using Portaqor.Definitions;

namespace Portaqor.Hosting;

/// <summary>
/// <c>contract</c>: the names and types of the registrations for TypeScript, for <c>createClient&lt;Contract&gt;()</c>. It asks neither the database
/// nor Dataverse. The same registrations always give the same file, so a build can compare it.
/// </summary>
internal sealed class ContractCommand(Registrations registrations) : IPortaqorCommand
{
    private const string Out = "--out";

    public string Name => "contract";

    public IReadOnlyList<string> Usage { get; } =
    [
        "contract --out FILE    Writes the names and types of operations, jobs and live updates for TypeScript, such as contract.d.ts.",
    ];

    public async Task<int> RunAsync(IReadOnlyList<string> arguments, TextWriter output, CancellationToken cancellationToken)
    {
        var options = new CommandArguments(arguments, Out);
        if (options.Values.Count > 0 || options[Out] is not { Length: > 0 } path) throw new CommandUsageException($"contract needs {Out} and the file to write.");
        var text = Write(registrations);
        try
        {
            await File.WriteAllTextAsync(path, text, new UTF8Encoding(false), cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await output.WriteLineAsync($"error: {path} cannot be written: {exception.Message}", cancellationToken);
            return 1;
        }

        await output.WriteLineAsync($"Operations: {registrations.Operations.Count}, jobs: {registrations.Jobs.Count}. Written to {path}.", cancellationToken);
        return 0;
    }

    /// <summary>What is switched off is not in it, because pages cannot use it.</summary>
    internal static string Write(Registrations registrations)
    {
        var types = new TypeScriptTypes();
        var operations = Sorted(registrations.Operations);
        var jobs = Sorted(registrations.Jobs);
        var messages = Sorted(registrations.Messages);
        var states = Sorted(registrations.States).Where(state => state.Scope is not null).ToList();
        var conversations = Sorted(registrations.Scopes).Where(scope => scope.Conversation is not null)
            .Select(scope => (scope.Name, scope.Conversation!.Message.Type)).ToList();
        foreach (var call in operations.Concat<CallDefinition>(jobs))
        {
            if (call is not JobDefinition { StartableByPages: false }) types.Add(call.Input.Type, isInput: true);
            types.Add(call.Result.Type, isInput: false);
            if (call is JobDefinition { Progress: { } progress }) types.Add(progress.Type, isInput: false);
        }

        foreach (var input in jobs.SelectMany(job => job.Inputs.Values)) types.Add(input.Input.Type, isInput: true);
        foreach (var content in messages.Select(message => message.Content).Concat(states.Select(state => state.Content))) types.Add(content.Type, isInput: false);

        foreach (var (_, type) in conversations)
        {
            types.Add(type, isInput: true);
            types.Add(type, isInput: false);
        }

        // First, because it gives the names.
        var declarations = types.Declarations();
        var text = new StringBuilder("// Written by the command \"contract\" of the host. Do not change it by hand: run the command again.\n\n");
        text.Append("export interface Contract {\n");
        Section("operations", operations.Select(operation =>
            (operation.Name, $"{{ input: {types.Text(operation.Input.Type, true)}; result: {types.Text(operation.Result.Type, false)} }}")));
        Section("jobs", jobs.Select(job => (job.Name, Job(job))));
        var scopes = registrations.Scopes.Keys.Order(StringComparer.Ordinal).Select(TypeScriptTypes.Quote).ToList();
        text.Append("  scopes: ").Append(scopes.Count == 0 ? "never" : string.Join(" | ", scopes)).Append(";\n");
        Section("conversations", conversations.Select(chat => (chat.Name, $"{{ input: {types.Text(chat.Type, true)}; data: {types.Text(chat.Type, false)} }}")));
        Section("messages", messages.Select(message => (message.Name, types.Text(message.Content.Type, false))));
        Section("states", states.Select(state => (state.Name, types.Text(state.Content.Type, false))));
        text.Append("}\n");
        if (declarations.Length > 0) text.Append('\n').Append(declarations.TrimEnd('\n')).Append('\n');
        return text.ToString();

        // A page can follow a job that it cannot start, so the job is there, but nothing fits its input.
        string Job(JobDefinition job)
        {
            var inputs = job.Inputs.Values.OrderBy(input => input.Name, StringComparer.Ordinal).Select(input => $"{TypeScriptTypes.Quote(input.Name)}: {types.Text(input.Input.Type, true)}").ToList();
            var progress = job.Progress is null ? "unknown" : types.Text(job.Progress.Type, false);
            return $"{{ input: {(job.StartableByPages ? types.Text(job.Input.Type, true) : "never")}; result: {types.Text(job.Result.Type, false)}; progress: {progress}; "
                + $"inputs: {(inputs.Count == 0 ? "{}" : $"{{ {string.Join("; ", inputs)} }}")} }}";
        }

        void Section(string name, IEnumerable<(string Name, string Type)> entries)
        {
            var lines = entries.Select(entry => $"    {TypeScriptTypes.Quote(entry.Name)}: {entry.Type};\n").ToList();
            text.Append(lines.Count == 0 ? $"  {name}: {{}};\n" : $"  {name}: {{\n{string.Concat(lines)}  }};\n");
        }

        static List<T> Sorted<T>(IReadOnlyDictionary<string, T> all) => [.. all.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value)];
    }
}
