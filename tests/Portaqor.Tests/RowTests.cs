using System.Text.Json;
using System.Text.Json.Serialization;

namespace Portaqor.Tests;

public sealed class RowTests
{
    private static readonly Guid Account = Guid.CreateVersion7();

    private static readonly Row Case = new("smp_case", Guid.CreateVersion7(), new Dictionary<string, object?>
    {
        ["smp_title"] = "Chairs",
        ["statuscode"] = 2,
        ["statuscode@label"] = "Closed",
        ["smp_accountid"] = new RowReference("account", Account),
        ["acc.name"] = "Contoso",
        ["createdon"] = new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero),
        ["smp_amount"] = null,
        ["@version"] = "W/\"7\"",
    });

    private enum Status
    {
        Open = 1,
        Closed = 2,
    }

    [Fact]
    public void A_row_is_mapped_by_name()
    {
        var result = RowMapper<CaseRow>.Read(Case);

        Assert.Equal(("Chairs", Status.Closed, "Closed", Account, "Contoso", null, "W/\"7\""),
            (result.Title, result.StatusCode, result.StatusText, result.AccountId, result.AccountName, result.Amount, result.Version));
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero), result.CreatedOn);
        Assert.Contains(RowMapper<CaseRow>.Columns, column => column is { Alias: "acc", Column: "name", IsLabel: false });
        Assert.Contains(RowMapper<CaseRow>.Columns, column => column is { Alias: null, Column: "statuscode", IsLabel: true });
    }

    [Fact]
    public void A_column_that_was_not_read_throws()
    {
        Assert.Throws<InvalidOperationException>(() => Case.Get<string>("smp_secret"));
        Assert.Throws<InvalidOperationException>(() => RowMapper<Undeclared>.Read(Case));
        Assert.Throws<InvalidOperationException>(() => Case.Get<int>("smp_title"));
        Assert.Null(Case.Get<decimal?>("smp_amount"));
    }

    [Fact]
    public void A_row_is_written_with_its_columns() =>
        Assert.Equal("Chairs", JsonSerializer.SerializeToElement(Case).GetProperty("smp_title").GetString());

    [Fact]
    public void Values_come_from_an_object_or_a_dictionary()
    {
        var values = RowValues.From(new { smp_title = "x", Smp_Status = Status.Open, smp_accountid = (Guid?)null });

        Assert.Equal(new Dictionary<string, object?> { ["smp_title"] = "x", ["smp_status"] = 1, ["smp_accountid"] = null }, values);
        Assert.Equal(1, RowValues.From(new Dictionary<string, object?> { ["a"] = 1 })["a"]);
    }

    [Theory]
    [MemberData(nameof(BadValues))]
    public void Nested_rows_and_foreign_keys_are_refused(object values) => Assert.Throws<InvalidOperationException>(() => RowValues.From(values));

    public static TheoryData<object> BadValues() =>
    [
        new Dictionary<string, object?> { ["smp_accountid@odata.bind"] = "/accounts(1)" },
        new Dictionary<string, object?> { ["_smp_accountid_value"] = "x" },
        new Dictionary<string, object?> { ["Smp_Title"] = "x" },
        new Dictionary<string, object?> { ["smp_case_tasks"] = new[] { new { subject = "x" } } },
        new Dictionary<string, object?> { ["smp_x"] = JsonElement.Parse("{}") },
        new { smp_child = new { a = 1 } },
        new[] { 1, 2 },
        "text",
        5,
    ];

    private sealed record CaseRow(
        [property: JsonPropertyName("smp_title")] string Title,
        Status StatusCode,
        [property: JsonPropertyName("statuscode@label")] string StatusText,
        [property: JsonPropertyName("smp_accountid")] Guid? AccountId,
        [property: JsonPropertyName("acc.name")] string AccountName)
    {
        [JsonPropertyName("smp_amount")]
        public decimal? Amount { get; init; }

        public DateTimeOffset CreatedOn { get; init; }

        [JsonPropertyName("@version")]
        public string? Version { get; init; }

        [JsonIgnore]
        public string Computed { get; init; } = "";
    }

    private sealed record Undeclared([property: JsonPropertyName("smp_secret")] string Secret);
}
