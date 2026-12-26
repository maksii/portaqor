using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Portaqor.TestKit.Tests;

/// <summary>Loads the tables, rows and applications of <c>samples/environment</c> into <see cref="FakeDataverse"/>.</summary>
internal static class SampleWorld
{
    public static async Task<FakeDataverse> LoadAsync(string organization = "main") => (await LoadWithSitesAsync(organization)).Dataverse;

    /// <summary>The same with the portals of the organization, by name.</summary>
    public static async Task<(FakeDataverse Dataverse, IReadOnlyDictionary<string, PowerPagesSite> Sites)> LoadWithSitesAsync(string organization = "main")
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Mirage", "world.mjs");
        var result = await Process.RunAndCaptureTextAsync("node", [script, Repository.PathOf("samples", "environment", "mirage", "model.mjs")]);
        if (result.ExitStatus.ExitCode != 0) throw new InvalidOperationException(result.StandardError);
        var world = JsonNode.Parse(result.StandardOutput)!;
        var facts = world["organizations"]![organization]!;
        var d = new FakeDataverse((string)facts["uniqueName"]!);

        var tables = world["tables"]!.AsObject();
        foreach (var (name, table) in tables)
            d.Table(name, t =>
            {
                foreach (var (column, about) in table!["columns"]!.AsObject()) Column(t, column, about!);
                foreach (var (key, columns) in table["keys"]?.AsObject() ?? []) t.Key(key, [.. columns!.AsArray().Select(c => (string)c!)]);
                if (table["changeTracking"] is not null) t.ChangeTracking();
                if (table["notes"] is { } notes) t.Notes((string?)notes);
            }, (string?)table!["set"], (string?)table["name"], table["organizationOwned"] is not null);
        // Links to tables of the site itself are not part of this world.
        foreach (var link in world["manyToMany"]!.AsArray().Where(l => d.Tables.ContainsKey((string)l!["first"]!) && d.Tables.ContainsKey((string)l["second"]!)))
            d.ManyToMany((string)link!["name"]!, (string)link["first"]!, (string)link["second"]!);

        foreach (var (name, privileges) in world["securityRoles"]!.AsObject()) d.AddRole(name).Grant([.. privileges!.AsArray().Select(p => (string)p!)]);
        foreach (var identity in facts["identities"]!.AsArray())
            d.Application((string)identity!["key"]!, Guid.Parse((string)identity["clientId"]!),
                [.. identity["roles"]!.AsArray().Select(role => d.Role((string)role!))]);

        foreach (var user in facts["staff"]!.AsArray())
            d.User((string)user!["fullname"]!, Guid.Parse((string)user["objectId"]!), [.. user["roles"]!.AsArray().Select(role => (string)role!).Where(role => role != "Basic User").Select(d.Role)]);

        foreach (var (table, rows) in facts["rows"]!.AsObject().Concat(facts["links"]!.AsObject()).Where(r => r.Key is not ("team" or "teamroles" or "teammembership")))
            foreach (var row in rows!.AsArray())
            {
                var model = d.Tables[table];
                d.Add(table, Guid.Parse((string)row![model.Id]!), row.AsObject().Where(v => v.Key != model.Id && v.Key is not ("filesize" or "objecttypecode"))
                    .ToDictionary(v => v.Key, v => Value(model.Columns[v.Key], v.Value!)));
            }
        var sites = facts["portals"]!.AsArray().Select(p => (string)p!).ToDictionary(p => p, p => Site(d, world["portals"]![p]!));
        foreach (var person in facts["people"]!.AsArray())
            foreach (var (portal, roles) in person!["roles"]!.AsObject())
                foreach (var role in roles!.AsArray())
                    sites[portal].Assign(Guid.Parse($"0c000000-0000-4000-8000-{(int)person["n"]!:x12}"), RoleId(world["portals"]![portal]!, (string)role!));
        return (await d.StartAsync(), sites);
    }

    private static Guid RoleId(JsonNode portal, string name) => Id(portal["roles"]!.AsArray().Single(role => (string?)role!["name"] == name)!["id"]);

    private static Guid Id(JsonNode? value) => Guid.Parse((string)value!);

    private static PowerPagesSite Site(FakeDataverse d, JsonNode portal)
    {
        var enhanced = (string?)portal["dataModel"] == "enhanced";
        var site = d.Site((string)portal["name"]!, enhanced ? DataModel.Enhanced : DataModel.Standard, Id(portal["websiteId"]), (int)portal["authorization"]!);
        var roles = new Dictionary<string, Guid> { ["Authenticated Users"] = site.AuthenticatedUsers, ["Anonymous Users"] = site.AnonymousUsers };
        foreach (var role in portal["roles"]!.AsArray().Where(role => !roles.ContainsKey((string)role!["name"]!)))
            roles[(string)role!["name"]!] = site.Role((string)role["name"]!, Id(role["id"]), active: role["inactive"] is null);
        var ids = portal["permissions"]!.AsArray().ToDictionary(p => (string)p!["name"]!, p => Id(p!["id"]));
        foreach (var permission in portal["permissions"]!.AsArray())
            site.Permission((string)permission!["name"]!, (string)permission["table"]!, Enum.Parse<Scope>((string)permission["scope"]!),
                ((string)permission["rights"]!).Aggregate(Rights.None, (all, letter) => all | letter switch
                {
                    'R' => Rights.Read, 'C' => Rights.Create, 'W' => Rights.Write, 'D' => Rights.Delete, 'A' => Rights.Append, _ => Rights.AppendTo,
                }), permission["roles"]!.AsArray().Select(role => roles[(string)role!]), (string?)permission["relationship"],
                (string?)permission["parent"] is { } parent ? ids[parent] : null, permission["inactive"] is null, Id(permission["id"]),
                (string?)permission["fetchXml"]);
        return site;
    }

    private static void Column(TableModel table, string name, JsonNode about) => _ = (string)about["type"]! switch
    {
        "nvarchar" => table.Text(name, (int)about["length"]!),
        "ntext" => table.Memo(name, (int)about["length"]!),
        "int" => table.Integer(name),
        "decimal" => table.Decimal(name),
        "datetime" => table.DateTime(name),
        "picklist" => table.Choice(name, [.. about["options"]!.AsArray().Select((label, i) => (192350000 + i, (string)label!))]),
        "lookup" => table.Lookup(name, (string)about["target"]!, (string)about["relationship"]!, onDelete: about["cascadeDelete"] is null ? OnDelete.RemoveLink : OnDelete.Cascade),
        var type => throw new NotSupportedException(type),
    };

    private static object Value(ColumnModel column, JsonNode value) => column.Type switch
    {
        ColumnType.Lookup when value is JsonObject reference => new Reference((string)reference["logicalName"]!, (Guid)reference["id"]!),
        ColumnType.Lookup or ColumnType.Guid => Guid.Parse((string)value!),
        ColumnType.Boolean => (bool)value,
        ColumnType.Decimal => (decimal)value,
        ColumnType.DateTime => DateTimeOffset.Parse((string)value!, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime,
        ColumnType.Text or ColumnType.Memo => (string)value!,
        _ => (int)value,
    };
}
