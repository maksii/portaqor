using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>What the checks of all writes have in common.</summary>
internal sealed partial class WriteRules(CallerReader callers, AccessColumns columns, ITableCatalog catalog, Registrations registrations, PortaqorSettings settings, ILogger<WriteRules> logger)
{
    public ValueTask<Caller> CallerAsync(CallState call, CancellationToken cancellationToken) => callers.ReadAsync(call.ForCheck(), MaxAge(call), cancellationToken);

    /// <summary>The table of a registration. Its existence was checked at the start.</summary>
    public async ValueTask<TableInfo> TableAsync(CallState call, string? name, CancellationToken cancellationToken) =>
        (name is null ? null : await catalog.FindAsync(call.Site.Environment, name, cancellationToken)) ?? throw new InvalidOperationException($"{call.Name} has no table '{name}'.");

    public StampDefinition? Stamp(string table) => registrations.Stamps.GetValueOrDefault(table);

    /// <summary>What an evaluator may see: not the input of a file operation, because that is a type of Portaqor.</summary>
    public static object? InputOf(CallState call) => call.Definition is OperationDefinition { IsFileAction: true } ? null : call.Input;

    public static void Require(DataRules rules, Privilege privilege)
    {
        if (!rules.Named.HasFlag(privilege)) throw new InvalidOperationException($"{rules.Label} does not declare Privilege.{privilege}.");
    }

    /// <summary>
    /// The values with a table in every lookup. A column that is not declared and a value that does not fit throw: they are mistakes of the handler,
    /// and nothing is left out silently.
    /// </summary>
    public static Dictionary<string, object?> Declared(CallState call, DataRules rules, TableInfo table, IReadOnlyDictionary<string, object?> values)
    {
        var result = new Dictionary<string, object?>(values.Count, StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            if (!Names.IsColumn(name) || ProtectedNames.IsSecretColumn(table.Name, name) || name == table.PrimaryKey) throw new InvalidOperationException($"{rules.Label}: '{name}' cannot be written.");
            if (!table.TryGetColumn(name, out var column)) throw new InvalidOperationException($"{rules.Label}: the table '{table.Name}' has no column '{name}'.");
            if (column.Kind is not ColumnKind.Lookup)
            {
                if (!rules.Writes.Contains(name)) throw new InvalidOperationException($"{rules.Label}: '{name}' is not in Writes.");
                if (!Fits(column.Kind, value)) throw new InvalidOperationException($"{rules.Label}: '{name}' holds {column.Kind} and cannot be written with a {value!.GetType().Name}.{ValueWriter.Takes(column.Kind)}");
                if (value is string text && table.Name == "annotation" && name == "notetext" && HasMarkup(text))
                    throw PortaqorException.InvalidField(name, "A note cannot contain HTML: '<' cannot be followed by a letter, '/', '!' or '?'.");
                result.Add(name, CopyValue(value));
                continue;
            }

            var declared = rules.Lookups.Where(link => link.Name == name).ToList();
            if (declared.Count == 0) throw new InvalidOperationException($"{rules.Label}: the lookup '{name}' is not declared with Lookup.");
            var target = value switch
            {
                null => (RowReference?)null,
                RowReference reference => reference,
                Guid id when declared is [var only] => new RowReference(only.Table, id),
                Guid => throw new InvalidOperationException($"{rules.Label}: '{name}' leads to several tables. Write a RowReference."),
                _ => throw new InvalidOperationException($"{rules.Label}: '{name}' is a lookup and cannot be written with a {value.GetType().Name}."),
            };
            if (target is { } row)
            {
                var link = declared.Find(link => link.Table == row.Table) ?? throw new InvalidOperationException($"{rules.Label}: '{name}' to '{row.Table}' is not declared with Lookup.");
                if (!column.Targets.Contains(row.Table) || row.Id == Guid.Empty) throw new InvalidOperationException($"{rules.Label}: '{name}' cannot point to this row of '{row.Table}'.");
                ThrowIfOtherId(call, rules, link, row.Id);
            }

            result.Add(name, target);
        }

        return result;
    }

    // The only mutable value accepted by Fits. A handler or an evaluator may keep its own copy after the check.
    public static object? CopyValue(object? value) => value is int[] choices ? choices.Clone() : value;

    /// <summary>
    /// The portal shows the text of a note as HTML to whoever may read the note. Refused is what starts a tag, a comment or a declaration there.
    /// Writes of the server code as the application do not come here.
    /// </summary>
    private static bool HasMarkup(string text)
    {
        for (var at = text.IndexOf('<'); at >= 0 && at + 1 < text.Length; at = text.IndexOf('<', at + 1))
            if (char.IsAsciiLetter(text[at + 1]) || text[at + 1] is '/' or '!' or '?') return true;
        return false;
    }

    /// <summary>With a field of the input the handler can link only the row that was checked before it ran.</summary>
    public static void ThrowIfOtherId(CallState call, DataRules rules, LinkRule link, Guid id)
    {
        if (link.Id is { } field && (call.Input is not { } input || field(input) != id))
            throw new InvalidOperationException($"{rules.Label}: '{link.Name}' can only be linked to the row that the input names.");
    }

    /// <summary>
    /// Refuses names that decide about access and are not in <c>ChangesAccess</c>. The start has checked it, but an administrator can add a permission
    /// at any time.
    /// </summary>
    public async ValueTask ThrowIfDecidesAsync(CallState call, DataRules rules, TableInfo table, IEnumerable<string> names, Caller caller, CancellationToken cancellationToken)
    {
        var asked = names.Where(name => !rules.ChangesAccess.Contains(name)).ToList();
        if (asked.Count == 0) return;
        var decide = await ColumnsAsync(caller, cancellationToken);
        foreach (var name in asked)
        {
            if (AccessColumns.Decides(decide, table, name) is not { } what) continue;
            LogAccessColumn(logger, rules.Label, table.Name, name, what);
            throw Denied($"'{name}' of '{table.Name}' decides about access ({what}), and {rules.Label} does not declare it with ChangesAccess.");
        }
    }

    /// <summary>
    /// Why no row of the table can be updated, or null: the stamp column for changes decides about access, so writing it could give the contact
    /// rights. The start refuses that, but an administrator can add a permission at any time. A new row is the contact's own.
    /// </summary>
    public async ValueTask<string?> StampProblemAsync(DataRules rules, TableInfo table, Caller caller, CancellationToken cancellationToken) =>
        Stamp(table.Name)?.OnUpdate is { } column && AccessColumns.Decides(await ColumnsAsync(caller, cancellationToken), table, column) is { } what
            ? $"{OriginatorStamp.Decides(table.Name, column, what)} {rules.Label} cannot update a row."
            : null;

    public async ValueTask ThrowIfStampDecidesAsync(DataRules rules, TableInfo table, Caller caller, CancellationToken cancellationToken)
    {
        if (await StampProblemAsync(rules, table, caller, cancellationToken) is not { } problem) return;
        LogStampColumn(logger, problem);
        throw Denied(problem);
    }

    /// <summary>
    /// Why the application may not write these columns for this call, or null. It may write what column security hides from the user of the contact.
    /// Written as that user, Dataverse decides itself.
    /// </summary>
    public static string? SecuredForApplication(Caller caller, DataRules rules, TableInfo table, IEnumerable<string> names) =>
        caller.IsEnhanced && rules.Rule.Contains<BaselineRule>() && names.FirstOrDefault(name => table.TryGetColumn(name, out var column) && column.IsSecured) is { } secured
            ? $"'{secured}' of '{table.Name}' is protected by column security, so {rules.Label} cannot write it on a site with enhanced authorization."
            : null;

    public async ValueTask ThrowIfRemovesMoreAsync(DataRules rules, TableInfo table, Caller caller, CancellationToken cancellationToken)
    {
        if (rules.DeletesChildRows || AccessColumns.RemovedWith(await ColumnsAsync(caller, cancellationToken), table) is not { } what) return;
        throw Denied($"A row of '{table.Name}' cannot be deleted: {what}, and {rules.Label} does not declare DeletesChildRows.");
    }

    public static PortaqorException Denied(string reason) => new(ErrorCode.Denied, reason);

    private async ValueTask<IReadOnlyDictionary<(string Table, string Name), string>> ColumnsAsync(Caller caller, CancellationToken cancellationToken)
    {
        try
        {
            return await columns.OfAsync(caller.Environment, caller.MaxAge, caller.Purpose, cancellationToken);
        }
        catch (Exception exception) when (CallerReader.IsRefusal(exception))
        {
            throw new PortaqorException(ErrorCode.Denied, $"The permissions of a site of '{caller.Environment.Name}' cannot be read, so nobody knows which columns decide about access.", exception);
        }
    }

    private TimeSpan MaxAge(CallState call) => call.Definition?.MaxDecisionAge ?? settings.MaxDecisionAge;

    private static bool Fits(ColumnKind kind, object? value) => (kind, value) switch
    {
        (_, null) => kind is not (ColumnKind.Id or ColumnKind.Other),
        (ColumnKind.Text, string) => true,
        (ColumnKind.Number, int or long) => true,
        (ColumnKind.Decimal, decimal or double or int or long) => true,
        (ColumnKind.YesNo, bool) => true,
        (ColumnKind.Choice, int) => true,
        (ColumnKind.Choices, int[]) => true,
        (ColumnKind.Time, DateTimeOffset) => true,
        (ColumnKind.Date, DateOnly) => true,
        _ => false,
    };

    [LoggerMessage(Level = LogLevel.Error, Message = "{Registration} was refused: the column or relationship '{Name}' of '{Table}' decides about access, it is used by {What}. Declare it with ChangesAccess when that is intended")]
    private static partial void LogAccessColumn(ILogger logger, string registration, string table, string name, string what);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Problem}")]
    private static partial void LogStampColumn(ILogger logger, string problem);
}
