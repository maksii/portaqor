using System.Text;
using Microsoft.Extensions.Configuration;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Hosting;

/// <summary>
/// <c>contract</c>: the names and types of the registrations for TypeScript, for <c>createClient&lt;Contract&gt;()</c>. It asks neither the database
/// nor Dataverse. The same registrations always give the same file, so a build can compare it.
/// </summary>
internal sealed class ContractCommand(PortaqorModel model, PortaqorBuilder registered, IConfiguration configuration, IServiceProvider services) : IPortaqorCommand
{
    private const string Out = "--out";
    private const string Site = "--site";

    public string Name => "contract";

    public IReadOnlyList<string> Usage { get; } =
    [
        "contract --out FILE [--site NAME]    Writes the names and types of operations, jobs and live updates for TypeScript, such as contract.d.ts.",
    ];

    public async Task<int> RunAsync(IReadOnlyList<string> arguments, TextWriter output, CancellationToken cancellationToken)
    {
        var options = new CommandArguments(arguments, Out, Site);
        if (options.Values.Count > 0 || options[Out] is not { Length: > 0 } path) throw new CommandUsageException($"contract needs {Out} and the file to write.");
        var (registrations, sites) = model.Problems.Count == 0
            ? (new BrowserRegistrations(model.Registrations), model.Sites)
            : RegistrationsBuilder.ForContract(registered, model.Settings, configuration, services);
        var site = options[Site] is { } name ? sites.Find(name) ?? throw new CommandUsageException($"There is no site '{name}'.") : null;
        var text = Write(registrations, site);
        try
        {
            await File.WriteAllTextAsync(path, text, new UTF8Encoding(false), cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await output.WriteLineAsync($"error: {path} cannot be written: {exception.Message}", cancellationToken);
            return 1;
        }

        var operations = registrations.Operations.Values.Count(operation => site is null || operation.Sites.Contains(site));
        var jobs = registrations.Jobs.Values.Count(job => Visible(job, site));
        await output.WriteLineAsync($"Operations: {operations}, jobs: {jobs}. Written to {path}.", cancellationToken);
        return 0;
    }

    private static bool Visible(JobDefinition job, SiteRuntime? site) => site is null || job.Sites.Contains(site) || job.SharedWith.Contains(site);

    /// <summary>What is switched off is not in it, because pages cannot use it.</summary>
    internal static string Write(Registrations registrations, SiteRuntime? site = null) => Write(new BrowserRegistrations(registrations), site);

    private static string Write(BrowserRegistrations registrations, SiteRuntime? site)
    {
        var types = new TypeScriptTypes();
        var operations = Sorted(registrations.Operations).Where(operation => site is null || operation.Sites.Contains(site)).ToList();
        var jobs = Sorted(registrations.Jobs).Where(job => Visible(job, site)).ToList();
        var visibleScopes = Sorted(registrations.Scopes).Where(scope => site is null || scope.IsOn(site)).ToList();
        var messages = Sorted(registrations.Messages).Where(message => site is null || message.Scopes.Count == 0
            || message.Scopes.Any(name => registrations.Scopes[name].IsOn(site))).ToList();
        var states = Sorted(registrations.States).Where(state => state.Scope is not null && state.Options.AnnounceChanges && (site is null || state.Scope.IsOn(site))).ToList();
        var conversations = visibleScopes.Where(scope => scope.Conversation is not null)
            .Select(scope => (scope.Name, scope.Conversation!.Message.Type)).ToList();
        AddCalls(types, operations, jobs, site);
        foreach (var message in messages) types.Add(message.Content.Type, isInput: false);
        foreach (var state in states.Where(state => state.Options.ExportValueType)) types.Add(state.Content.Type, isInput: false);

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
        Section("jobs", jobs.Select(job => (job.Name, Job(types, job, site))));
        var scopes = visibleScopes.Select(scope => TypeScriptTypes.Quote(scope.Name)).ToList();
        text.Append("  scopes: ").Append(scopes.Count == 0 ? "never" : string.Join(" | ", scopes)).Append(";\n");
        Section("conversations", conversations.Select(chat => (chat.Name, $"{{ input: {types.Text(chat.Type, true)}; data: {types.Text(chat.Type, false)} }}")));
        Section("messages", messages.Select(message => (message.Name, types.Text(message.Content.Type, false))));
        Section("states", states.Select(state => (state.Name, state.Options.ExportValueType ? types.Text(state.Content.Type, false) : "never")));
        text.Append("}\n");
        if (declarations.Length > 0) text.Append('\n').Append(declarations.TrimEnd('\n')).Append('\n');
        return text.ToString();

        void Section(string name, IEnumerable<(string Name, string Type)> entries)
        {
            var lines = entries.Select(entry => $"    {TypeScriptTypes.Quote(entry.Name)}: {entry.Type};\n").ToList();
            text.Append(lines.Count == 0 ? $"  {name}: {{}};\n" : $"  {name}: {{\n{string.Concat(lines)}  }};\n");
        }
    }

    private static IEnumerable<T> Sorted<T>(IReadOnlyDictionary<string, T> all) =>
        all.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value);

    // A page can follow a job that it cannot start, so the job is there, but nothing fits its input.
    private static bool Startable(JobDefinition job, SiteRuntime? site) => job.StartableByPages && (site is null || job.Sites.Contains(site));

    private static void AddCalls(TypeScriptTypes types, List<OperationDefinition> operations, List<JobDefinition> jobs, SiteRuntime? site)
    {
        foreach (var call in operations.Concat<CallDefinition>(jobs))
        {
            if (call is not JobDefinition job || Startable(job, site)) types.Add(call.Input.Type, isInput: true);
            types.Add(call.Result.Type, isInput: false);
            if (call is JobDefinition { Progress: { } progress }) types.Add(progress.Type, isInput: false);
        }

        foreach (var input in jobs.SelectMany(job => job.Inputs.Values)) types.Add(input.Input.Type, isInput: true);
    }

    private static string Job(TypeScriptTypes types, JobDefinition job, SiteRuntime? site)
    {
        var inputs = job.Inputs.Values.OrderBy(input => input.Name, StringComparer.Ordinal).Select(input => $"{TypeScriptTypes.Quote(input.Name)}: {types.Text(input.Input.Type, true)}").ToList();
        var progress = job.Progress is null ? "unknown" : types.Text(job.Progress.Type, false);
        return $"{{ input: {(Startable(job, site) ? types.Text(job.Input.Type, true) : "never")}; result: {types.Text(job.Result.Type, false)}; progress: {progress}; "
            + $"inputs: {(inputs.Count == 0 ? "{}" : $"{{ {string.Join("; ", inputs)} }}")} }}";
    }
}
