using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <summary>Writes events for pages. Singleton, safe for concurrent use.</summary>
internal interface IEventPublisher
{
    /// <summary>
    /// Adds the event to a unit of work and rings after the commit. The statements for jobs of the job engine write their own events;
    /// their owners only call <see cref="UnitOfWork.Ring"/> with <see cref="Hints.Event"/>.
    /// </summary>
    void Add(UnitOfWork work, PageEvent pageEvent);
}

/// <summary>One event for pages.</summary>
/// <remarks>
/// <c>Site</c>: Where it happened.<br/>
/// <c>Topic</c>: From <see cref="Topics"/>.<br/>
/// <c>Subject</c>: Scope name, message type or state name.<br/>
/// <c>ContactId</c>: Whom it is about, for export and erasure.<br/>
/// <c>Payload</c>: UTF-8 JSON without U+0000, or null.
/// </remarks>
internal sealed record PageEvent(SiteRuntime Site, string Topic, PageEventKind Kind, string Subject, Guid? ContactId, byte[]? Payload, MessageStamp? Stamp = null);

internal enum PageEventKind
{
    Job,
    Changed,
    State,
    Message,
    Others,
    Self,
    Audience,
    Notice,
}

/// <summary>
/// Topics are made only here. Names and keys cannot contain "/", so no two different ones give the same text.
/// </summary>
internal static class Topics
{
    public static string Job(SiteRuntime site, Guid jobId) => $"{Of(site)}/job/{jobId:D}";

    public static string Broadcast(SiteRuntime site) => $"{Of(site)}/broadcast";

    /// <summary>A separate address so older instances never treat an audience message as an ordinary scope message.</summary>
    public static string Audience(SiteRuntime site, string? scope = null, ScopeKey key = default) =>
        scope is null ? $"{Of(site)}/audience" : $"{Of(site)}/audience/{scope}/{key.Value}";

    /// <summary>For messages to one contact.</summary>
    public static string Contact(SiteRuntime site, Guid contactId) => $"{Of(site)}/contact/{contactId:D}";

    /// <remarks><c>isShared</c>: The scope reaches other sites of the environment. All of them then use one topic, and each
    /// checks its own receivers.</remarks>
    public static string Scope(SiteRuntime site, bool isShared, string scope, ScopeKey key) =>
        isShared ? $"{site.Environment.Name}/*/scope/{scope}/{key.Value}" : $"{Of(site)}/scope/{scope}/{key.Value}";

    /// <summary>
    /// A shared scope counts each site by itself, so its pages also follow the address of their own site. The statements in <see cref="PresenceWriter"/>
    /// make the same text.
    /// </summary>
    public static string Presence(SiteRuntime site, string scope, ScopeKey key) => Scope(site, isShared: false, scope, key);

    /// <summary>
    /// For the jobs of one type that a scope shows. An address of its own, because not every follower of the scope sees them, and another one where pages learn who
    /// started a job: after a change of that setting nobody gets the old events.
    /// </summary>
    /// <param name="site">Of the job or of the follower.</param>
    /// <param name="scope">With <see cref="Definitions.ScopeDefinition.Shown"/>.</param>
    /// <param name="key">ID of the row.</param>
    public static string Shown(SiteRuntime site, Definitions.ScopeDefinition scope, ScopeKey key) =>
        $"{(scope.SharedWith.Count > 0 ? $"{site.Environment.Name}/*" : Of(site))}/{(scope.Shown!.WithStarter ? ShownWithStarter : ShownJobs)}/{scope.Name}/{key.Value}/{scope.Shown.Job}";

    public static bool IsShown(string topic) => topic.Split('/') is [_, _, ShownJobs or ShownWithStarter, ..];

    public const string ShownJobs = "shown";

    public const string ShownWithStarter = "shown-by";

    private static string Of(SiteRuntime site) => $"{site.Environment.Name}/{site.Name}";
}

/// <summary>Makes the live members of a context. Singleton. Both write through <see cref="CallState.SaveAsync"/>.</summary>
internal interface ILiveFactory
{
    ILive CreateLive(CallState call);

    ISharedState CreateState(CallState call);
}
