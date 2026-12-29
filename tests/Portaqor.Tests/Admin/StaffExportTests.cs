using System.Diagnostics;
using System.Text.Json;
using Portaqor.Admin;

namespace Portaqor.Tests.Admin;

public sealed class StaffExportTests
{
    [Fact]
    public void The_file_and_the_data_API_show_the_same_safe_columns_and_nested_values()
    {
        var row = new AdminRow(new Dictionary<string, int>(StringComparer.Ordinal), []);
        var detail = JsonElement.Parse("""{"notes":["before\u202eafter",true,3,null,{"nested":"https://user:password@example.test"}]}""");
        (string Name, Func<AdminRow, object?> Value)[] fields =
        [
            ("record_id", _ => Guid.Empty), ("some_detail", _ => detail), ("roles", _ => new[] { "owner", "role\u202e" }),
            ("released", _ => false), ("absent", _ => null),
        ];

        var json = StaffData.JsonFile([row, row], fields);

        Assert.Equal(StaffData.ToJson([row, row], fields).ToJsonString(new JsonSerializerOptions { WriteIndented = true }), json);
        Assert.Contains("someDetail", json, StringComparison.Ordinal);
        Assert.DoesNotContain("password", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u202E", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_full_export_does_not_build_a_second_copy_of_every_row()
    {
        var fields = new StaffData(null!, []).Problems.Fields;
        var columns = fields.Index().ToDictionary(pair => pair.Item.Name, pair => pair.Index, StringComparer.Ordinal);
        var values = Enumerable.Repeat<object>(DBNull.Value, columns.Count).ToArray();
        values[columns["id"]] = Guid.NewGuid();
        values[columns["at"]] = DateTime.UtcNow;
        values[columns["environment"]] = "main";
        values[columns["site"]] = "customers";
        values[columns["operation"]] = "operation case.update";
        values[columns["code"]] = "failed";
        values[columns["status"]] = 500;
        values[columns["originator_kind"]] = "system";
        values[columns["originator_name"]] = "erp";
        values[columns["duration_ms"]] = 1;
        values[columns["reference"]] = "MANY-0001";
        var row = new AdminRow(columns, values);
        var rows = Enumerable.Repeat(row, 10_000).ToArray();
        string File(AdminRow[] batch) => StaffData.JsonFile(batch, fields);

        var one = File([row]);
        var at = Stopwatch.GetTimestamp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var json = File(rows);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsed = Stopwatch.GetElapsedTime(at);
        Assert.StartsWith(one[..(one.LastIndexOf('}') + 1)], json, StringComparison.Ordinal);
        Assert.Equal(rows.Length, JsonElement.Parse(json).GetArrayLength());
        var result = $"{bytes:N0} bytes allocated for {json.Length:N0} characters in {elapsed.TotalMilliseconds:N1} ms";
        TestContext.Current.TestOutputHelper?.WriteLine(result);
        Assert.True(bytes < 48L * 1024 * 1024, result);
    }
}
