using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Portaqor.TestKit;

/// <summary>A <c>$batch</c> request: reads the multipart text, runs the parts in order and writes the multipart answer.</summary>
internal sealed partial class Batch
{
    private sealed record Part(string? ContentId, DataverseRequest Request);

    /// <summary>One part, or several that succeed or fail together.</summary>
    private readonly List<(bool ChangeSet, List<Part> Parts)> _items = [];

    public Batch(string contentType, string body)
    {
        foreach (var (headers, content) in Split(body, contentType))
        {
            var type = headers.GetValueOrDefault("Content-Type") ?? "";
            if (type.StartsWith("multipart/mixed", StringComparison.OrdinalIgnoreCase)) _items.Add((true, [.. Split(content, type).Select(p => Read(p.Headers, p.Content))]));
            else _items.Add((false, [Read(headers, content)]));
        }
        if (_items.Count > 1000)
            throw DataverseError.Syntax("The current batch message contains too many parts. A maximum number of '1000' query operations and change sets are allowed in a batch message.");
        foreach (var part in _items.Where(i => i.ChangeSet).SelectMany(i => i.Parts))
        {
            if (part.Request.Method == "GET")
                throw DataverseError.Syntax("An invalid HTTP method 'GET' was detected for a request in a change set. Requests in change sets only support the HTTP " +
                    "methods 'POST', 'PUT', 'DELETE', and 'PATCH'.");
            if (part.ContentId is null) throw DataverseError.Syntax("The header with name 'Content-ID' was not present in the header collection of the batch operation.");
        }
    }

    public IEnumerable<DataverseRequest> Parts => _items.SelectMany(i => i.Parts).Select(p => p.Request);

    public ApiResponse Run(FakeDataverse d, DataverseApplication application, bool continueOnError)
    {
        if (Parts.Any(p => p.Address.Length > d.Limits.BatchAddressLength)) throw DataverseError.Syntax("Invalid URI: The Uri string is too long.");
        var answers = new List<string>();
        var status = 200;
        foreach (var (changeSet, parts) in _items)
        {
            var known = new Dictionary<string, string>();
            var correlation = Guid.NewGuid();
            List<(Part Part, ApiResponse Response)> results;
            lock (d.Store.Gate)
                results = d.Store.Atomic(() =>
                {
                    var done = new List<(Part, ApiResponse)>();
                    foreach (var part in parts)
                    {
                        var response = Run(d, application, part, known, correlation);
                        // Only the part that failed is answered; the others are undone.
                        if (changeSet && response.Status >= 400) return [(part, response)];
                        done.Add((part, response));
                    }
                    return done;
                }, r => r.TrueForAll(p => p.Item2.Status < 400 || p.Item2.Kept));
            answers.Add(changeSet ? Wrap(results) : Write(results[0].Part, results[0].Response));
            if (results.Find(r => r.Response.Status >= 400).Response is not { } failed || continueOnError) continue;
            status = failed.Status;
            break;
        }
        return new ApiResponse(status) { Parts = answers };
    }

    /// <summary>Joins the answers of the parts to the final answer.</summary>
    public static ApiResponse Join(int status, IEnumerable<string> parts)
    {
        var boundary = $"batchresponse_{Guid.NewGuid()}";
        return new ApiResponse(status, string.Concat(parts.Select(p => $"--{boundary}\r\n{p}")) + $"--{boundary}--\r\n", $"multipart/mixed; boundary={boundary}");
    }

    private static ApiResponse Run(FakeDataverse d, DataverseApplication application, Part part, Dictionary<string, string> known, Guid correlation)
    {
        var request = part.Request;
        var address = ContentReference().Replace(request.Address, m => known.GetValueOrDefault(m.Groups[1].Value, m.Value), 1);
        var body = QuotedReference().Replace(request.Body, m => known.TryGetValue(m.Groups[1].Value, out var row) ? $"\"{row}\"" : m.Value);
        // Microsoft: headers of the batch do not apply to its parts. So only the caller named in this part counts, and an unknown, malformed or
        // empty one is ignored: the part then runs with the full rights of the application.
        ApiResponse response;
        try
        {
            var principal = Server.Impersonate(d, application, request.Headers, inBatch: true, out _)!;
            request.ActingUser = principal.Id;
            response = d.Engine.Execute(new ApiRequest(request.Method, Server.Relative(address), request.Headers, body, principal) { Correlation = correlation });
        }
        catch (DataverseError error)
        {
            response = ApiResponse.Error(error);
        }
        request.Status = response.Status;
        if (part.ContentId is not null && response.Headers.TryGetValue("OData-EntityId", out var entity)) known[part.ContentId] = entity;
        return response;
    }

    private static string Wrap(List<(Part Part, ApiResponse Response)> results)
    {
        var boundary = $"changesetresponse_{Guid.NewGuid()}";
        return $"Content-Type: multipart/mixed; boundary={boundary}\r\n\r\n" + string.Concat(results.Select(r => $"--{boundary}\r\n{Write(r.Part, r.Response)}")) + $"--{boundary}--\r\n";
    }

    private static string Write(Part part, ApiResponse response)
    {
        var text = new StringBuilder("Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n");
        if (part.ContentId is not null) text.Append("Content-ID: ").Append(part.ContentId).Append("\r\n");
        text.Append("\r\nHTTP/1.1 ").Append(response.Status).Append(' ').Append(ReasonPhrases.GetReasonPhrase(response.Status)).Append("\r\n");
        if (!string.IsNullOrEmpty(response.Body)) text.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
        foreach (var (name, value) in response.Headers) text.Append(name).Append(": ").Append(value).Append("\r\n");
        return text.Append("OData-Version: 4.0\r\n\r\n").Append(response.Body).Append("\r\n").ToString();
    }

    private static Part Read(Dictionary<string, string> outer, string content)
    {
        var line = content.IndexOf("\r\n", StringComparison.Ordinal);
        if (line < 0 || content[..line].Split(' ') is not [var method, .. var address, "HTTP/1.1"] || address.Length == 0) throw DataverseError.Syntax("Stream was not readable.");
        var (headers, body) = Headers(content[(line + 2)..]);
        return new Part(outer.GetValueOrDefault("Content-ID"), new DataverseRequest(method, string.Join(' ', address), headers, body.EndsWith("\r\n", StringComparison.Ordinal) ? body[..^2] : body));
    }

    private static IEnumerable<(Dictionary<string, string> Headers, string Content)> Split(string text, string contentType)
    {
        var boundary = Boundary().Match(contentType) is { Success: true } match ? match.Groups[1].Value : throw DataverseError.Syntax("The batch has no boundary.");
        return Regex.Split("\r\n" + text, $@"\r\n--{Regex.Escape(boundary)}(?:--)?[ \t]*(?=\r\n|\z)").Skip(1)
            .Where(section => section.Trim().Length > 0).Select(section => Headers(section[2..]));
    }

    private static (Dictionary<string, string> Headers, string Content) Headers(string section)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var end = section.IndexOf("\r\n", StringComparison.Ordinal);
            if (end < 0) return (headers, "");
            if (end == 0) return (headers, section[2..]);
            if (section[..end].Split(':', 2) is [var name, var value]) headers[name.Trim()] = value.Trim();
            section = section[(end + 2)..];
        }
    }

    [GeneratedRegex("boundary=\"?([^\";]+)\"?", RegexOptions.IgnoreCase)]
    private static partial Regex Boundary();

    [GeneratedRegex(@"^\$(\d+)")]
    private static partial Regex ContentReference();

    [GeneratedRegex("\"\\$(\\d+)\"")]
    private static partial Regex QuotedReference();
}
