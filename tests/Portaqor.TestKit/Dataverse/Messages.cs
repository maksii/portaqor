using System.Text.Json.Nodes;

namespace Portaqor.TestKit;

/// <summary>The <c>Prefer</c> header of one request.</summary>
internal sealed class Preferences
{
    private readonly List<string> _annotations = [];

    public Preferences(string? header)
    {
        foreach (var part in Split(header ?? ""))
        {
            var (name, value) = part.Split('=', 2) is [var left, var right] ? (left.Trim(), right.Trim().Trim('"')) : (part.Trim(), "");
            switch (name.ToLowerInvariant())
            {
                case "return": Representation = value == "representation"; break;
                case "odata.include-annotations":
                    HasAnnotationPreference = true;
                    _annotations.AddRange(value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                    break;
                case "odata.maxpagesize": PageSize = ODataText.Positive("odata.maxpagesize", value); break;
                case "odata.track-changes": TrackChanges = true; break;
                case "odata.continue-on-error": ContinueOnError = true; break;
                default: continue;
            }
            if (name != "odata.continue-on-error") Applied.Add(part.Trim());
        }

    }

    /// <summary>As observed in Dataverse: with change tracking first, annotations after the page size make the header invalid.</summary>
    public bool Refused
    {
        get
        {
            var names = Applied.ConvertAll(part => part.Split('=')[0].Trim());
            var (track, size, annotations) = (names.IndexOf("odata.track-changes"), names.IndexOf("odata.maxpagesize"), names.IndexOf("odata.include-annotations"));
            return track >= 0 && size > track && annotations > size;
        }
    }

    public bool Representation { get; }
    public bool HasAnnotationPreference { get; }
    public bool TrackChanges { get; }
    public bool ContinueOnError { get; }
    public int? PageSize { get; }
    public List<string> Applied { get; } = [];

    /// <summary>True when the caller asked for this annotation, by name or with a pattern such as <c>Microsoft.Dynamics.CRM.*</c>.</summary>
    public bool Annotates(string name) =>
        _annotations.Exists(a => a == "*" || a == name || (a.EndsWith('*') && name.StartsWith(a[..^1], StringComparison.Ordinal)));

    private static IEnumerable<string> Split(string header)
    {
        var (start, quoted) = (0, false);
        for (var i = 0; i <= header.Length; i++)
        {
            if (i < header.Length && header[i] == '"') quoted = !quoted;
            if (i < header.Length && (quoted || header[i] != ',')) continue;
            if (header[start..i].Trim().Length > 0) yield return header[start..i];
            start = i + 1;
        }
    }
}

/// <summary>One operation: a direct request or a part of a batch.</summary>
internal sealed class ApiRequest
{
    public ApiRequest(string method, string address, IReadOnlyDictionary<string, string> headers, string body, Principal principal)
    {
        Method = method;
        Headers = headers;
        Body = body;
        Principal = principal;
        Preferences = new Preferences(headers.GetValueOrDefault("Prefer"));
        var question = address.IndexOf('?', StringComparison.Ordinal);
        Path = Uri.UnescapeDataString(question < 0 ? address : address[..question]);
        RawQuery = question < 0 ? "" : address[(question + 1)..];
        foreach (var pair in RawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var (name, value) = pair.Split('=', 2) is [var left, var right] ? (left, right) : (pair, "");
            Query[Decode(name)] = Decode(value);
        }

        // Like ASP.NET, a plus sign in a query is a space.
        static string Decode(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));
    }

    public string Method { get; }

    /// <summary>The decoded address below <c>/api/data/v9.2/</c>, without the query.</summary>
    public string Path { get; }

    public string RawQuery { get; }
    public Dictionary<string, string> Query { get; } = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, string> Headers { get; }
    public string Body { get; }
    public Principal Principal { get; }
    public Preferences Preferences { get; }

    /// <summary>The query option "tag", which events carry on. Microsoft: bulk messages lose it.</summary>
    public string? Tag => Path.EndsWith("Multiple", StringComparison.Ordinal) ? null : Query.GetValueOrDefault("tag");

    /// <summary>Shared by all changes of one request, and by all parts of a change set.</summary>
    public Guid Correlation { get; init; } = Guid.NewGuid();

    public JsonObject Json(string set)
    {
        try
        {
            return JsonNode.Parse(Body) as JsonObject ?? throw Broken();
        }
        catch (System.Text.Json.JsonException)
        {
            throw Broken();
        }

        DataverseError Broken() => DataverseError.Payload(set, "System.ArgumentException: Stream was not readable.");
    }
}

/// <summary>The answer to one operation.</summary>
internal sealed record ApiResponse(int Status, string? Body = null, string ContentType = "application/json; odata.metadata=minimal")
{
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the work stays done although the answer is an error.</summary>
    public bool Kept { get; init; }

    /// <summary>The answers inside a batch, so that a fault can remove or swap them.</summary>
    public List<string>? Parts { get; init; }

    public static ApiResponse Html(int status, string title = "") => new(status, title.Length == 0 ? "" :
        $"<!DOCTYPE HTML PUBLIC \"-//W3C//DTD HTML 4.01//EN\">\r\n<HTML><HEAD><TITLE>{title}</TITLE></HEAD><BODY><h2>{title}</h2></BODY></HTML>", "text/html; charset=us-ascii");

    public static ApiResponse Json(JsonNode body, int status = 200) => new(status, body.ToJsonString());

    public static ApiResponse Error(DataverseError error, Preferences? preferences = null)
    {
        var body = new JsonObject { ["code"] = error.Code, ["message"] = error.Message };
        if (preferences?.Annotates("Microsoft.PowerApps.CDS.HelpLink") == true)
        {
            body["@Microsoft.PowerApps.CDS.HelpLink"] =
                $"http://go.microsoft.com/fwlink/?LinkID=398563&error=Microsoft.Crm.CrmException%3a{error.Code.Replace("0x", "", StringComparison.Ordinal)}&client=platform";
            body["@Microsoft.PowerApps.CDS.InnerError.Message"] = error.Message;
        }
        return new ApiResponse(error.Status, new JsonObject { ["error"] = body }.ToJsonString());
    }
}

/// <summary>Writes column values with the annotations a caller asked for.</summary>
internal sealed class RowWriter(FakeDataverse d, Preferences preferences)
{
    private const string Formatted = "OData.Community.Display.V1.FormattedValue";
    private const string Attribute = "OData.Community.Display.V1.AttributeName";
    private const string Navigation = "Microsoft.Dynamics.CRM.associatednavigationproperty";
    private const string LogicalName = "Microsoft.Dynamics.CRM.lookuplogicalname";

    /// <summary>Writes one value. FetchXML gives joined columns the name <c>alias.column</c>.</summary>
    public void Column(JsonObject json, ColumnModel column, object? value, string? alias, string? link)
    {
        var name = alias ?? (link is null ? column.Property : $"{link}.{column.Name}");
        void Annotate(string annotation, string? text)
        {
            if (text is not null && preferences.Annotates(annotation)) json[$"{name}@{annotation}"] = text;
        }

        if (alias is not null || link is not null) Annotate(Attribute, column.Name);
        if (value is Reference reference)
        {
            if (d.Tables.GetValueOrDefault(reference.Table)?.PrimaryName is { } primary)
                Annotate(Formatted, d.Store.Find(reference.Table, reference.Id)?[primary] as string);
            if (alias is null && link is null)
                Annotate(Navigation, d.OneToManyList.Find(r => r.Column == column.Name && r.Referenced == reference.Table
                    && d.Tables[r.Referencing].Find(column.Name) == column)?.Navigation);
            Annotate(LogicalName, reference.Table);
        }
        else Annotate(Formatted, Values.Format(column, value));
        json[name] = Values.ToJson(value);
    }
}
