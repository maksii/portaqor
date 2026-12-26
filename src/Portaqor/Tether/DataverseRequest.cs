using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>One operation of the Web API, sent alone or as a part of a batch.</summary>
internal sealed record DataverseRequest
{
    /// <summary>Matches every version, but only of a row that exists.</summary>
    public const string AnyVersion = "*";

    /// <summary>Labels of choices, tables of lookups, and what paging needs. Nothing else is asked for.</summary>
    public const string Annotations =
        "odata.include-annotations=\"Microsoft.Dynamics.CRM.lookuplogicalname,Microsoft.Dynamics.CRM.morerecords,"
        + "Microsoft.Dynamics.CRM.fetchxmlpagingcookie,OData.Community.Display.V1.FormattedValue\"";

    private string _type = "application/json;charset=utf-8";
    private string _boundary = "";
    private MappedUser? _actingAs;

    private DataverseRequest(HttpMethod method, string address, string table)
    {
        Method = method;
        Address = address;
        Table = table;
    }

    public HttpMethod Method { get; }

    /// <summary>Below <c>/api/data/v9.2/</c>, encoded. It can contain values: never log or trace it.</summary>
    public string Address { get; }

    /// <summary>For logs, spans and messages: the table or the message.</summary>
    public string Table { get; }

    public ReadOnlyMemory<byte> Body { get; private init; }

    /// <summary>The parts of a batch, else empty.</summary>
    public IReadOnlyList<DataverseRequest> Parts { get; private init; } = [];

    /// <summary>For a batch: the caller looks at the problem of each part. Otherwise one failed part fails the batch.</summary>
    public bool ContinuesOnError { get; private init; }

    /// <summary>For detailed logs: the query without its values.</summary>
    public Func<string>? Shape { get; init; }

    /// <summary>For <c>If-Match</c>.</summary>
    public string? Version { get; private init; }

    public string? Prefer { get; init; }

    /// <summary>What it changes, such as "update of a row". Null for a question.</summary>
    public string? Effect { get; init; }

    /// <summary>It can be sent again although nobody knows whether it was carried out.</summary>
    public bool IsRepeatable { get; init; }

    /// <summary>A question. It can always be repeated.</summary>
    public static DataverseRequest Get(string address, string table) => new(HttpMethod.Get, address, table) { IsRepeatable = true };

    public static DataverseRequest Post(string address, string table, ReadOnlyMemory<byte> body) => new(HttpMethod.Post, address, table) { Body = body };

    public static DataverseRequest Patch(string address, string table, ReadOnlyMemory<byte> body, string version) =>
        new(HttpMethod.Patch, address, table) { Body = body, Version = Checked(version, table) };

    public static DataverseRequest Delete(string address, string table, string version) => new(HttpMethod.Delete, address, table) { Version = Checked(version, table) };

    /// <summary>Several requests in one.</summary>
    public static DataverseRequest Batch(IReadOnlyList<DataverseRequest> parts, bool continueOnError = false)
    {
        var boundary = $"batch_{Guid.NewGuid():N}";
        return new(HttpMethod.Post, "$batch", parts[^1].Table)
        {
            Parts = parts,
            ContinuesOnError = continueOnError,
            Body = Write(parts, boundary),
            Prefer = continueOnError ? "odata.continue-on-error" : null,
            Effect = parts.FirstOrDefault(part => part.Effect is not null)?.Effect,
            IsRepeatable = parts.All(part => part.IsRepeatable),
            Shape = () => string.Join(' ', parts.Select(part => part.Shape?.Invoke()).OfType<string>()),
            _type = $"multipart/mixed;boundary={boundary}",
            _boundary = boundary,
        };
    }

    /// <summary>
    /// The same request, run as the user of a contact. In a batch the header goes on the outer request and on every part: a part without it would run
    /// as the application, and the header of the outer request does not count for the parts.
    /// </summary>
    public DataverseRequest ActingAs(MappedUser user)
    {
        if (Parts.Count == 0) return this with { _actingAs = user };
        IReadOnlyList<DataverseRequest> parts = [.. Parts.Select(part => part.ActingAs(user))];
        return this with { _actingAs = user, Parts = parts, Body = Write(parts, _boundary) };
    }

    /// <summary>Without the address, which can contain values.</summary>
    public override string ToString() => $"{Method} {Table}";

    public HttpRequestMessage ToMessage(Uri api, string token)
    {
        var message = new HttpRequestMessage(Method, new Uri(api, Address));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        foreach (var (name, value) in Headers()) message.Headers.TryAddWithoutValidation(name, value);
        if (!Body.IsEmpty) message.Content = new ReadOnlyMemoryContent(Body) { Headers = { ContentType = MediaTypeHeaderValue.Parse(_type) } };
        return message;
    }

    /// <summary>The headers, for a request and for a part of a batch.</summary>
    public IEnumerable<(string Name, string Value)> Headers()
    {
        if (Version is not null) yield return ("If-Match", Version);
        yield return ("Accept", "application/json");
        yield return ("OData-Version", "4.0");
        yield return ("OData-MaxVersion", "4.0");
        if (_actingAs is not null) yield return ("MSCRMCallerID", _actingAs.Id.ToString("D"));
        if (Prefer is not null) yield return ("Prefer", Prefer);
    }

    private static ReadOnlyMemory<byte> Write(IReadOnlyList<DataverseRequest> parts, string boundary)
    {
        var body = new ArrayBufferWriter<byte>(4096);
        foreach (var part in parts)
        {
            Text($"--{boundary}\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n\r\n{part.Method} {DataverseClient.ApiPath}{part.Address} HTTP/1.1\r\n");
            foreach (var (name, value) in part.Headers()) Text($"{name}: {value}\r\n");
            if (!part.Body.IsEmpty) Text($"Content-Type: {part._type}\r\n");
            Text("\r\n");
            body.Write(part.Body.Span);
            Text("\r\n");
        }

        Text($"--{boundary}--\r\n");
        return body.WrittenMemory;

        void Text(string text) => Encoding.UTF8.GetBytes(text, body);
    }

    /// <summary>
    /// A changing request without a valid version throws, before anything is sent: Dataverse would create a missing row, and it reads a malformed
    /// version as "any".
    /// </summary>
    private static string Checked(string version, string table) =>
        version == AnyVersion || (version is ['W', '/', '"', .. { Length: > 0 } value, '"'] && !value.AsSpan().ContainsAnyExceptInRange('#', '~')) ? version
            : throw new InvalidOperationException($"A change of '{table}' needs the version of the row.");
}

/// <summary>Why Dataverse did not do what was asked. Always the cause inside a <see cref="PortaqorException"/>.</summary>
/// <remarks>It has no text of Dataverse, because such a text can repeat values.</remarks>
internal sealed class DataverseException(HttpStatusCode? status, string? code, string message, bool mayBeDone, Exception? cause) : Exception(message, cause)
{
    /// <summary>Null without an answer.</summary>
    public HttpStatusCode? Status { get; } = status;

    /// <summary>Such as <c>0x80040217</c>, in lower case.</summary>
    public string? Code { get; } = code;

    /// <summary>It was a write, and nobody knows whether it was carried out.</summary>
    public bool MayBeDone { get; } = mayBeDone;
}
