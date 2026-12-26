using Portaqor.TestKit;

namespace Portaqor.Performance.Endurance;

/// <summary>What the endurance scenario needs of the fake Dataverse: a table with change tracking, and a way for the ledger to change it.</summary>
internal static class EnduranceDataverse
{
    public static void AddTables(FakeDataverse d) => d.Table("perf_Change", t => t.Text("perf_Marker", 100).ChangeTracking(), name: "perf_Name");

    public static void Map(WebApplication app, FakeDataverse d)
    {
        app.MapPost("/endurance/change", (string marker) => new { id = d.Add(Protocol.ChangeTable, new { perf_marker = marker }) });
        app.MapPost("/endurance/delete", (Guid id) => d.Delete(Protocol.ChangeTable, id));
        // The names of the rows that calls created, one entry for each row.
        app.MapGet("/endurance/created", (string prefix) => d.Rows("perf_item")
            .Select(row => row["perf_name"] as string).Where(name => name?.StartsWith(prefix, StringComparison.Ordinal) == true).ToList());
    }
}
