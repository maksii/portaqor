using System.Globalization;
using System.Text.Json.Nodes;

namespace Portaqor.TestKit;

internal sealed partial class Engine
{
    /// <summary>What a body asks for: column values, and related rows to create with it.</summary>
    private sealed record Payload(Dictionary<string, object?> Values, List<(OneToMany Lookup, JsonObject Body)> Parents, List<(string Navigation, JsonObject Body)> Children);

    private Payload Read(TableModel table, JsonObject body)
    {
        var payload = new Payload([], [], []);
        foreach (var (name, value) in body)
        {
            if (name.StartsWith('@') || (name.Contains('@', StringComparison.Ordinal) && !name.EndsWith("@odata.bind", StringComparison.Ordinal))) continue;
            if (name.EndsWith("@odata.bind", StringComparison.Ordinal))
            {
                var navigation = name[..^"@odata.bind".Length];
                var lookups = d.OneToManyList.FindAll(r => r.Referencing == table.Name && r.Navigation == navigation);
                if (lookups.Count == 0)
                    throw DataverseError.Payload(table.SetName, $"Microsoft.OData.ODataException: An undeclared property '{navigation}' which only has property annotations in " +
                        "the payload but no property value was found in the payload. In OData, only declared navigation properties and declared named streams can be " +
                        "represented as properties without values.");
                if (value is null)
                {
                    payload.Values[lookups[0].Column] = null;
                    continue;
                }
                var target = ResolveAddress(value.GetValue<string>());
                // Observed: a bind through the wrong entity set looks for that ID in the right table.
                var expected = lookups.Exists(r => r.Referenced == target.Table.Name) ? target : Resolve(d.Tables[lookups[0].Referenced], target.Id?.ToString() ?? "");
                payload.Values[lookups[0].Column] = new Reference(expected.Table.Name, expected.Require().Id);
                continue;
            }
            if (table.Columns.Values.FirstOrDefault(c => c.Name == name && c.Type != ColumnType.Lookup) is { } column)
            {
                if (column.Writable) payload.Values[name] = Values.FromJson(table, column, value);
                continue;
            }
            if (table.Columns.Values.Any(c => c.Type == ColumnType.Lookup && c.Property == name))
                throw DataverseError.Syntax("CRM do not support direct update of Entity Reference properties, Use Navigation properties instead.");
            var single = d.OneToManyList.Find(r => r.Referencing == table.Name && r.Navigation == name);
            if (single is not null && value is null) payload.Values[single.Column] = null;
            else if (single is not null && value is JsonObject parent) payload.Parents.Add((single, parent));
            else if (value is JsonArray children && (d.OneToManyList.Exists(r => r.Referenced == table.Name && r.CollectionNavigation == name)
                || d.ManyToManyList.Exists(r => r.SchemaName == name && (r.First == table.Name || r.Second == table.Name))))
                payload.Children.AddRange(children.OfType<JsonObject>().Select(child => (name, child)));
            else
                throw DataverseError.Payload(table.SetName, $"Microsoft.Crm.CrmException: Invalid property '{name}' was found in entity 'Microsoft.Dynamics.CRM.{table.Name}'. " +
                    $"---> Microsoft.OData.ODataException: The property '{name}' does not exist on type 'Microsoft.Dynamics.CRM.{table.Name}'. Make sure to only use " +
                    "property names that are defined by the type.");
        }
        return payload;
    }

    private DataverseRow Insert(ApiRequest request, TableModel table, JsonObject body, Dictionary<string, object?>? key = null, Guid? id = null)
    {
        if (table.IsIntersect) throw new DataverseError(400, "0x80040800", $"The 'Create' method does not support entities of type '{table.Name}'.");
        request.Principal.Demand(Rights.Create, table);
        var payload = Read(table, body);
        foreach (var (column, value) in key ?? []) payload.Values.TryAdd(column, value);
        var row = id ?? payload.Values.GetValueOrDefault(table.Id) as Guid? ?? Guid.CreateVersion7();
        if (row == Guid.Empty) row = Guid.CreateVersion7();
        payload.Values.Remove(table.Id);
        if (d.Store.Find(table.Name, row) is not null) throw DataverseError.Exists();
        foreach (var (lookup, parent) in payload.Parents)
            payload.Values[lookup.Column] = new Reference(lookup.Referenced, Insert(request, d.Tables[lookup.Referenced], parent).Id);
        CheckLinks(request, table, payload.Values);
        request.Principal.DemandColumns(table, payload.Values.Where(value => value.Value is not null).Select(value => value.Key));
        var stored = Store(request, table, row, payload.Values);
        DemandReach(request.Principal, stored, null, payload.Values.Values.Any(value => value is Reference));
        foreach (var (navigation, child) in payload.Children)
        {
            var (_, collection, many) = Navigate(table, navigation);
            if (collection is not null)
            {
                var added = Insert(request, d.Tables[collection.Referencing], child);
                Write(added.Table, added.Id, new() { [collection.Column] = new Reference(table.Name, row) }, request.Principal.Id, request.Principal.ApplicationId);
                continue;
            }
            var other = Insert(request, FarTable(table, navigation), child).Id;
            Associate(many!, many!.First == table.Name ? row : other, many.First == table.Name ? other : row, request.Principal.Id);
        }
        return stored;
    }

    private DataverseRow Change(ApiRequest request, DataverseRow row, Dictionary<string, object?> values)
    {
        request.Principal.Demand(Rights.Write, row);
        values.Remove(row.Table.Id);
        var links = values.Where(v => v.Value is Reference && !Equals(v.Value, row[v.Key])).ToDictionary();
        if (links.Count > 0) request.Principal.Demand(Rights.Append, row);
        CheckLinks(request, row.Table, links);
        request.Principal.DemandColumns(row.Table, values.Keys);
        if (values.TryGetValue("statuscode", out var status) && status is int reason && (values.GetValueOrDefault("statecode") ?? row["statecode"]) is int state && reason != state + 1)
            throw new DataverseError(400, "0x80048408", $"{reason} is not a valid status code for state code {row.Table.SchemaName}State.{(state == 0 ? "Active" : "Inactive")} on " +
                $"{row.Table.Name} with Id {row.Id}.");
        var changed = Store(request, row.Table, row.Id, values);
        DemandReach(request.Principal, changed, row, links.Count > 0);
        return changed;
    }

    /// <summary>
    /// Dataverse asks inside the transaction whether the user can read the row as it is now, and append it when it got a lookup. A portal's user whose
    /// filters do not reach it leaves nothing behind.
    /// </summary>
    private void DemandReach(Principal principal, DataverseRow now, DataverseRow? before, bool linked)
    {
        try
        {
            principal.Demand(Rights.Read, now);
            if (!linked) return;
            principal.Demand(Rights.Append, now);
        }
        catch (DataverseError)
        {
            if (before is null) d.Store.Remove(now);
            else d.Store.Put(before.Table, before.Id, before.Copy());
            throw;
        }
    }

    private static void CheckLinks(ApiRequest request, TableModel table, Dictionary<string, object?> values)
    {
        foreach (var reference in values.Values.OfType<Reference>())
        {
            request.Principal.Demand(Rights.Append, table);
            var target = request.Principal.Row(reference);
            request.Principal.Demand(Rights.AppendTo, target);
        }
    }

    private DataverseRow Store(ApiRequest request, TableModel table, Guid id, Dictionary<string, object?> values)
    {
        if (table.Name == "annotation" && values.GetValueOrDefault("documentbody") is string file) CheckFile(values, file.Length);
        foreach (var key in table.Keys.Where(k => k.Columns.Any(values.ContainsKey)))
        {
            var current = d.Store.Find(table.Name, id);
            var wanted = key.Columns.ToDictionary(c => c, c => values.TryGetValue(c, out var value) ? value : current?[c]);
            // A key with an empty column is not checked, as Microsoft documents.
            if (wanted.Values.Any(v => v is null)) continue;
            if (d.Store.All(table.Name).Any(r => r.Id != id && wanted.All(w => Values.Equals(r[w.Key], w.Value))))
                throw DataverseError.KeyViolated(key, string.Join(", ", key.Columns.Select(c => table.Columns[c].SchemaName)));
        }
        return Write(table, id, values, request.Principal.Id, request.Principal.ApplicationId);
    }

    /// <summary>Stores values without any check and fills the columns that Dataverse fills itself.</summary>
    public DataverseRow Write(TableModel table, Guid id, Dictionary<string, object?> values, Guid user, Guid? onBehalf)
    {
        var before = d.Store.Find(table.Name, id);
        var row = before?.Copy() ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!table.IsIntersect)
        {
            var now = d.Time.GetUtcNow().UtcDateTime;
            now = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            var me = new Reference("systemuser", user);
            if (before is null)
            {
                row["createdon"] = values.GetValueOrDefault("overriddencreatedon") ?? now;
                row["createdby"] = me;
                row["statecode"] = 0;
                row["statuscode"] = 1;
                if (onBehalf is { } application) row["createdonbehalfby"] = new Reference("systemuser", application);
                if (table.UserOwned)
                {
                    row["ownerid"] = row["owninguser"] = me;
                    row["owningbusinessunit"] = new Reference("businessunit", d.BusinessUnitId);
                }
                else if (table.Find("organizationid") is { Type: ColumnType.Lookup }) row["organizationid"] = new Reference("organization", d.OrganizationId);
            }
            row["modifiedon"] = now;
            row["modifiedby"] = me;
            row.Remove("modifiedonbehalfby");
            if (onBehalf is { } acting) row["modifiedonbehalfby"] = new Reference("systemuser", acting);
            if (values.TryGetValue("statecode", out var state) && !values.ContainsKey("statuscode")) row["statuscode"] = (int?)state + 1;
        }
        foreach (var (column, value) in values)
            if (value is null) row.Remove(column);
            else row[column] = value;
        if (table.Name == "contact" && !values.ContainsKey("fullname") && (values.ContainsKey("firstname") || values.ContainsKey("lastname")))
            row["fullname"] = $"{row.GetValueOrDefault("firstname")} {row.GetValueOrDefault("lastname")}".Trim();
        if (table.Name == "annotation")
        {
            if (row.GetValueOrDefault("objectid") is Reference record) row["objecttypecode"] = record.Table;
            if (values.ContainsKey("documentbody"))
            {
                var file = row.GetValueOrDefault("documentbody") as string;
                row["isdocument"] = file is not null;
                row["filesize"] = file is null ? 0 : Convert.FromBase64String(file).Length;
            }
            row.TryAdd("isdocument", false);
        }
        var stored = d.Store.Put(table, id, row);
        d.Changed(before is null ? "Create" : "Update", stored, values, user);
        return stored;
    }

    /// <summary>Deletes a row and applies the cascade rules of its relationships.</summary>
    public void Remove(DataverseRow row, Guid? user = null, Guid? onBehalf = null)
    {
        var name = row.Table.Name;
        foreach (var relationship in d.OneToManyList.Where(r => r.Referenced == name))
            foreach (var child in d.Store.Where(d.Tables[relationship.Referencing], relationship.Column, row.Id).ToList())
            {
                if (child[relationship.Column] is not Reference back || back.Table != name || d.Store.Find(child.Table.Name, child.Id) is null || child.Id == row.Id) continue;
                if (relationship.OnDelete == OnDelete.Restrict)
                    throw new DataverseError(400, "0x80040227", "The object you tried to delete is associated with another object and cannot be deleted.");
                if (relationship.OnDelete == OnDelete.Cascade) Remove(child, user, onBehalf);
                else Write(child.Table, child.Id, new() { [relationship.Column] = null }, user ?? d.SystemUserId, onBehalf);
            }
        foreach (var many in d.ManyToManyList.Where(r => r.First == name || r.Second == name))
            foreach (var column in new[] { many.First == name ? many.FirstColumn : null, many.Second == name ? many.SecondColumn : null }.OfType<string>())
                foreach (var link in d.Store.Where(d.Tables[many.Intersect], column, row.Id).ToList()) d.Store.Remove(link);
        d.Store.Remove(row);
        d.Changed("Delete", row, [], user ?? d.SystemUserId);
    }

    // ------------------------------------------------------------------------------------------------ requests

    private ApiResponse Create(ApiRequest request, TableModel table) => Written(request, Insert(request, table, request.Json(table.SetName)), 201, null);

    private ApiResponse Written(ApiRequest request, DataverseRow row, int status, string? address)
    {
        if (request.Preferences.Representation)
        {
            // Observed: a row that its creator may not see exists, and the answer is 404.
            if (!request.Principal.May(Rights.Read, row)) return ApiResponse.Error(DataverseError.NotFound(row.Table.Name, row.Id)) with { Kept = true };
            return Entity(request, request.Principal.Masked(row), status);
        }
        var response = new ApiResponse(204);
        response.Headers["OData-EntityId"] = response.Headers["Location"] = d.Api + (address ?? $"{row.Table.SetName}({row.Id})");
        return response;
    }

    /// <summary>Null when nothing is compared. A malformed value counts as "*", as observed.</summary>
    private static string? Expected(ApiRequest request) => request.Headers.GetValueOrDefault("If-Match") is not { } match ? null : RowVersion().IsMatch(match) ? match : "*";

    private ApiResponse Patch(ApiRequest request, Target target)
    {
        var expected = Expected(request);
        var body = request.Json(target.Table.SetName);
        if (target.Row is null)
        {
            if (expected is not null) target.Require();
            // Without a condition this is an upsert.
            return Written(request, Insert(request, target.Table, body, target.Key, target.Id), 201, target.Id is null ? target.Text : null);
        }
        if (request.Headers.GetValueOrDefault("If-None-Match") == "*") throw DataverseError.Exists();
        var payload = Read(target.Table, body);
        request.Principal.Demand(Rights.Write, target.Row);
        if (expected is not (null or "*") && expected != target.Row.ETag) throw DataverseError.Version();
        foreach (var (lookup, parent) in payload.Parents)
            payload.Values[lookup.Column] = new Reference(lookup.Referenced, Insert(request, d.Tables[lookup.Referenced], parent).Id);
        if (payload.Children.Count > 0) throw DataverseError.Syntax("Deep update is not supported.");
        return Written(request, Change(request, target.Row, payload.Values), 200, target.Id is null ? target.Text : null);
    }

    private ApiResponse DeleteRow(ApiRequest request, Target target)
    {
        var row = target.Require();
        request.Principal.Demand(Rights.Delete, row);
        if (Expected(request) is { } expected and not "*" && expected != row.ETag) throw DataverseError.Version();
        Remove(row, request.Principal.Id, request.Principal.ApplicationId);
        return new ApiResponse(204);
    }

    private ApiResponse Bulk(ApiRequest request, TableModel table, string message)
    {
        if (message == "DeleteMultiple") throw new DataverseError(405, "0x8004023b", "DeleteMultiple has not yet been implemented");
        if (message is not ("CreateMultiple" or "UpdateMultiple" or "UpsertMultiple") || !table.HasBulkMessages) throw DataverseError.NoSegment(message);
        var targets = (request.Json(table.SetName)["Targets"] as JsonArray)?.OfType<JsonObject>().ToList() ?? throw DataverseError.Syntax();
        if (targets.Count == 0) throw new DataverseError(400, "0x80040216", "Custom state is not set for entity type crmbaseentity.");
        if (targets.Exists(t => (string?)t["@odata.type"] is not { } type || type.TrimStart('#') != $"Microsoft.Dynamics.CRM.{table.Name}"))
            throw DataverseError.Payload(table.SetName, "Microsoft.Crm.CrmException: Invalid property was found in entity 'Microsoft.Dynamics.CRM.crmbaseentity'.");

        var ids = new JsonArray();
        var seen = new HashSet<Guid>();
        foreach (var target in targets)
        {
            try
            {
                if (message == "CreateMultiple")
                {
                    ids.Add(Insert(request, table, target).Id.ToString("D"));
                    continue;
                }
                var address = (string?)target["@odata.id"];
                var id = Guid.TryParse((string?)target[table.Id], out var own) ? own : (Guid?)null;
                if (id is null && (message == "UpdateMultiple" || address is null)) throw DataverseError.Condition("Entity Id must be specified for Operation");
                var found = id is { } known ? Resolve(table, known.ToString()) : ResolveAddress(address!);
                if (message == "UpdateMultiple") found.Require();
                // The versions in "@odata.etag" are ignored here: bulk messages do not compare them.
                var row = found.Row is null ? Insert(request, table, target, found.Key, found.Id) : Change(request, found.Row, Read(table, target).Values);
                if (!seen.Add(row.Id)) throw DataverseError.Exists();
            }
            catch (DataverseError error) when (error.Code is "0x80060892" or "0x80040237")
            {
                throw new DataverseError(400, "0x80073002", " Sql error: The operation attempted to insert a duplicate value for an attribute with a unique constraint. " +
                    "CRM ErrorCode: -2147012606 Sql ErrorCode: -2146232060 Sql Number: 2601");
            }
        }
        return message == "CreateMultiple"
            ? ApiResponse.Json(new JsonObject { ["@odata.context"] = $"{d.Api}$metadata#Microsoft.Dynamics.CRM.CreateMultipleResponse", ["Ids"] = ids }) : new ApiResponse(204);
    }
}
