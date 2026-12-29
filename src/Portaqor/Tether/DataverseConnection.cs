using System.Text.Json;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>Requests for the originator of a call, each with the access that Threshold decided, and as the caller that it names.</summary>
internal sealed class DataverseConnection(
    DataverseClient client, DataverseReader reader, DataverseWriter writer, NoteFiles files, QueryCompiler compiler, ITableCatalog catalog, PageTokens tokens, TimeProvider time) : IDataverseConnection
{
    /// <summary>Rows on a page of a consumer's list.</summary>
    public const int LargestPage = 500;

    public async Task<Privilege?> RightsAsync(CallState call, RowAccess.Mapped access, string table, Guid id, CancellationToken cancellationToken)
    {
        var info = await catalog.FindAsync(call.Site.Environment, table, cancellationToken) ?? throw new InvalidOperationException($"Dataverse '{call.Site.Environment.Name}' has no table '{table}'.");
        return await ReadRightsAsync(client, Sender(call, access), info, id, cancellationToken);
    }

    internal static async Task<Privilege?> ReadRightsAsync(DataverseClient client, DataverseSender sender, TableInfo info, Guid id, CancellationToken cancellationToken)
    {
        const string message = "RetrievePrincipalAccess";
        var target = Uri.EscapeDataString($"{{\"@odata.id\":\"{info.EntitySet}({id:D})\"}}");
        var request = DataverseRequest.Get($"systemusers({sender.ActsAs!.Id:D})/Microsoft.Dynamics.CRM.{message}(Target=@t)?@t={target}", message);
        try
        {
            using var answer = await client.SendAsync(sender, request, cancellationToken);
            var rights = answer.Json is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("AccessRights"u8, out var text) && text.GetString() is { } found
                ? found.Split(", ") : throw new PortaqorException(ErrorCode.Failed, "Dataverse sent the rights to a row in another form than expected.");
            return Enum.GetValues<Privilege>().Where(privilege => privilege is not Privilege.None && rights.Contains($"{privilege}Access")).Aggregate(Privilege.None, (all, one) => all | one);
        }
        catch (PortaqorException exception) when (exception.InnerException is DataverseException { Code: DataverseProblem.NotUserOwned })
        {
            return null;
        }
    }

    public async Task<CheckedRow?> FindAsync(CallState call, RowAccess access, string table, Guid id, IReadOnlyCollection<string> columns, CancellationToken cancellationToken)
    {
        if (FilterOf(access) is not { } filter) return null;
        var plan = await CompileAsync(call, table, columns, cancellationToken);
        var checkedAt = time.GetTimestamp();
        var named = RowPredicate.Equal(plan.Table.PrimaryKey, id);
        // What the rule demands beside the baseline, through tables that the user of the contact may not be able to read.
        if (access is RowAccess.Mapped { Beside: not RowPredicate.EveryRow and var beside }
            && (await reader.FindManyAsync(DataverseSender.For(call), [(plan.Table, RowPredicate.AllOf(named, beside))], cancellationToken))[0] is null) return null;
        var result = await reader.ReadAsync(Sender(call, access), plan, RowPredicate.AllOf(named, filter), new QueryPage(1), cancellationToken);
        if (result.Rows.Count == 0) return null;
        return result.Rows is [var row] && row.Id == id ? Checked(row, checkedAt, access)
            : throw new PortaqorException(ErrorCode.Failed, $"Dataverse answered with another row of '{table}' than the one that was asked for.");
    }

    public async Task<Page<Row>> QueryAsync(CallState call, RowAccess access, DataRules rules, FetchQuery query, PageRequest page, CancellationToken cancellationToken)
    {
        if (query.Root.Name != rules.Table) throw new InvalidOperationException($"{rules.Label} is registered for '{rules.Table}' and cannot query '{query.Root.Name}'.");
        if (page.Size is < 1 or > LargestPage) throw new PortaqorException(ErrorCode.Invalid, $"A page has 1 to {LargestPage} rows, not {page.Size}.");
        if (FilterOf(access) is not { } filter) return new Page<Row>([], null);
        // A token of one caller reads nothing for another one.
        var actor = access is RowAccess.Mapped mapped ? $"mapped:{mapped.User.Id:D}" : "application";
        var scope = PageTokens.ScopeOf(call, actor, query.Root, page.Size, page.Token);
        var wanted = page.Token is { } token ? tokens.Read(scope, token, page.Size) : new QueryPage(page.Size);
        var plan = await compiler.CompileAsync(call.Site.Environment, query.Root, QueryUse.Declared, rules, cancellationToken);
        if (query.MatchesNothing) return new Page<Row>([], null);
        var result = await reader.ReadAsync(Sender(call, access), plan, filter, wanted, cancellationToken);
        return new Page<Row>(result.Rows, result.Next is { } next ? tokens.Write(scope, next) : null);
    }

    public async Task<IReadOnlyList<bool>> ExistAsync(CallState call, IReadOnlyList<(string Table, RowPredicate Where)> questions, CancellationToken cancellationToken)
    {
        var asked = new (TableInfo, RowPredicate)[questions.Count];
        for (var i = 0; i < asked.Length; i++)
        {
            var table = questions[i].Table;
            asked[i] = (await catalog.FindAsync(call.Site.Environment, table, cancellationToken) ?? throw new InvalidOperationException($"Dataverse '{call.Site.Environment.Name}' has no table '{table}'."), questions[i].Where);
        }

        return [.. (await reader.FindManyAsync(DataverseSender.For(call), asked, cancellationToken)).Select(found => found is not null)];
    }

    public async Task<CheckedRow?> UpdateAsync(CallState call, CheckedUpdate update, CancellationToken cancellationToken)
    {
        var row = update.Row;
        Writable(row.Access);
        var plan = await CompileAsync(call, row.Table, [.. row.Values.Values.Keys.Where(name => !name.Contains('@', StringComparison.Ordinal))], cancellationToken);
        var checkedAt = time.GetTimestamp();
        var changed = await writer.UpdateAsync(Sender(call, row.Access), row.Table, new RowToWrite(row.Id, update.Values), row.ETag, plan.Shape, cancellationToken);
        return changed is null ? null : Checked(changed, checkedAt, row.Access);
    }

    public Task CreateAsync(CallState call, CheckedCreate create, CancellationToken cancellationToken)
    {
        Writable(create.Access);
        return writer.CreateAsync(Sender(call, create.Access), create.Table, new RowToWrite(create.Id, create.Values), cancellationToken);
    }

    public async Task<IReadOnlyList<PortaqorException?>> CreateManyAsync(CallState call, IReadOnlyList<CheckedCreate> creates, CancellationToken cancellationToken)
    {
        if (creates.Count == 0) return [];
        var table = creates[0].Table;
        foreach (var create in creates)
        {
            Writable(create.Access);
            if (create.Table != table) throw new InvalidOperationException("One bulk write is for one table.");
        }

        // A request has one caller, so the rows of each one are sent on their own.
        var errors = new PortaqorException?[creates.Count];
        foreach (var same in creates.Index().GroupBy(create => (create.Item.Access as RowAccess.Mapped)?.User))
        {
            var rows = same.ToList();
            var answers = await writer.CreateManyAsync(Sender(call, rows[0].Item.Access), table, [.. rows.Select(row => new RowToWrite(row.Item.Id, row.Item.Values, row.Item.IsChosen))], cancellationToken);
            for (var i = 0; i < rows.Count; i++) errors[rows[i].Index] = answers[i];
        }

        return errors;
    }

    public Task DeleteAsync(CallState call, CheckedRow row, CancellationToken cancellationToken)
    {
        Writable(row.Access);
        return writer.DeleteAsync(Sender(call, row.Access), row.Table, row.Id, row.ETag, cancellationToken);
    }

    public Task LinkAsync(CallState call, CheckedLink link, CancellationToken cancellationToken)
    {
        Writable(link.Row.Access);
        return writer.LinkAsync(Sender(call, link.Row.Access), new(link.Row.Table, link.Row.Id), link.Relationship, link.Other, cancellationToken);
    }

    public Task UnlinkAsync(CallState call, CheckedLink link, CancellationToken cancellationToken)
    {
        Writable(link.Row.Access);
        return writer.UnlinkAsync(Sender(call, link.Row.Access), new(link.Row.Table, link.Row.Id), link.Relationship, link.Other, cancellationToken);
    }

    public Task<Stream> OpenNoteFileAsync(CallState call, CheckedRow note, CancellationToken cancellationToken)
    {
        Writable(note.Access);
        return files.OpenAsync(Sender(call, note.Access), note.Id, cancellationToken);
    }

    public Task CreateNoteFileAsync(CallState call, CheckedCreate note, Stream content, Func<CancellationToken, Task> beforeCommit, CancellationToken cancellationToken)
    {
        Writable(note.Access);
        return files.UploadAsync(Sender(call, note.Access), new RowToWrite(note.Id, note.Values), true, content, beforeCommit, cancellationToken);
    }

    public Task ReplaceNoteFileAsync(CallState call, CheckedUpdate note, Stream content, Func<CancellationToken, Task> beforeCommit, CancellationToken cancellationToken)
    {
        Writable(note.Row.Access);
        return files.UploadAsync(Sender(call, note.Row.Access), new RowToWrite(note.Row.Id, note.Values), false, content, beforeCommit, cancellationToken);
    }

    /// <summary>Labels only as the registration of the call allows them.</summary>
    private Task<QueryPlan> CompileAsync(CallState call, string table, IReadOnlyCollection<string> columns, CancellationToken cancellationToken) =>
        compiler.CompileAsync(call.Site.Environment, table, columns, QueryUse.Internal, call.Definition?.Data is { } rules && rules.Table == table ? rules : null, cancellationToken);

    private static CheckedRow Checked(Row row, long checkedAt, RowAccess access) =>
        new(row.Table, row.Id, row.Values.GetValueOrDefault(Row.VersionColumn) as string ?? "", row, checkedAt, access);

    /// <summary>The filter that goes into the query, or null when no row may be seen.</summary>
    private static RowPredicate? FilterOf(RowAccess access) => access switch
    {
        RowAccess.Filtered filtered => filtered.Where,
        RowAccess.Refused => null,
        _ => throw new InvalidOperationException($"{access.GetType().Name} is no access."),
    };

    /// <summary>The one place that decides as whom the requests of a call go.</summary>
    private static DataverseSender Sender(CallState call, RowAccess access) =>
        access is RowAccess.Mapped mapped ? DataverseSender.For(call) with { ActsAs = mapped.User } : DataverseSender.For(call);

    private static void Writable(RowAccess access)
    {
        if (FilterOf(access) is null) throw new PortaqorException(ErrorCode.Denied, "The row may not be written.");
    }
}
