using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Pipeline;
using Portaqor.Scry;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.Echo;

/// <summary>What a page sends to follow something.</summary>
/// <param name="Jobs">IDs of jobs.</param>
/// <param name="Scopes">Scopes with their keys.</param>
/// <param name="After">The position of the last event that the page has seen.</param>
/// <param name="Notices">A signed-in page with notification handlers wants wake-up hints.</param>
internal sealed record FollowRequest(IReadOnlyList<Guid>? Jobs = null, IReadOnlyList<FollowedScope>? Scopes = null, string? After = null, bool Notices = false);

/// <summary>A scope as the page names it. The server builds the topic.</summary>
internal sealed record FollowedScope(string Name, string Key);

/// <summary>
/// <c>POST /v1/{site}/events</c>: the live stream, and with <c>Accept: application/json</c> the new events at once, for pages behind a proxy that
/// holds streams back.
/// </summary>
internal sealed class EventsEndpoint(
    IPageEdge edge, LiveStreams streams, TopicQuestions questions, EventStore store, ShownJobs shownJobs, Registrations registrations, PortaqorSettings settings,
    IRedactor redactor,
    ILogger<EventsEndpoint> logger, TimeProvider time) : IEndpointModule
{
    /// <summary>Name of the call in logs and for staff.</summary>
    public const string Name = "events";

    /// <summary>
    /// A page without an answer for five seconds believes that a proxy holds the stream back. So a rule that takes longer delays its own events
    /// and not the opening.
    /// </summary>
    private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(3);

    /// <summary>For the questions without a stream, which have no second chance.</summary>
    private static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(10);

    private static readonly InputContract Input = new(typeof(FollowRequest));

    public void Map(IEndpointRouteBuilder endpoints)
    {
        var route = new PageRoute(CallKind.Stream, Name, AllowVisitors: true);
        endpoints.MapPost("/v1/{site}/events", http => edge.RunAsync(http, route, AnswerAsync));
    }

    private async Task AnswerAsync(PageCaller caller, CancellationToken cancellationToken)
    {
        var request = (FollowRequest)await caller.ReadAsync(Input, cancellationToken);
        var asked = Read(caller.Call, request);
        if (WantsJson(caller.Http.Request)) await AnswerOnceAsync(caller, asked, request, cancellationToken);
        else await StreamAsync(caller, asked, request, cancellationToken);
    }

    /// <summary>
    /// One entry for each place in the request: jobs first, then scopes. Null for what cannot exist: an unknown scope, a scope of another site, a
    /// key in a wrong form. It is refused like something forbidden, and nothing is asked about it.
    /// </summary>
    private Question?[] Read(CallState call, FollowRequest request)
    {
        var (jobs, scopes) = (request.Jobs ?? [], request.Scopes ?? []);
        if (call.IsPublic && (jobs.Count != 1 || scopes.Count > 0)) throw PortaqorException.InvalidField("jobs", "A visitor follows one job with its key, and nothing else.");
        if (jobs.Count + scopes.Count > settings.Live.TopicsPerStream)
            throw PortaqorException.InvalidField("scopes", $"One stream follows at most {settings.Live.TopicsPerStream} jobs and scopes.");
        return [.. jobs.Select(id => (Question?)Question.AboutJob(id)), .. scopes.Select(scope => Read(call.Site, scope))];
    }

    private Question? Read(SiteRuntime site, FollowedScope asked)
    {
        if (!registrations.Scopes.TryGetValue(asked.Name, out var scope) || !scope.IsOn(site) || !Names.IsScopeKey(asked.Key)) return null;
        var key = new ScopeKey(asked.Key);
        return scope.Accepts(key) ? Question.AboutScope(scope, key) : null;
    }

    private async Task StreamAsync(PageCaller caller, Question?[] asked, FollowRequest request, CancellationToken cancellationToken)
    {
        var (http, call) = (caller.Http, caller.Call);
        var requested = QuestionsOf(call, asked).ToArray();
        var stream = streams.Open(http, call, [.. questions.TopicsOf(requested)], caller.ExpiresAt, request.Notices);
        try
        {
            var answers = await questions.AskAsync(call, requested, OpenLimit, cancellationToken);
            var refused = Refused(asked, answers);
            ReportRefused(call, request, refused);

            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-store, no-transform";
            // nginx and others keep a response back otherwise.
            http.Response.Headers["X-Accel-Buffering"] = "no";
            http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            var opening = streams.Begin(stream, answers, request.After, refused);
            call.IsEventStream = true;
            await stream.RunAsync(opening, CatchUpAsync, cancellationToken);
        }
        finally
        {
            streams.Remove(stream);
        }

        async Task CatchUpAsync(LiveStream target, CatchUp missed)
        {
            var isLost = await ReplayAsync(target, missed);
            // What is lost can also be the end of a job that the page still shows.
            string[] lists = isLost ? [.. missed.Lists.Union(missed.Topics.Where(Topics.IsShown))] : missed.Lists;
            if (lists.Length == 0) return;
            try
            {
                target.Write(Frame.Lists(lists, await shownJobs.ListAsync(lists, cancellationToken)));
            }
            catch (Exception exception) when (exception is OperationCanceledException or PortaqorException { Code: ErrorCode.Unavailable })
            {
                target.TryAbort();
            }
        }

        // True when the page misses events for good.
        async Task<bool> ReplayAsync(LiveStream target, CatchUp missed)
        {
            // Without a position of the page there is nothing to catch up. After a change of the history a reset follows in the queue.
            if (missed.Topics.Length == 0 || missed.From == missed.To || missed.Mark != streams.State!.Mark) return false;
            IReadOnlyList<StoredEvent>? events;
            try
            {
                events = await store.ReadMissedAsync(missed.Topics, missed.Starts, missed.From, missed.To, call.Originator.ContactId, missed.Roles, target.Notices, cancellationToken);
                events = await store.ForDeliveryAsync(events, cancellationToken);
            }
            catch (Exception exception) when (exception is OperationCanceledException or PortaqorException { Code: ErrorCode.Unavailable })
            {
                // The page keeps its position and comes again. Its reader has logged the outage for all streams.
                target.TryAbort();
                return false;
            }

            var bytes = SizeOf(events);
            var body = http.Features.Get<AnswerBody>();
            // A caller whose other answers wait already gets no more of what it missed, and reads its state again.
            if (events is null || body?.TryKeep(bytes) == false)
            {
                target.Write(Frame.Lost(missed.Mark, missed.To));
                return true;
            }

            foreach (var stored in events)
            {
                if (Frame.Of(stored, missed.Mark, logger, redactor) is { } frame) target.Write(frame);
            }

            // The room is held until the page has it.
            if (bytes > AnswerBody.Small && !await target.FlushAsync()) return false;
            body?.TryKeep(0);

            // The page has everything up to here. Without this a page whose topics are quiet would keep a position that grows too old.
            if (missed is { IsFirst: true, Safe: null } && missed.To > missed.From) target.Write(Frame.Ready(missed.Mark, missed.To, []));
            return false;
        }
    }

    private async Task AnswerOnceAsync(PageCaller caller, Question?[] asked, FollowRequest request, CancellationToken cancellationToken)
    {
        var (http, call, after) = (caller.Http, caller.Call, request.After);
        var askedAt = time.GetTimestamp();
        var answers = await questions.AskAsync(call, [.. QuestionsOf(call, asked)], AskLimit, cancellationToken);
        // An ordinary one-off read is never a heartbeat. Older hosts ignore these optional media type parameters.
        var type = http.Request.GetTypedHeaders().Accept is [var only] ? only : null;
        var mark = Parameter("presence");
        // The first answer names the page, and its next questions repeat the name.
        Guid? page = mark is "1" or "2" && answers.Any(answer => answer is { Key.Scope: { Details: not null } scope, Value.Answer: ScopeAnswer.Allowed }
            && (mark == "2" ? scope.HiddenPollLifetime : scope.PollLifetime) > TimeSpan.Zero)
            ? Guid.TryParseExact(Parameter("page"), "D", out var known) && known != Guid.Empty ? known : Guid.NewGuid() : null;
        if (mark is "1" or "2")
            await LiveStreams.WaitForPublicationAsync(streams.PollPresence(call, answers, askedAt, caller.ExpiresAt, isHidden: mark is "2", page), cancellationToken);
        var refused = Refused(asked, answers);
        ReportRefused(call, request, refused);
        // Taken before the events are read, so that nothing falls between this answer and the next one.
        var state = streams.State;
        if (state is null || answers.Values.Any(answer => answer.Answer is ScopeAnswer.Unknown))
            throw new PortaqorException(ErrorCode.Unavailable, "Not every rule could be checked.") { RetryAfter = TimeSpan.FromSeconds(5) };

        var position = state.Position;
        IReadOnlyList<StoredEvent>? events = [];
        if (after is not null)
        {
            var contact = answers.GetValueOrDefault(Question.AboutContact);
            // The list below has the newest state of the shown jobs, so their events are not needed.
            string[] topics = [.. questions.TopicsOf(answers.Keys.Where(question => question.Scope?.Shown is null)).Select(topic => topic.Grant(call.Site, answers[topic.Question], contact))
                .Where(answer => answer.Answer is ScopeAnswer.Allowed).SelectMany(answer => answer.Addresses)];
            events = EventPosition.TryRead(after, state.Mark, out var from)
                ? await store.ReadMissedAsync(topics, [], from.Value, position, call.Originator.ContactId, contact.Roles ?? [], request.Notices, cancellationToken)
                : null;
            // Another instance can be some moments ahead.
            if (events is not null && from > position) position = from.Value;
        }

        string[] shown = [.. answers.Where(answer => answer is { Key.Scope.Shown: not null, Value.Answer: ScopeAnswer.Allowed }).SelectMany(answer => answer.Value.Addresses)];
        var lists = shown.Length > 0 ? await shownJobs.ListAsync(shown, cancellationToken) : null;
        events = await store.ForDeliveryAsync(events, cancellationToken);
        // Waiting for replay capacity and reading the events can outlast the grant. Leave the position unchanged for a fresh poll.
        if (caller.ExpiresAt is { } expiry && time.GetUtcNow() >= expiry)
            throw new PortaqorException(ErrorCode.SignIn, "The sign-in expired during the poll.");
        if (time.GetElapsedTime(askedAt) >= LiveStreams.MostAge)
            throw new PortaqorException(ErrorCode.Unavailable, "The access check expired during the poll.") { RetryAfter = TimeSpan.FromSeconds(1) };
        if (http.Features.Get<AnswerBody>()?.TryKeep(SizeOf(events)) == false) events = null;

        http.Response.ContentType = "application/json";
        await using var json = new Utf8JsonWriter(http.Response.BodyWriter);
        json.WriteStartObject();
        json.WriteStartArray("events");
        foreach (var stored in events ?? [])
        {
            if (Frame.Of(stored, state.Mark, logger, redactor) is not { } frame) continue;
            json.WriteStartObject();
            json.WriteString("id", frame.Id);
            json.WriteString("event", frame.Name);
            json.WritePropertyName("data");
            json.WriteRawValue(frame.Data, skipInputValidation: true);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteString("position", position.ToText(state.Mark));
        json.WriteString("reset", events is null ? "position" : state.IsDelayed ? "delayed" : null);
        json.WriteStartArray("refused");
        foreach (var place in refused) json.WriteNumberValue(place);
        json.WriteEndArray();
        // The polling client stays awake while hidden only when it can renew a lease in that state.
        if (call.Originator.ContactId is not null && answers.Any(answer => answer is
            { Key.Scope: { Presence: not Definitions.PresenceMode.Off } scope, Value.Answer: ScopeAnswer.Allowed }
            && scope.HiddenPollLifetime > TimeSpan.Zero))
            json.WriteBoolean("present", true);
        if (mark == "2" && call.Originator.ContactId is not null &&
            (page is not null || answers.Any(answer => answer is { Key.Scope: { } scope, Value.Answer: ScopeAnswer.Allowed }
                && scope.HiddenPollLifetime > TimeSpan.Zero && (scope.NeedsContinuity || scope.HiddenPollLifetime < TimeSpan.FromSeconds(90)))))
            json.WriteBoolean("shortLease", true);
        if (page is not null && call.Originator.ContactId is not null) json.WriteString("page", page.Value);
        if (lists is not null)
        {
            json.WritePropertyName("shown");
            Frame.WriteLists(json, shown, lists);
        }

        json.WriteEndObject();

        string? Parameter(string name) => type?.Parameters.FirstOrDefault(parameter => parameter.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value.Value;
    }

    /// <summary>About what the events hold in memory: their content and the few other fields of each.</summary>
    private static long SizeOf(IReadOnlyList<StoredEvent>? events) => events?.Sum(stored => 200L + (stored.Payload?.Length ?? 0)) ?? 0;

    /// <summary>What is asked for a request, each question once. A contact always gets the messages to itself.</summary>
    private static IEnumerable<Question> QuestionsOf(CallState call, Question?[] asked)
    {
        var questions = asked.OfType<Question>();
        return (call.Originator.Kind is OriginatorKind.Contact ? questions.Append(Question.AboutContact) : questions).SelectMany(question => question.WithShownJobs()).Distinct();
    }

    /// <summary>The refused places. Missing and forbidden look the same. A contact that was deactivated is refused as a whole.</summary>
    private static List<int> Refused(Question?[] asked, IReadOnlyDictionary<Question, TopicAnswer> answers)
    {
        if (answers.TryGetValue(Question.AboutContact, out var contact) && contact.Answer is ScopeAnswer.Refused)
            throw new PortaqorException(ErrorCode.Denied, "The contact is not active.");
        return [.. asked.Index().Where(place => place.Item is not { } question || answers[question].Answer is ScopeAnswer.Refused).Select(place => place.Index)];
    }

    /// <summary>
    /// One line and a count for each request with refusals, so that somebody who tries keys or job IDs is seen. No key or ID, and only names
    /// that are registered. The log scope of the call names the site and who asked.
    /// </summary>
    private void ReportRefused(CallState call, FollowRequest request, List<int> refused)
    {
        if (refused.Count == 0) return;
        var jobs = request.Jobs?.Count ?? 0;
        // The places are those of the request: jobs first, then scopes.
        var names = refused.Where(place => place >= jobs).Select(place => request.Scopes![place - jobs].Name)
            .Select(name => registrations.Scopes.ContainsKey(name) ? name : "unknown").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var tags = LiveMetrics.TagsOf(call.Site);
        LiveMetrics.Refused.Add(refused.Count, tags);
        EchoLog.Refused(logger, refused.Count, refused.Count(place => place < jobs), string.Join(", ", names));
    }

    /// <summary>Everybody who does not ask for JSON alone gets the stream.</summary>
    private static bool WantsJson(HttpRequest request) =>
        request.GetTypedHeaders().Accept is { Count: > 0 } accept && accept.All(type => type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase));
}
