using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Portaqor.Configuration;

namespace Portaqor.Admin;

/// <summary>One column of a table. Its name is shown beside each value when the screen is narrow.</summary>
/// <param name="Name">Header.</param>
/// <param name="Cell">Content for a row.</param>
/// <param name="Class">For numbers <c>number</c>.</param>
internal sealed record Column(string Name, Func<AdminRow, Html> Cell, string Class = "");

/// <summary>Pieces that several pages use.</summary>
internal static class Parts
{
    public static Html None { get; } = Html.Of($"""<span class="none">None</span>""");

    public static Html Paused { get; } = Html.Of(
        $"""
        <p class="note warn">Automatic schedules are paused. Workers can run only released jobs, including webhook deliveries.
        Review unfinished work with <span class="code">work list</span>. Use <span class="code">work release --site NAME --type TYPE</span>
        only when every job in that group can run. When all remaining work is safe to run, remove <span class="code">Portaqor:Paused</span>
        and restart all instances to resume automatic schedules.</p>
        """);

    /// <summary>A table with headings that a screen reader knows, or a sentence when there are no rows. The first column names the row.</summary>
    public static Html Table(string caption, IReadOnlyList<AdminRow> rows, string empty, params Column[] columns) => rows.Count == 0
        ? Html.Of($"""<p class="empty">{empty}</p>""")
        // A narrow screen shows each row as a block. The roles keep the table for screen readers, because the changed layout would remove it.
        : Html.Of(
            $"""
            <div class="scroll" data-columns="{columns.Length}"><table role="table"><caption><span class="visually-hidden">{caption}</span></caption>
            <thead role="rowgroup"><tr role="row">{Html.Join(columns, column => Html.Of($"""<th role="columnheader" scope="col" class="{column.Class}">{column.Name}</th>"""))}</tr></thead>
            <tbody role="rowgroup">{Html.Join(rows, row => Html.Of(
                $"""
                <tr role="row"><th role="rowheader" scope="row">{columns[0].Cell(row)}</th>{Html.Join(columns.Skip(1), column => Html.Of($"""<td role="cell" class="{column.Class}" data-label="{column.Name}"><div>{column.Cell(row)}</div></td>"""))}</tr>

                """))}</tbody></table></div>
            """);

    /// <summary>Only link to sections that are on the page.</summary>
    public static Html Sections(params (string Id, string Name, bool Show)[] sections) => sections.Count(section => section.Show) < 2 ? default : Html.Of(
        $"""<nav class="jump" aria-label="On this page">{Html.Join(sections.Where(section => section.Show), section => Html.Of($"""<a href="#{section.Id}">{section.Name}</a>"""))}</nav>""");

    /// <summary>Names and values of one thing. Pairs without a value are left out.</summary>
    public static Html Details(params (string Name, Html? Value)[] pairs) => Html.Of(
        $"""<dl class="details">{Html.Join(pairs.Where(pair => pair.Value is not null), pair => Html.Of($"<div><dt>{pair.Name}</dt><dd>{pair.Value!.Value}</dd></div>"))}</dl>""");

    /// <summary>The script shows it in the time zone of the browser. UTC stays in the title.</summary>
    public static Html Time(DateTime? time) => time is not { } value ? None : Html.Of(
        $"""<time datetime="{value.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)}" title="{Utc(value)}">{Utc(value)}</time>""");

    public static Html Text(string? text) => string.IsNullOrEmpty(text) ? None : Html.Of($"{text}");

    public static Html Code(string? text) => string.IsNullOrEmpty(text) ? None : Html.Of($"""<span class="code">{text}</span>""");

    public static Html Number(long? number) => number is { } value ? Html.Of($"{value}") : None;

    /// <summary>Something exists, but nobody sees it here.</summary>
    public static Html? Hidden(long? bytes) => bytes is { } size ? Html.Of($"""<span class="hidden-value">Hidden, {Size(size)}</span>""") : null;

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        < 1024 * 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024 * 1024):0.#} GB"),
    };

    public static string Duration(TimeSpan time) => time switch
    {
        { TotalSeconds: < 1 } => $"{Math.Max(0, (long)time.TotalMilliseconds)} ms",
        { TotalMinutes: < 1 } => string.Create(CultureInfo.InvariantCulture, $"{time.TotalSeconds:0.#} s"),
        { TotalHours: < 1 } => $"{time.Minutes} min {time.Seconds} s",
        { TotalDays: < 1 } => $"{time.Hours} h {time.Minutes} min",
        _ => $"{(long)time.TotalDays} d {time.Hours} h",
    };

    public static Html Milliseconds(long? milliseconds) => milliseconds is { } value ? Html.Of($"{Duration(TimeSpan.FromMilliseconds(value))}") : None;

    /// <summary>A state in words. The colour only repeats it.</summary>
    public static Html State(string? state) => state is null ? None : Html.Of($"""<span class="state {Tone(state)}">{Words(state)}</span>""");

    public static Html Job(Guid? id, Html text) => id is { } job ? Html.Of($"""<a href="/admin/jobs/{job}">{text}</a>""") : text;

    /// <summary>The number that people search for, with everything that belongs to it.</summary>
    public static Html Reference(string? reference) =>
        reference is null ? None : Html.Of($"""<a class="code number-code" href="{Link("/admin/reference", ("number", reference))}">{reference}</a>""");

    /// <summary>Who asked. The ID of a contact leads to the same list for this contact.</summary>
    public static Html Originator(AdminRow row, string list)
    {
        var name = row.Text("originator_name");
        return row.Text("originator_kind") switch
        {
            "contact" => row.Id("contact_id") is { } contact ? Html.Of($"Contact {Contact(contact, list)}") : Html.Of($"Contact erased"),
            "visitor" => Html.Of($"Visitor"),
            "staff" => Html.Of($"""Staff <span class="code id" title="{name}">{name}</span>"""),
            "schedule" => Html.Of($"Schedule {name}"),
            "system" => Html.Of($"System {name}"),
            var other => Html.Of($"{other} {name}"),
        };
    }

    public static Html Contact(Guid? contact, string list) => contact is not { } id ? None : Html.Of(
        $"""<a class="code id" title="{id}" href="{Link(list, ("contact", id.ToString("D")))}">{id}</a>""");

    public static Html Record(AdminRow row) => row.Text("record_table") is not { } table ? None : Html.Of(
        $"""{table}{Html.If(row.Id("record_id") is not null, () => Html.Of($""" <span class="code id" title="{row.Id("record_id")!.Value}">{row.Id("record_id")!.Value}</span>"""))}""");

    /// <summary>Only omit the environment when it is the sole configured one. Older rows may belong to a former environment.</summary>
    public static Html Site(AdminRow row, SiteRegistry sites) => sites.Environments.Count == 1 && row.Text("environment") == sites.Environments[0].Name && row.Text("site") is { } only
        ? Html.Of($"{only}") : Html.Of($"{row.Text("environment")} / {row.Text("site") ?? "-"}");

    /// <summary>The name of a row in a wide list, with its site below.</summary>
    public static Html Named(Html name, AdminRow row, SiteRegistry sites) => Html.Of($"""{name}<div class="source">{Site(row, sites)}</div>""");

    /// <summary>
    /// A button that changes something. The script asks first and then posts, so without the script nothing can be changed by following a link.
    /// </summary>
    public static Html Button(string text, string address, string question, string confirmation, string style = "", string? label = null,
        AdminRow? job = null, string? schedule = null, string? environment = null) => Html.Of(
        $"""<button type="button" disabled class="{style}" data-confirm="{confirmation}" data-post="{address}"{JobSnapshot(job)}{Html.If(schedule is not null, () => Html.Of($""" data-schedule="{schedule}" """))}{Html.If(environment is not null, () => Html.Of($""" data-environment="{environment}" """))} data-question="{question}" aria-label="{label ?? text}">{text}</button>""");

    // Numeric attributes use plain digits, even when a revision or attempt reaches the thousands.
    private static Html JobSnapshot(AdminRow? job) => job is null ? default : Html.Of(
        $""" data-state="{job.Text("state")}" data-revision="{job.Number("revision")?.ToString(CultureInfo.InvariantCulture)}" data-attempt="{job.Number("attempt")?.ToString(CultureInfo.InvariantCulture)}" """);

    /// <summary>The notes of an audit entry, or whatever else a part of Portaqor wrote about an event. Everything is shown as text.</summary>
    public static Html Notes(JsonElement? detail) => detail is not { } json || json.ValueKind is JsonValueKind.Null ? None : json.ValueKind switch
    {
        JsonValueKind.Object => Html.Join(json.EnumerateObject(), property => Html.Of(
            $"""<div class="fact">{Html.If(property.Name != "notes", () => Html.Of($"<span class=\"fact-name\">{Words(property.Name)}:</span> "))}{Value(property.Value)}</div>""")),
        _ => Value(json),
    };

    /// <summary>Times of the parts of a call, such as Dataverse and services.</summary>
    public static Html Timing(JsonElement? timing) => timing is not { ValueKind: JsonValueKind.Object } json ? None : Html.Join(
        json.EnumerateObject(),
        part => Html.Of($"""<div class="fact"><span class="fact-name">{Words(part.Name)}:</span> {(part.Value.TryGetDouble(out var milliseconds) ? Duration(TimeSpan.FromMilliseconds(milliseconds)) : part.Value.ToString())}</div>"""));

    public static Html Level(long? level)
    {
        var (name, tone) = level switch { 0 => ("Trace", "quiet"), 1 => ("Debug", "quiet"), 2 => ("Information", "quiet"), 3 => ("Warning", "warn"), 4 => ("Error", "bad"), _ => ("Critical", "bad") };
        return Html.Of($"""<span class="state {tone}">{name}</span>""");
    }

    public static Html LogEntries(IReadOnlyList<AdminRow> rows) => Table(
        "Log entries",
        rows,
        "No log entries are stored for this reference or job.",
        new("Time", row => Time(row.Time("at"))),
        new("Level", row => Level(row.Number("level"))),
        new("Attempt", row => Number(row.Number("attempt")), "number"),
        new("Message", row => Html.Of(
            $"""
            <div class="message">{row.Text("message")}</div><div class="source">{row.Text("category")}</div>{Html.If(row.Text("exception") is not null, () => Html.Of($"""<details><summary>Exception</summary><pre tabindex="0">{row.Text("exception")}</pre></details>"""))}
            """), "wide"));

    /// <summary>A link to the telemetry system for one trace, when the settings have its address.</summary>
    public static Html? Telemetry(AdminSettings settings, string? trace, string? reference)
    {
        if (settings.TelemetryUrl is not { } address) return null;
        if (address.Contains("{trace}", StringComparison.Ordinal) && string.IsNullOrEmpty(trace)) return null;
        var link = address.Replace("{trace}", Uri.EscapeDataString(trace ?? ""), StringComparison.Ordinal)
            .Replace("{reference}", Uri.EscapeDataString(reference ?? ""), StringComparison.Ordinal);
        return Html.Of($"""<a href="{link}" rel="noreferrer">Open in the telemetry system</a>""");
    }

    public static string Link(string path, params (string Name, string? Value)[] query) => QueryHelpers.AddQueryString(
        path, query.Where(pair => !string.IsNullOrEmpty(pair.Value)).Select(pair => KeyValuePair.Create(pair.Name, pair.Value)));

    /// <summary><c>partly_succeeded</c> as "Partly succeeded".</summary>
    public static string Words(string name)
    {
        var text = name.Replace('_', ' ');
        return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    }

    public static string Utc(DateTime time) => time.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private static Html Value(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => Html.Join(value.EnumerateArray(), item => Html.Of($"<div>{item.ToString()}</div>")),
        JsonValueKind.Null => None,
        _ => Html.Of($"{value.ToString()}"),
    };

    private static string Tone(string state) => state switch
    {
        "succeeded" or "clean" or "available" or "started" => "good",
        "failed" or "denied" or "refused" or "worker_lost" or "attempt_failed" or "unavailable" or "outcome_unknown" => "bad",
        "waiting" or "partly_succeeded" or "paused" or "pending" or "overlap" or "missed" => "warn",
        "running" or "queued" => "busy",
        _ => "quiet",
    };
}
