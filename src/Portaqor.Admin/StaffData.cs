using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portaqor.Admin.Pages;
using Portaqor.Scry;

namespace Portaqor.Admin;

/// <summary>A list of the staff page outside of the page: the same rows, filters and columns.</summary>
/// <param name="Name">In the address.</param>
/// <param name="Filters">Reads the filters from the address of the request.</param>
/// <param name="ReadAsync">Reads the rows.</param>
/// <param name="Cursor">Column that orders the list.</param>
/// <param name="Fields">What each row shows. What is hidden on the page has no field here.</param>
internal sealed record DataList(
    string Name, Func<PageRequest, ListRequest> Filters, Func<ListFilter, int, CancellationToken, Task<ListPage>> ReadAsync, string Cursor, IReadOnlyList<(string Name, Func<AdminRow, object?> Value)> Fields);

/// <summary>Rows as JSON and as CSV, for an export and for other support tools.</summary>
internal sealed class StaffData(AdminQueries queries, IEnumerable<StaffPage> pages)
{
    private static readonly (string, Func<AdminRow, object?>)[] Who =
        [Text("originator_kind"), Id("contact_id"), Text("originator_name")];

    private static readonly string[] JobParts = ["timeline", "steps", "inputs", "log"];

    private static readonly (string, Func<AdminRow, object?>)[] Where = [Text("environment"), Text("site")];

    private static readonly (string, Func<AdminRow, object?>)[] Row = [Text("record_table"), Id("record_id"), Text("reference")];

    private static readonly (string, Func<AdminRow, object?>)[] AuditFields =
        [Id("id"), Time("intended_at"), .. Where, Text("operation"), ("outcome", AuditPage.Outcome), Time("outcome_at"), .. Who, Time("erased_at"), Text("rule"), ("roles", row => row.Texts("roles")), Json("detail"), Id("job_id"), .. Row];

    private static readonly (string, Func<AdminRow, object?>)[] ProblemFields =
        [Id("id"), Time("at"), .. Where, Text("operation"), Text("code"), Number("status"), Text("reason"), Text("rule"), .. Who, Number("duration_ms"), Json("timing"), .. Row, Text("trace_id")];

    private static readonly (string, Func<AdminRow, object?>)[] JobFields =
        [
            Id("id"), .. Where, Text("job_type"), Number("job_version"), Text("state"), Is("lease_expired"), Is("released"), .. Who, Number("attempt"), Number("failures"), Number("max_failures"), Number("percent"),
            Text("step"), Text("wait_name"), Time("wait_deadline"), Time("cancel_requested_at"), Text("error_code"), Time("created_at"), Time("run_after"), Time("started_at"), Time("finished_at"), .. Row,
        ];

    private static readonly (string, Func<AdminRow, object?>)[] DeliveryFields =
        [
            Id("id"), .. Where, Text("endpoint"), Text("event_type"), ("state", row => row.Text("delivery_state")), Number("tries"), Number("last_status"), Text("last_error"), Time("last_try_at"), Time("next_try_at"),
            Time("created_at"), Number("body_bytes"), Id("contact_id"), Id("job_id"), Text("reference"),
        ];

    private static readonly (string, Func<AdminRow, object?>)[] EventFields =
        [Id("job_id"), .. Where, Text("caller"), Text("event"), Text("event_id"), Text("state"), Number("duplicates"), Time("received_at"), Id("contact_id"), Text("reference")];

    public DataList Audit { get; } = new("audit", request => Page<AuditPage>(pages).List(request, "/admin/audit"), (filter, size, token) => queries.AuditAsync(filter, token, size), "id", AuditFields);

    public DataList Problems { get; } = new("problems", request => Page<ProblemsPage>(pages).List(request, "/admin/problems"), (filter, size, token) => queries.ProblemsAsync(filter, token, size), "id", ProblemFields);

    public IReadOnlyList<DataList> All =>
    [
        Audit, Problems,
        new("jobs", request => Page<JobsPage>(pages).List(request, "/admin/jobs"), (filter, size, token) => queries.JobsAsync(filter, token, size), "id", JobFields),
        new("webhooks", request => Page<WebhooksPage>(pages).List(request, "/admin/webhooks"), (filter, size, token) => queries.DeliveriesAsync(filter, token, size), "id", DeliveryFields),
        new("incoming", request => Page<IncomingPage>(pages).List(request, "/admin/incoming"), (filter, size, token) => queries.IncomingAsync(filter, token, size), "job_id", EventFields),
    ];

    /// <summary>One job with its history, as its page shows it. Null when it does not exist.</summary>
    public async Task<JsonObject?> JobAsync(Guid id, CancellationToken cancellationToken)
    {
        var results = await queries.JobAsync(id, cancellationToken);
        if (results[0] is not [var job]) return null;
        var answer = ToJson(job, JsonColumns(JobFields.Where(field => field.Item1 != "released").Append(Is("released")).Append(Json("first_failed_items")).Append(Number("failed_items"))));
        answer["timeline"] = ToJson(results[1], [Time("at"), Text("kind"), Number("attempt"), Number("duration_ms"), ("detail", Detail)]);
        answer["steps"] = ToJson(results[2], [Text("name"), Number("attempt"), Number("duration_ms"), Time("finished_at"), Number("result_bytes")]);
        answer["inputs"] = ToJson(results[3], [Text("name"), .. Who, Time("received_at"), Number("value_bytes")]);
        answer["log"] = ToJson(results[4], [Time("at"), Number("attempt"), Number("level"), Text("category"), Number("event_id"), Text("message"), Text("exception")]);
        // As the page says that a table is cut.
        answer["totals"] = new JsonObject(JobParts.Select((name, index) =>
            KeyValuePair.Create(name, (JsonNode?)JsonValue.Create(results[index + 1] is [var first, ..] ? first.Number("total") ?? 0 : 0))));
        return answer;
    }

    public static JsonArray ToJson(IEnumerable<AdminRow> rows, IReadOnlyList<(string Name, Func<AdminRow, object?> Value)> fields)
    {
        var columns = JsonColumns(fields);
        return new([.. rows.Select(row => (JsonNode)ToJson(row, columns))]);
    }

    /// <summary>Write a whole export without keeping a second tree of up to 10,000 rows. Use the same names and redaction as the data API.</summary>
    public static string JsonFile(IEnumerable<AdminRow> rows, IReadOnlyList<(string Name, Func<AdminRow, object?> Value)> fields)
    {
        var columns = JsonColumns(fields);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartArray();
            foreach (var row in rows)
            {
                writer.WriteStartObject();
                foreach (var (name, value) in columns)
                {
                    writer.WritePropertyName(name);
                    if (Node(value(row)) is { } node) node.WriteTo(writer);
                    else writer.WriteNullValue();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>For a spreadsheet: with a mark for UTF-8, and no cell that would run as a formula.</summary>
    public static string ToCsv(IEnumerable<AdminRow> rows, IReadOnlyList<(string Name, Func<AdminRow, object?> Value)> fields)
    {
        var text = new StringBuilder("\uFEFF").AppendJoin(',', fields.Select(field => field.Name)).Append("\r\n");
        foreach (var row in rows) text.AppendJoin(',', fields.Select(field => Cell(field.Value(row)))).Append("\r\n");
        return text.ToString();
    }

    private static (string Name, Func<AdminRow, object?> Value)[] JsonColumns(IEnumerable<(string Name, Func<AdminRow, object?> Value)> fields) =>
        [.. fields.Select(field => (string.Concat(field.Name.Split('_').Select((part, index) => index == 0 ? part : char.ToUpperInvariant(part[0]) + part[1..])), field.Value))];

    private static JsonObject ToJson(AdminRow row, IEnumerable<(string Name, Func<AdminRow, object?> Value)> columns) =>
        new(columns.Select(column => KeyValuePair.Create(column.Name, Node(column.Value(row)))));

    private static JsonNode? Node(object? value) => value switch
    {
        null => null,
        string text => JsonValue.Create(Redactor.Show(text)),
        IReadOnlyList<string> texts => new JsonArray([.. texts.Select(text => (JsonNode?)JsonValue.Create(Redactor.Show(text)))]),
        JsonElement json => Node(json),
        DateTime time => JsonValue.Create(time),
        Guid id => JsonValue.Create(id),
        bool flag => JsonValue.Create(flag),
        long number => JsonValue.Create(number),
        _ => throw new InvalidOperationException($"{value.GetType().Name} is no value of a list."),
    };

    private static JsonNode? Node(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.Object => new JsonObject(json.EnumerateObject().DistinctBy(entry => Redactor.Show(entry.Name)).Select(entry => KeyValuePair.Create(Redactor.Show(entry.Name), Node(entry.Value)))),
        JsonValueKind.Array => new JsonArray([.. json.EnumerateArray().Select(Node)]),
        JsonValueKind.String => JsonValue.Create(Redactor.Show(json.GetString()!)),
        JsonValueKind.Null => null,
        _ => JsonValue.Create(json),
    };

    private static string Cell(object? value) => value switch
    {
        null => "",
        string text => Quoted(text),
        IReadOnlyList<string> texts => Quoted(string.Join("; ", texts)),
        // Notes are the usual content. Anything else stays readable as JSON.
        JsonElement { ValueKind: JsonValueKind.Object } json when json.EnumerateObject().ToList() is [{ Name: "notes", Value.ValueKind: JsonValueKind.Array } notes]
            && notes.Value.EnumerateArray().All(note => note.ValueKind is JsonValueKind.String) => Quoted(string.Join("; ", notes.Value.EnumerateArray().Select(note => note.GetString()))),
        JsonElement json => Quoted(json.GetRawText()),
        DateTime time => time.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
        IFormattable plain => plain.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString()!.ToLowerInvariant(),
    };

    private static string Quoted(string text)
    {
        text = Redactor.Show(text);
        // A spreadsheet starts a formula with one of these, also in their wide form and after spaces.
        var first = text.AsSpan().TrimStart();
        if ((first.Length > 0 && "=+-@\uFF1D\uFF0B\uFF0D\uFF20|%".Contains(first[0], StringComparison.Ordinal)) || (text.Length > 0 && text[0] is '\t' or '\r' or '\n')) text = "'" + text;
        return $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static T Page<T>(IEnumerable<StaffPage> pages) => pages.OfType<T>().Single();

    private static (string, Func<AdminRow, object?>) Text(string column) => (column, row => row.Text(column));

    private static (string, Func<AdminRow, object?>) Id(string column) => (column, row => row.Id(column));

    private static (string, Func<AdminRow, object?>) Time(string column) => (column, row => row.Time(column));

    private static (string, Func<AdminRow, object?>) Number(string column) => (column, row => row.Number(column));

    private static (string, Func<AdminRow, object?>) Is(string column) => (column, row => row.Is(column));

    /// <summary>The text of an error names the refused fields already, without the values that somebody entered.</summary>
    private static object? Detail(AdminRow row)
    {
        if (row.Json("detail") is not { ValueKind: JsonValueKind.Object } detail || !detail.TryGetProperty("error", out _)) return row.Json("detail");
        return JsonSerializer.SerializeToElement(detail.EnumerateObject().Where(property => property.Name != "fields").ToDictionary(property => property.Name, property => property.Value));
    }

    private static (string, Func<AdminRow, object?>) Json(string column) => (column, row => row.Json(column));
}
