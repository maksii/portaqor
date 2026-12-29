using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <inheritdoc cref="IEventPublisher"/>
internal sealed class EventPublisher(Registrations registrations) : IEventPublisher
{
    /// <summary>
    /// For the content of a message and the value of an entry. Every instance reads every event, and a page that reads slowly holds up to 256 of
    /// them, so an event is no way to send documents.
    /// </summary>
    public const int MostBytes = 65_536;

    private const string Insert = """
        INSERT INTO portaqor.event (environment, site, topic, kind, subject, contact_id, payload, message_id, sender_site, message_sender, expires_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, now() + $11::interval)
        """;

    public void Add(UnitOfWork work, PageEvent pageEvent)
    {
        // The kind travels with the event. Even a later deployment enabling replay must not disclose a live-only send.
        var kind = KindOf(pageEvent.Kind);
        if (pageEvent.Kind is PageEventKind.Message or PageEventKind.Others or PageEventKind.Self or PageEventKind.Audience
            && registrations.Messages.GetValueOrDefault(pageEvent.Subject) is { Replay: false }) kind = "live-" + kind;
        work.Add(WorkPhase.Write, Insert,
        [
            Parameters.Text(pageEvent.Site.Environment.Name),
            Parameters.Text(pageEvent.Site.Name),
            Parameters.Text(pageEvent.Topic),
            Parameters.Text(kind),
            Parameters.Text(pageEvent.Subject),
            Parameters.Id(pageEvent.ContactId),
            Parameters.Json(pageEvent.Payload is null ? null : Limited(pageEvent.Payload, pageEvent.Subject)),
            Parameters.Id(pageEvent.Stamp?.Id), Parameters.Text(pageEvent.Stamp?.Origin), Parameters.Text(pageEvent.Stamp?.Sender),
            Parameters.Lifetime(pageEvent.Stamp?.Lifetime),
        ]);
        work.Ring(Hints.Event);
    }

    public static byte[] Limited(byte[] json, string name) => json.Length <= MostBytes ? json
        : throw new InvalidOperationException($"The content of '{name}' has {json.Length} bytes. At most {MostBytes} are possible; send an ID and let the page read the rest.");

    internal static string KindOf(PageEventKind kind) => kind switch
    {
        PageEventKind.Changed => EventKinds.Changed,
        PageEventKind.State => EventKinds.State,
        PageEventKind.Message => EventKinds.Message,
        PageEventKind.Others => EventKinds.Others,
        PageEventKind.Self => EventKinds.Self,
        PageEventKind.Audience => EventKinds.Audience,
        PageEventKind.Notice => EventKinds.Notice,
        // Their events need the version of the job, so the statements that change a job write them.
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The statements for jobs write their own events."),
    };
}

/// <summary>The kinds in the table <c>event</c>. Others and Self are delivered as message after filtering by sender.</summary>
internal static class EventKinds
{
    public const string Job = "job";
    public const string Changed = "changed";
    public const string State = "state";
    public const string PrivateState = "private-state";
    public const string Message = "message";
    public const string Others = "others";
    public const string Self = "self";
    public const string Audience = "audience";
    public const string Notice = "notice";

    /// <summary>Written only by the trigger <c>job_shown</c>.</summary>
    public const string Shown = "shown";

    /// <summary>Written only by the statements that change the leases of a scope that announces them.</summary>
    public const string Presence = "presence";
}
