using System.Globalization;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.Traverse;
using Portaqor.Vestige;

namespace Portaqor.Scry;

/// <summary><c>log detail</c>: detailed logging for one contact, operation or job, on every running instance, without a restart.</summary>
internal sealed class LogCommand(
    ILogSwitches switches, IAuditTrail audit, IDatabase database, WorkUnits units, SiteRegistry sites, PortaqorSettings settings, Registrations registrations, IEnumerable<IWorkSource> work) : IPortaqorCommand
{
    private const string Hours = "--hours";

    public string Name => "log";

    public IReadOnlyList<string> Usage { get; } =
    [
        $"log detail contact|operation|job VALUE [{Hours} N] [{CommandArguments.Environment} NAME]    Logs one contact, operation, job or job type in detail, for 1 hour and at most 24.",
        "log detail end ID    Ends it early.",
    ];

    public async Task<int> RunAsync(IReadOnlyList<string> arguments, TextWriter output, CancellationToken cancellationToken)
    {
        var read = new CommandArguments(arguments, Hours, CommandArguments.Environment);
        if (read.Values is not ["detail", var what, var value]) throw new CommandUsageException("log needs detail, what to log and its value.");
        // Before anything else, because an old schema must stay as it is.
        await using (await SchemaVersion.OpenCheckedAsync(database, cancellationToken)) { }
        if (what == "end")
        {
            if (!Guid.TryParse(value, out var id)) throw new CommandUsageException("The ID is not a GUID.");
            await StoreAsync("log.end", sites.Primary.Name, null, id.ToString("D"), unit => switches.End(unit, id), cancellationToken);
            await output.WriteLineAsync("Detailed logging is off.", cancellationToken);
            return 0;
        }

        var (kind, known) = (what, Guid.TryParse(value, out var guid)) switch
        {
            ("contact", var isId) => (LogSwitchKind.Contact, isId),
            ("operation", _) => (LogSwitchKind.Operation, registrations.Operations.ContainsKey(value)),
            ("job", var isId) => (LogSwitchKind.Job, isId || work.SelectMany(source => source.Types).Any(type => type.Name == value)),
            _ => throw new CommandUsageException("Choose contact, operation or job."),
        };
        if (!known) throw new CommandUsageException(kind is LogSwitchKind.Contact ? "The ID of the contact is not a GUID." : $"There is no {what} with the name '{value}'.");
        var hours = Duration(read);
        var environment = read[CommandArguments.Environment] is null ? null : sites.FindEnvironment(read.RequireEnvironment(sites));
        var entry = new LogSwitch(Guid.CreateVersion7(), kind, kind is LogSwitchKind.Contact ? guid.ToString("D") : value, environment, "command", TimeSpan.FromHours(hours));
        // The ID of a contact stands only in its own column, where an erasure finds it.
        var note = $"{kind} {(kind is LogSwitchKind.Contact ? "" : value + " ")}in {environment?.Name ?? "all environments"} for {hours} h";
        await StoreAsync("log.detail", (environment ?? sites.Primary).Name, kind is LogSwitchKind.Contact ? guid : null, note, unit => switches.Add(unit, entry), cancellationToken);
        await output.WriteLineAsync($"Detailed logging is on for {hours} h. To end it early: log detail end {entry.Id:D}", cancellationToken);
        return 0;
    }

    private int Duration(CommandArguments read)
    {
        var maximum = settings.Diagnostics.MaxDetailHours;
        if (maximum == 0) throw new CommandUsageException("Detailed logging is disabled.");
        var hours = 1;
        if (read[Hours] is { } text && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out hours) || hours < 1 || hours > maximum))
            throw new CommandUsageException($"{Hours} is a number from 1 to {maximum}.");
        return hours;
    }

    /// <summary>The change and its audit entry together.</summary>
    private async Task StoreAsync(string action, string environment, Guid? contactId, string note, Action<UnitOfWork> add, CancellationToken cancellationToken)
    {
        var unit = units.Begin();
        add(unit);
        var entry = AuditEntry.ForCommand(environment, null, action) with { Record = contactId is { } id ? new RowReference("contact", id) : null };
        audit.AddComplete(unit, entry, AuditOutcome.Succeeded, [note]);
        // Both statements can run twice.
        unit.VerifyWith((_, _) => Task.FromResult(false));
        await unit.CommitAsync(cancellationToken);
    }
}
