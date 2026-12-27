using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Pipeline;
using Portaqor.Threshold;

namespace Portaqor.Echo;

/// <summary>Settlements refer to the current attempt, never just the message or the browser.</summary>
internal sealed record NoticeRequest(
    NoticeFilter[]? Subscriptions = null, Guid[]? Acknowledge = null, Guid[]? Release = null, Guid[]? Renew = null)
{
    public void Validate()
    {
        if (Subscriptions is { Length: > 50 })
            throw PortaqorException.InvalidField("subscriptions", "Subscribe to at most 50 notifications per request.");
        if (Subscriptions?.Any(filter => filter?.Type is null) == true)
            throw PortaqorException.InvalidField("subscriptions", "Name a type for every subscription.");
        if ((Acknowledge?.Length ?? 0) + (Release?.Length ?? 0) + (Renew?.Length ?? 0) > 50)
            throw PortaqorException.InvalidField("acknowledge", "Settle at most 50 leases per request.");
        if (Acknowledge is null && Release is null && Renew is null) return;

        var seen = new HashSet<Guid>();
        Check(Acknowledge, "acknowledge");
        Check(Release, "release");
        Check(Renew, "renew");

        void Check(Guid[]? ids, string field)
        {
            foreach (var id in ids ?? [])
                if (id == Guid.Empty || !seen.Add(id))
                    throw PortaqorException.InvalidField(field, "Specify a nonempty lease once per request.");
        }
    }
}

/// <summary>
/// A stream carries a wake-up only. A focused tab asks separately for the messages it can handle.
/// Every claim checks the current registration, site, contact and scopes before the database arbitrates delivery.
/// </summary>
internal sealed class NotificationsEndpoint(
    IPageEdge edge, TopicQuestions questions, Registrations registrations, NotificationStore store, TimeProvider time) : IEndpointModule
{
    private static readonly InputContract Input = new(typeof(NoticeRequest));
    private static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(10);

    public void Map(IEndpointRouteBuilder endpoints)
    {
        var route = new PageRoute(CallKind.Stream, "notifications");
        endpoints.MapPost("/v1/{site}/notifications", http => edge.RunAsync(http, route, AnswerAsync));
    }

    private async Task AnswerAsync(PageCaller caller, CancellationToken cancellationToken)
    {
        var call = caller.Call;
        if (call.Originator is not { Kind: OriginatorKind.Contact, ContactId: { } id })
            throw new PortaqorException(ErrorCode.Denied, "Only signed-in contacts can claim notifications.");
        var request = (NoticeRequest)await caller.ReadAsync(Input, cancellationToken);
        request.Validate();

        var filters = new Dictionary<NoticeFilter, Question>();
        foreach (var filter in request.Subscriptions ?? [])
            if (Eligible(call.Site, filter) is { } question) filters.TryAdd(filter, question);

        var started = time.GetTimestamp();
        var answers = await questions.AskAsync(call, [.. filters.Values.Append(Question.AboutContact).Distinct()], AskLimit, cancellationToken);
        var contact = answers.GetValueOrDefault(Question.AboutContact);
        if (contact.Answer == ScopeAnswer.Unknown)
            throw new PortaqorException(ErrorCode.Unavailable, "The contact could not be checked.") { RetryAfter = TimeSpan.FromSeconds(5) };
        if (contact.Answer != ScopeAnswer.Allowed)
            throw new PortaqorException(ErrorCode.Denied, "The contact is not active.");
        CheckAge();

        if (request.Acknowledge is { Length: > 0 } || request.Release is { Length: > 0 } || request.Renew is { Length: > 0 })
        {
            await store.SettleAsync(call.Site, id, request.Acknowledge ?? [], request.Release ?? [], request.Renew ?? [], cancellationToken);
            // Settlement can wait on another writer. Don't lease new work if this request can no longer return it.
            CheckAge();
        }

        // A temporarily unavailable scope must not block other components in the same tab.
        NoticeFilter[] allowed = [.. filters.Where(pair => answers.TryGetValue(pair.Value, out var answer) && answer.Answer == ScopeAnswer.Allowed)
            .Select(pair => pair.Key)];
        IReadOnlyList<ClaimedNotice> batch = allowed.Length == 0 ? []
            : await store.ClaimAsync(call.Site, id, contact.Roles ?? [], allowed, cancellationToken);
        CheckAge();
        await WriteAsync(caller.Http, batch, cancellationToken);

        void CheckAge()
        {
            if (caller.ExpiresAt is { } end && time.GetUtcNow() >= end)
                throw new PortaqorException(ErrorCode.SignIn, "The sign-in expired during the request.");
            if (time.GetElapsedTime(started) >= LiveStreams.MostAge)
                throw new PortaqorException(ErrorCode.Unavailable, "The access check expired.") { RetryAfter = TimeSpan.FromSeconds(1) };
        }
    }

    private Question? Eligible(SiteRuntime site, NoticeFilter filter)
    {
        if (!registrations.Messages.TryGetValue(filter.Type, out var message) || message.Delivery != LiveDelivery.OneActiveTab) return null;
        if (filter.Scope is null && filter.Key is null) return message.Scopes.Count == 0 ? Question.AboutContact : null;
        if (filter.Scope is null || filter.Key is null || !message.Scopes.Contains(filter.Scope) || !Names.IsScopeKey(filter.Key)
            || !registrations.Scopes.TryGetValue(filter.Scope, out var scope) || !scope.IsOn(site)) return null;
        var key = new ScopeKey(filter.Key);
        return scope.Accepts(key) ? Question.AboutScope(scope, key) : null;
    }

    private static async Task WriteAsync(HttpContext http, IReadOnlyList<ClaimedNotice> batch, CancellationToken cancellationToken)
    {
        if (http.Features.Get<AnswerBody>()?.TryKeep(batch.Sum(item => 256L + item.Payload.Length)) == false)
            throw new PortaqorException(ErrorCode.Unavailable, "No room for the notifications.") { RetryAfter = TimeSpan.FromSeconds(1) };
        http.Response.ContentType = "application/json";
        await using var json = new Utf8JsonWriter(http.Response.BodyWriter);
        json.WriteStartObject();
        json.WriteNumber("leaseSeconds", 30);
        json.WriteStartArray("notifications");
        foreach (var item in batch)
        {
            json.WriteStartObject();
            json.WriteString("deliveryId", item.DeliveryId);
            json.WriteString("lease", item.Lease);
            json.WriteString("type", item.Type);
            if (item.Scope is not null)
            {
                json.WriteString("scope", item.Scope);
                json.WriteString("key", item.Key);
            }

            json.WritePropertyName("data");
            json.WriteRawValue(item.Payload, skipInputValidation: true);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
        await json.FlushAsync(cancellationToken);
    }
}
