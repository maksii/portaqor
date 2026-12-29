using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <inheritdoc cref="ILive"/>
internal sealed class Live(CallState call, Registrations registrations, CallScopes scopes, IEventPublisher events)
    : MessageSender(call, registrations, scopes)
{
    /// <summary>Only a hint without data, and pages are checked when they receive it. So the key needs no question here.</summary>
    public override Task ChangedAsync(string scope, ScopeKey key, CancellationToken cancellationToken)
    {
        var definition = Scopes.Find(scope);
        CallScopes.CheckKey(definition, key);
        var sites = Scopes.Sites(definition);
        var shared = definition.SharedWith.Count > 0;
        return Call.SaveAsync("live update", Add, cancellationToken);

        void Add(UnitOfWork work)
        {
            foreach (var site in shared ? sites.Take(1) : sites)
                events.Add(work, new PageEvent(site, Topics.Scope(site, shared, scope, key), PageEventKind.Changed, scope, Call.Originator.ContactId, null));
        }
    }

    protected override Task AllowAsync(ScopeDefinition scope, ScopeKey key, CancellationToken cancellationToken) =>
        Scopes.AllowAsync(scope, key, cancellationToken);

    protected override Task RemoveAsync(Guid messageId, CancellationToken cancellationToken) => Call.SaveAsync("message", work =>
    {
        // All destination copies, including wake-ups and (by cascade) receipts. A missing row reveals nothing to the caller.
        work.Add(WorkPhase.Write, """
            WITH removed AS (
                DELETE FROM portaqor.event
                 WHERE message_id = $1 AND environment = $2 AND sender_site = $3 AND message_sender = $4
            )
            DELETE FROM portaqor.notification
             WHERE message_id = $1 AND environment = $2 AND sender_site = $3 AND message_sender = $4
            """, [Parameters.Id(messageId), Parameters.Text(Call.Site.Environment.Name), Parameters.Text(Call.Site.Name), Parameters.Text(OriginatorText.Of(Call))]);
    }, cancellationToken);

    protected override Task DeliverAsync(Outgoing message, CancellationToken cancellationToken)
    {
        var scope = message.Scope;
        var shared = scope is { SharedWith.Count: > 0 } && message.Audience is null;
        IEnumerable<SiteRuntime> sites = scope is null ? Call.Sites : Scopes.Sites(scope);
        var kind = message.Route switch
        {
            MessageRoute.Others => PageEventKind.Others,
            MessageRoute.Self => PageEventKind.Self,
            MessageRoute.Audience => PageEventKind.Audience,
            _ => PageEventKind.Message,
        };

        // Explicit audiences stay site-local. Shared scopes otherwise reach all sites with one event or one inbox entry per site.
        if (shared)
            sites = message.Type.Delivery == LiveDelivery.AllTabs ? sites.Take(1)
                : scope!.Sites.Union(scope.SharedWith).Where(site => site.Environment == Call.Site.Environment);

        if (message.Type.Delivery == LiveDelivery.OneActiveTab)
            return NotifyAsync(sites, message, kind, cancellationToken);

        return Call.SaveAsync("message", Add, cancellationToken);

        void Add(UnitOfWork work)
        {
            foreach (var site in sites)
            {
                var topic = TopicOf(site, message, shared);
                events.Add(work, new PageEvent(site, topic, kind, message.Type.Name, message.ContactId ?? Call.Originator.ContactId, message.Content, message.Stamp));
            }
        }
    }

    private static string TopicOf(SiteRuntime site, Outgoing message, bool shared) =>
        message.Route switch
        {
            MessageRoute.Contact => Topics.Contact(site, message.ContactId!.Value),
            MessageRoute.Broadcast => message.Type.IncludeVisitors ? Topics.Broadcast(site) : Topics.Audience(site),
            MessageRoute.Audience => Topics.Audience(site, message.Scope?.Name, message.Key),
            _ => Topics.Scope(site, shared, message.Scope!.Name, message.Key),
        };

    /// <summary>The inbox entry and its wake-up commit together. Even an old stream can never receive the body directly.</summary>
    private Task NotifyAsync(IEnumerable<SiteRuntime> sites, Outgoing message, PageEventKind kind, CancellationToken cancellationToken)
    {
        var audience = message.Audience;
        var contacts = message.ContactId is { } direct ? new[] { direct }
            : kind == PageEventKind.Self ? [Call.Originator.ContactId!.Value] : audience?.Contacts.ToArray();
        var notice = new Notification(message.Type.Name, message.Payload, message.Scope?.Name, message.Scope is null ? null : message.Key.Value,
            audience?.Roles.ToArray(), contacts, kind == PageEventKind.Others ? Call.Originator.ContactId : null);
        var route = kind == PageEventKind.Message ? EventKinds.Notice : EventPublisher.KindOf(kind);
        var recipients = audience is null ? null : AudienceMessage.Write(audience, "{}"u8.ToArray());
        return Call.SaveAsync("message", Add, cancellationToken);

        void Add(UnitOfWork work)
        {
            foreach (var site in sites)
            {
                var topic = message.ContactId is { } id ? Topics.Contact(site, id) : Topics.Audience(site, notice.Scope, message.Key);
                NotificationStore.Add(work, site, Call.Originator, notice, message.Stamp);
                events.Add(work, new PageEvent(site, topic, PageEventKind.Notice, route, message.ContactId ?? Call.Originator.ContactId, recipients, message.Stamp));
            }
        }
    }
}
