using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Portaqor.Performance.Roles;

namespace Portaqor.Performance.Endurance;

/// <summary>What the product answered in the end.</summary>
/// <param name="Accepted">200 or 202.</param>
/// <param name="Unknown">No definite answer: it may have happened.</param>
internal sealed record Answer(bool Accepted, bool Unknown, int Status, string? Code, JsonNode? Body);

/// <summary>
/// A client as careful as a real one: it sends the same request with the same key again until the answer is definite, to any instance, because there
/// are no sticky sessions.
/// </summary>
internal sealed class LoadClient(HttpClient http, IReadOnlyList<string> bases)
{
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(20);

    /// <summary>Short enough that the keys, kept for five minutes in this scenario, outlive every repetition.</summary>
    public static readonly TimeSpan GiveUp = TimeSpan.FromMinutes(3);

    public string Base => bases[Random.Shared.Next(bases.Count)];

    public static HttpRequestMessage Page(HttpMethod method, string address, Contact? contact, string? key = null)
    {
        var request = contact?.Request(method, address) ?? new HttpRequestMessage(method, address);
        if (contact is null)
        {
            request.Headers.Add("Origin", World.Origin);
            request.Headers.Add("Portaqor-Client", "1.0.0");
        }

        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    public static HttpContent Json(string text) => new StringContent(text, MediaTypeHeaderValue.Parse("application/json"));

    /// <summary>One request to one instance. A status of 0 means that no answer arrived.</summary>
    public async Task<Answer> OnceAsync(Func<string, HttpRequestMessage> request, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Attempt);
        try
        {
            using var message = request(Base);
            using var response = await http.SendAsync(message, limit.Token);
            var text = await response.Content.ReadAsStringAsync(limit.Token);
            JsonNode? body = null;
            if (text.StartsWith('{')) body = JsonNode.Parse(text);
            var status = (int)response.StatusCode;
            var code = status < 300 ? null : body?["code"]?.GetValue<string>();
            return new Answer(status is 200 or 202, false, status, code, body);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or System.Text.Json.JsonException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new Answer(false, true, 0, null, null);
        }
    }

    /// <summary>Repeats the request until the product says yes or no, or says that it does not know.</summary>
    public async Task<Answer> UntilDefiniteAsync(Func<string, HttpRequestMessage> request, CancellationToken cancellationToken)
    {
        var started = TimeProvider.System.GetTimestamp();
        var maybe = false;
        var pause = TimeSpan.FromMilliseconds(300);
        while (true)
        {
            var answer = await OnceAsync(request, cancellationToken);
            if (answer.Accepted) return answer;
            if (answer.Code == "outcome_unknown") return answer with { Unknown = true };
            // A refusal is final. Too many calls, a request that still runs and every failure of the service are tried again.
            if (answer.Status is >= 400 and < 500 and not 409 and not 429) return answer with { Unknown = maybe };
            maybe |= answer.Status is 0 or >= 500 || answer.Code == "in_progress";
            if (TimeProvider.System.GetElapsedTime(started) > GiveUp) return answer with { Unknown = maybe };
            await Task.Delay(pause, cancellationToken);
            pause = TimeSpan.FromMilliseconds(Math.Min(3000, pause.TotalMilliseconds * 2));
        }
    }
}
