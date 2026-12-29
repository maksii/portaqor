using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Pipeline;
using Portaqor.Storage;
using Portaqor.Threshold;

namespace Portaqor.Echo;

/// <summary>What a page says about its contact.</summary>
/// <param name="Page">The name that the stream or the last poll gave the page.</param>
/// <param name="Scopes">What it says in each of them.</param>
internal sealed record PresenceRequest(Guid Page, IReadOnlyList<ScopeDetails> Scopes);

/// <param name="Name">Of the scope.</param>
/// <param name="Key">Of the scope.</param>
/// <param name="Details">Null takes them back.</param>
/// <param name="Age">
/// Milliseconds since the user did it. A page sends its details again with every new stream, and that must not put them before those of another tab.
/// </param>
internal sealed record ScopeDetails(string Name, string Key, UncheckedJson? Details = null, long Age = 0);

/// <summary>JSON that is read a second time, as the type that the registration names.</summary>
[JsonConverter(typeof(Converter))]
internal sealed record UncheckedJson(byte[] Utf8)
{
    private sealed class Converter : JsonConverter<UncheckedJson>
    {
        public override UncheckedJson Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var value = JsonDocument.ParseValue(ref reader);
            return new UncheckedJson(System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(value.RootElement).ToArray());
        }

        public override void Write(Utf8JsonWriter writer, UncheckedJson value, JsonSerializerOptions options) => writer.WriteRawValue(value.Utf8);
    }
}

/// <summary>
/// <c>POST /v1/{site}/presence</c>: details of a contact in the scopes that its page follows. Any instance can take them, and the one with the stream keeps
/// them alive for as long as the page is open.
/// </summary>
internal sealed class PresenceEndpoint(
    IPageEdge edge, TopicQuestions questions, Registrations registrations, PortaqorSettings settings, IDatabase database, IChangeSignal signal, TimeProvider time) : IEndpointModule
{
    /// <summary>Every reader of a key gets the details of everybody there.</summary>
    public const int MostBytes = 1024;

    private static readonly InputContract Input = new(typeof(PresenceRequest));

    private readonly string[] _announcing = [.. registrations.Scopes.Values.Where(scope => scope.AnnouncesDetails).Select(scope => scope.Name)];

    private static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(10);

    /// <summary>A slow database can store the lease after the page has heard that its stream is open.</summary>
    private static readonly TimeSpan LeaseLimit = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan LeasePause = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Stores the details where the contact has a lease, until that lease ends at first. An event is written only when others see something else than before,
    /// so a page that sends the same again after it has moved to another instance stays silent.
    /// </summary>
    private const string Set = """
        WITH asked AS (
            SELECT a.scope, a.scope_key, a.details, now() - a.age AS set_at, least(l.expires_at, now() + interval '30 seconds') AS expires_at
              FROM unnest($5::text[], $6::text[], $7::jsonb[], $8::interval[]) AS a (scope, scope_key, details, age)
             CROSS JOIN LATERAL (
                SELECT max(p.expires_at) AS expires_at FROM portaqor.live_presence p
                 WHERE (p.environment, p.site, p.scope, p.scope_key, p.contact_id) = ($1, $2, a.scope, a.scope_key, $3) AND p.expires_at > now()) l
             WHERE l.expires_at IS NOT NULL
               AND (SELECT count(*) FROM portaqor.live_presence_detail d
                     WHERE (d.environment, d.site, d.scope, d.scope_key, d.contact_id) = ($1, $2, a.scope, a.scope_key, $3) AND d.page_id <> $4 AND d.expires_at > now()) < $9
        ), saved AS (
            INSERT INTO portaqor.live_presence_detail AS d (environment, site, scope, scope_key, contact_id, page_id, details, set_at, expires_at)
            SELECT $1, $2, scope, scope_key, $3, $4, details, set_at, expires_at FROM asked WHERE details IS NOT NULL
            ON CONFLICT (environment, site, scope, scope_key, contact_id, page_id) DO UPDATE
               SET details = excluded.details, set_at = excluded.set_at, expires_at = CASE WHEN d.expires_at > now() THEN d.expires_at ELSE excluded.expires_at END
        ), removed AS (
            DELETE FROM portaqor.live_presence_detail d USING asked a
             WHERE a.details IS NULL AND (d.environment, d.site, d.scope, d.scope_key, d.contact_id, d.page_id) = ($1, $2, a.scope, a.scope_key, $3, $4)
        ), told AS (
            INSERT INTO portaqor.event (environment, site, topic, kind, subject)
            SELECT $1, $2, $1 || '/' || $2 || '/scope/' || a.scope || '/' || a.scope_key, 'presence', a.scope
              FROM asked a
              LEFT JOIN LATERAL (
                SELECT d.details, d.set_at, d.page_id FROM portaqor.live_presence_detail d
                 WHERE (d.environment, d.site, d.scope, d.scope_key, d.contact_id) = ($1, $2, a.scope, a.scope_key, $3) AND d.expires_at > now()
                 ORDER BY d.set_at DESC, d.page_id DESC LIMIT 1) before ON true
              LEFT JOIN LATERAL (
                SELECT n.details FROM (
                    SELECT d.details, d.set_at, d.page_id FROM portaqor.live_presence_detail d
                     WHERE (d.environment, d.site, d.scope, d.scope_key, d.contact_id) = ($1, $2, a.scope, a.scope_key, $3) AND d.page_id <> $4 AND d.expires_at > now()
                    UNION ALL
                    SELECT a.details, a.set_at, $4 WHERE a.details IS NOT NULL) n
                 ORDER BY n.set_at DESC, n.page_id DESC LIMIT 1) after ON true
             WHERE a.scope = ANY ($10::text[]) AND before.details IS DISTINCT FROM after.details
        )
        SELECT scope, scope_key FROM asked
        """;

    private static readonly PageRoute Route = new(CallKind.Stream, "presence");

    public void Map(IEndpointRouteBuilder endpoints) => endpoints.MapGroup("/v1/{site}").MapPost("/presence", RunAsync);

    // PageEdge resolves and validates the site from the request's route values.
    private Task RunAsync(HttpContext http) => edge.RunAsync(http, Route, AnswerAsync);

    private async Task AnswerAsync(PageCaller caller, CancellationToken cancellationToken)
    {
        var call = caller.Call;
        if (call.Originator is not { Kind: OriginatorKind.Contact, ContactId: { } contact }) throw new PortaqorException(ErrorCode.Denied, "Only signed-in contacts have presence.");
        var request = (PresenceRequest)await caller.ReadAsync(Input, cancellationToken);
        var asked = Read(call, request);
        var started = time.GetTimestamp();
        var answers = await questions.AskAsync(call, [.. asked.Keys.Append(Question.AboutContact)], AskLimit, cancellationToken);
        if (answers.Values.Any(answer => answer.Answer is ScopeAnswer.Refused)) throw new PortaqorException(ErrorCode.Denied, "The contact may not follow every one of these scopes.");
        if (answers.Values.Any(answer => answer.Answer is ScopeAnswer.Unknown))
            throw new PortaqorException(ErrorCode.Unavailable, "Not every rule could be checked.") { RetryAfter = TimeSpan.FromSeconds(5) };

        while (true)
        {
            foreach (var place in await SaveAsync(call.Site, contact, request.Page, asked, cancellationToken)) asked.Remove(place);
            if (asked.Count == 0) break;
            if (time.GetElapsedTime(started) > LeaseLimit) throw new PortaqorException(ErrorCode.Conflict, "The contact does not follow every one of these scopes.");
            await Task.Delay(LeasePause, time, cancellationToken);
        }

        caller.Http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// A view sends the same for all its scopes, so those without details are left out. One with details must be there, or the page would believe that
    /// others see something.
    /// </summary>
    private Dictionary<Question, (string? Json, TimeSpan Age)> Read(CallState call, PresenceRequest request)
    {
        if (request.Scopes.Count > settings.Live.TopicsPerStream) throw PortaqorException.InvalidField("scopes", $"One stream follows at most {settings.Live.TopicsPerStream} jobs and scopes.");
        var asked = new Dictionary<Question, (string?, TimeSpan)>();
        for (var place = 0; place < request.Scopes.Count; place++)
        {
            var (name, value, details, age) = request.Scopes[place];
            if (!registrations.Scopes.TryGetValue(name, out var scope) || !scope.IsOn(call.Site) || !Names.IsScopeKey(value) || !scope.Accepts(new ScopeKey(value)))
                throw new PortaqorException(ErrorCode.Denied, "One of the scopes does not exist here.");
            if (scope.Details is not { } contract) continue;
            var field = $"scopes[{place}].details";
            if (!asked.TryAdd(Question.AboutScope(scope, new ScopeKey(value)), (Check(call, contract, details, field, scope.MaxDetailBytes), TimeSpan.FromMilliseconds(Math.Clamp(age, 0, 86_400_000)))))
                throw PortaqorException.InvalidField($"scopes[{place}]", "Name each scope and key once.");
        }

        return asked.Count > 0 ? asked : throw PortaqorException.InvalidField("scopes", "None of these scopes takes details.");
    }

    /// <summary>The declared fields only, in the form in which they are stored.</summary>
    private static string? Check(CallState call, InputContract contract, UncheckedJson? details, string field, int maxBytes)
    {
        if (details is null) return null;
        byte[] json;
        try
        {
            json = contract.Write(contract.Read(details.Utf8, call.Services));
        }
        catch (PortaqorException exception) when (exception is { Code: ErrorCode.Invalid, Fields: { } fields })
        {
            throw PortaqorException.Refuse(fields.ToDictionary(entry => entry.Key == "$" ? field : InputContract.Join(field, entry.Key), entry => entry.Value));
        }

        if (json.Length > maxBytes) throw PortaqorException.InvalidField(field, $"Details have at most {maxBytes} bytes.");
        return System.Text.Encoding.UTF8.GetString(json);
    }

    /// <returns>Where the contact has a lease. The others are left as they were.</returns>
    private async Task<List<Question>> SaveAsync(
        SiteRuntime site, Guid contact, Guid page, Dictionary<Question, (string? Json, TimeSpan Age)> asked, CancellationToken cancellationToken)
    {
        var found = new List<Question>();
        try
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(Set, connection)
            {
                Parameters =
                {
                    Parameters.Text(site.Environment.Name), Parameters.Text(site.Name), Parameters.Id(contact), Parameters.Id(page),
                    Parameters.Texts([.. asked.Keys.Select(question => question.Scope!.Name)]), Parameters.Texts([.. asked.Keys.Select(question => question.Key.Value)]),
                    new NpgsqlParameter<string?[]> { TypedValue = [.. asked.Values.Select(value => value.Json)] },
                    new NpgsqlParameter<TimeSpan[]> { TypedValue = [.. asked.Values.Select(value => value.Age)] }, Parameters.Number(settings.Live.StreamsPerContact), Parameters.Texts(_announcing),
                },
            };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) found.Add(Question.AboutScope(registrations.Scopes[reader.GetString(0)], new ScopeKey(reader.GetString(1))));
        }
        catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }

        if (found.Count > 0) signal.Ring(Hints.Event);
        return found;
    }
}
