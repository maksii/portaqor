using System.Globalization;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Admin;

/// <summary>Filters and paging of the long lists. Both live in the address, so a list can be kept or sent to a colleague.</summary>
/// <param name="request">The page.</param>
/// <param name="path">Address of the list.</param>
/// <param name="kind">Name of the parameter for <see cref="ListFilter.Kind"/>.</param>
/// <param name="name">Name of the parameter for <see cref="ListFilter.Name"/>.</param>
internal sealed class ListRequest(PageRequest request, string path, string kind, string name)
{
    private readonly List<Html> _fields = [];
    private readonly Dictionary<string, string?> _used = [];
    private bool _isWrong;

    /// <summary>True when a value cannot be used. The list is then not read, because an ignored filter would show too much.</summary>
    public bool IsWrong => _isWrong;

    public ListFilter Filter { get; private set; } = new() { Before = Guid.TryParse(request.Query("before"), out var before) ? before : null };

    public ListRequest Sites(SiteRegistry sites, bool withSite = true)
    {
        // Even a single configured site can share a list with records from a former one.
        if (sites.Environments.Count > 1 || request.Query("environment") is not null)
            Filter = Filter with { Environment = Choice("environment", "Environment", sites.Environments.Select(environment => (environment.Name, environment.Name))) };
        if (withSite && (sites.Sites.Count > 1 || request.Query("site") is not null))
            Filter = Filter with { Site = Choice("site", "Site", sites.Sites.Select(site => (site.Name, site.Name))) };
        return this;
    }

    public ListRequest Kind(string label, IEnumerable<string> values, bool inWords = true)
    {
        Filter = Filter with { Kind = Choice(kind, label, values.Select(value => (value, inWords ? Parts.Words(value) : value))) };
        return this;
    }

    public ListRequest Name(string label, IEnumerable<string> known)
    {
        Filter = Filter with { Name = Input(name, label, known) };
        return this;
    }

    /// <summary>Operations, jobs and actions of staff in one field. A bare name finds each kind of work that has it.</summary>
    public ListRequest Work(IReadOnlyCollection<string> known, bool withExcept = true)
    {
        Filter = Filter with { Work = Input(name, "Operation", known) is { } text ? Labels(text, known) : null };
        if (!withExcept) return this;
        var without = Items(Input("not_" + name, "Except operations", [], hint: "Separate names with commas."));
        Filter = Filter with { NotWork = without.Length == 0 ? null : [.. without.SelectMany(text => Labels(text, known)).Distinct(StringComparer.Ordinal)] };
        return this;
    }

    /// <summary>A code that does not exist excludes nothing, so it is an error and not a filter.</summary>
    public ListRequest ExceptKinds(string label, IReadOnlyCollection<string> known)
    {
        var field = "not_" + kind;
        var without = Items(request.Query(field)?.ToLowerInvariant());
        var wrong = without.FirstOrDefault(value => !known.Contains(value));
        Input(field, label, [], wrong is null ? null : $"There is no code “{wrong}”. Known codes: {string.Join(", ", known)}.", hint: "Separate codes with commas.");
        Filter = Filter with { NotKinds = without.Length == 0 ? null : without };
        return this;
    }

    public ListRequest State(string label, IEnumerable<string> values)
    {
        Filter = Filter with { State = Choice("state", label, values.Select(value => (value, Parts.Words(value)))) };
        return this;
    }

    public ListRequest Staff()
    {
        var text = request.Query("staff");
        var isId = Guid.TryParse(text, out var id);
        var isCommand = string.Equals(text, "command", StringComparison.OrdinalIgnoreCase);
        Input("staff", "Staff ID", [], text is null || isId || isCommand ? null : "Enter the whole ID, or “command” for the command line.");
        Filter = Filter with { Staff = isId ? id.ToString("D") : isCommand ? "command" : null };
        return this;
    }

    public ListRequest Record()
    {
        Filter = Filter with { Record = Identifier("record", "Record ID") };
        return this;
    }

    /// <summary>The address holds UTC, so a list that is sent to a colleague shows the same rows. The script shows the time zone of the browser.</summary>
    public ListRequest Period()
    {
        var (from, isFrom) = Moment("from");
        var (to, isTo) = Moment("to");
        const string Wrong = "Enter a date and a time.";
        Time("from", "From", from, isFrom ? null : Wrong);
        Time("to", "To", to, !isTo ? Wrong : from >= to ? "The end must be after the start." : null);
        Filter = Filter with { From = from, To = to };
        return this;
    }

    private (DateTimeOffset? Time, bool IsRight) Moment(string field)
    {
        if (request.Query(field) is not { } text) return (null, true);
        string[] forms = ["yyyy-MM-dd", "yyyy-MM-ddTHH:mmK", "yyyy-MM-ddTHH:mm:ssK", "yyyy-MM-ddTHH:mm:ss.FFFK"];
        return DateTimeOffset.TryParseExact(text, forms, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? (time, true) : (null, false);
    }

    private void Time(string field, string label, DateTimeOffset? value, string? error)
    {
        _used[field] = request.Query(field);
        _isWrong |= error is not null;
        _fields.Add(Fields.Moment(field, label, value, error));
    }

    private static string[] Items(string? text) => text?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    /// <summary>What the lists store is "operation orders.read". When nothing has the name now, it can still be that of former work.</summary>
    internal static string[] Labels(string text, IReadOnlyCollection<string> known)
    {
        string[] all = [text, $"operation {text}", $"job {text}", $"staff {text}"];
        return all.Where(known.Contains).ToArray() is { Length: > 0 } found ? found : text.Contains(' ', StringComparison.Ordinal) ? [text] : all;
    }

    public ListRequest Contact()
    {
        Filter = Filter with { Contact = Identifier("contact", "Contact ID") };
        return this;
    }

    public ListRequest Job()
    {
        Filter = Filter with { Job = Identifier("job", "Job ID") };
        return this;
    }

    private Guid? Identifier(string field, string label)
    {
        var text = request.Query(field);
        var isId = Guid.TryParse(text, out var id);
        Input(field, label, [], text is null || isId ? null : "Enter the whole ID, including all 32 letters and digits.");
        return isId ? id : null;
    }

    public ListRequest Reference()
    {
        Filter = Filter with { Reference = Normalize(Input("reference", "Reference", [])) };
        return this;
    }

    public ListRequest Unknown()
    {
        var isOn = request.Query("unknown") == "1";
        _used["unknown"] = isOn ? "1" : null;
        _fields.Add(Html.Of($"""<label class="check"><input type="checkbox" name="unknown" value="1"{(isOn ? Html.Of($" checked") : default)}> Only unknown outcomes</label>"""));
        Filter = Filter with { Unknown = isOn };
        return this;
    }

    /// <summary>The query with the filters, for an address that uses the same ones. Empty without any.</summary>
    public string Query(params (string Name, string? Value)[] more) => Parts.Link("", [.. _used.Select(pair => (pair.Key, pair.Value)), .. more]);

    /// <summary>
    /// The filters for the audit. The ID of a contact or of a record, which can be one, belongs into a column of its own so that an erasure finds it.
    /// </summary>
    public string Describe() => string.Join('&', _used.Where(pair => pair.Value is not null).Select(pair => pair.Key switch
    {
        "contact" or "record" => $"{pair.Key}=one {pair.Key}",
        _ => $"{pair.Key}={pair.Value}",
    })) is { Length: > 0 } filters ? filters : "none";

    /// <summary>A parameter that is not one of the filters. To ignore it could show too much.</summary>
    public string? Unknown(IEnumerable<string> names) => names.FirstOrDefault(name => !_used.ContainsKey(name));

    // An invalid filter has no result set. An empty result would suggest that the search ran.
    public Html Results(Func<Html> content) => Html.Of($"{Form()}{Html.If(!IsWrong, content)}");

    private Html Form() => Html.Of(
        $"""
        <form class="filters" method="get" action="{path}" aria-label="Filter">{Html.Join(_fields, field => field)}
        <div class="buttons"><button type="submit" class="primary">Show results</button>{Html.If(_used.Values.Any(value => value is not null), () => Html.Of($"""<a class="button" href="{path}">Clear filters</a>"""))}</div></form>
        """);

    /// <param name="list">The rows on this page.</param>
    /// <param name="key">Column that orders the list.</param>
    public Html Pages(ListPage list, string key) => Html.If(list.HasMore || Filter.Before is not null, () => Html.Of(
        $"""
        <nav class="pages" aria-label="Pages">{Html.If(Filter.Before is not null, () => Html.Of($"""<a class="button" href="{Address(null)}">Newest</a>"""))}
        {Html.If(list.HasMore, () => Html.Of($"""<a class="button" rel="next" href="{Address(list.Rows[^1].Id(key))}">Older</a>"""))}</nav>
        """));

    /// <summary>What people type for a reference: small letters, no hyphen, and letters that the alphabet leaves out because they look like digits.</summary>
    internal static string? Normalize(string? reference)
    {
        if (reference is null) return null;
        var text = reference.ToUpperInvariant().Replace('O', '0').Replace('I', '1').Replace('L', '1').Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
        return text.Length == 8 ? $"{text[..4]}-{text[4..]}" : reference;
    }

    private string Address(Guid? before) =>
        Parts.Link(path, [.. _used.Select(pair => (pair.Key, pair.Value)), ("before", before?.ToString("D"))]);

    private string? Choice(string field, string label, IEnumerable<(string Value, string Text)> options)
    {
        var current = _used[field] = request.Query(field);
        // A value that is not offered any more, such as a removed site, still filters what is stored.
        var all = options.ToList();
        if (current is not null && all.All(option => option.Value != current)) all.Add((current, current));
        _fields.Add(Fields.Choice(field, label, current, [("", "All"), .. all]));
        return current;
    }

    private string? Input(string field, string label, IEnumerable<string> known, string? error = null, string? hint = null)
    {
        var current = _used[field] = request.Query(field);
        _isWrong |= error is not null;
        _fields.Add(Fields.Input(field, label, current, known, error, hint: hint));
        return current;
    }
}

/// <summary>Form fields with a visible label and, when needed, an error that belongs to them.</summary>
internal static class Fields
{
    public static Html Choice(string name, string label, string? current, IEnumerable<(string Value, string Text)> options) => Html.Of(
        $"""
        <div class="field"><label for="f-{name}">{label}</label><select id="f-{name}" name="{name}">{Html.Join(options, option => Html.Of(
            $"""<option value="{option.Value}"{(option.Value == (current ?? "") ? Html.Of($" selected") : default)}>{option.Text}</option>"""))}</select></div>
        """);

    public static Html Suggestions(string name, IEnumerable<string> known) => Html.Of(
        $"""<datalist id="l-{name}">{Html.Join(known, value => Html.Of($"""<option value="{value}"></option>"""))}</datalist>""");

    public static Html Input(string name, string label, string? current, IEnumerable<string> known, string? error = null, bool required = false, string? hint = null)
    {
        var suggestions = known.ToList();
        return Html.Of(
            $"""
            <div class="field"><label for="f-{name}">{label}</label><input id="f-{name}" name="{name}" value="{current}" autocomplete="off" spellcheck="false" maxlength="200"{Html.If(required, () => Html.Of($" required"))}{Html.If(suggestions.Count > 0, () => Html.Of($" list=\"l-{name}\""))}{Html.If(error is not null, () => Html.Of($" aria-invalid=\"true\""))}{Html.If(error is not null || hint is not null, () => Html.Of($" aria-describedby=\"{(error is null ? "h" : "e")}-{name}\""))}>
            {Html.If(name is "contact" or "job" or "value" or "record" or "staff", () => Html.Of($"""<bdi class="id-preview code" aria-hidden="true"></bdi>"""))}
            {Html.If(suggestions.Count > 0, () => Suggestions(name, suggestions))}
            {Html.If(error is not null, () => Html.Of($"""<p class="error" id="e-{name}">{error}</p>"""))}
            {Html.If(error is null && hint is not null, () => Html.Of($"""<p class="hint" id="h-{name}">{hint}</p>"""))}</div>
            """);
    }

    /// <summary>In UTC without the script, as every other time then.</summary>
    public static Html Moment(string name, string label, DateTimeOffset? value, string? error) => Html.Of(
        $"""
        <div class="field moment"><label for="f-{name}">{label}<span class="utc"> (UTC)</span></label><input type="datetime-local" step="any" id="f-{name}" name="{name}" value="{value?.ToString(value.Value.Second == 0 && value.Value.Millisecond == 0 ? "yyyy-MM-ddTHH:mm" : "yyyy-MM-ddTHH:mm:ss.FFF", CultureInfo.InvariantCulture)}"{Html.If(error is not null, () => Html.Of($" aria-invalid=\"true\" aria-describedby=\"e-{name}\""))}>
        {Html.If(error is not null, () => Html.Of($"""<p class="error" id="e-{name}">{error}</p>"""))}</div>
        """);
}
