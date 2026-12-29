using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Portaqor.Definitions;

namespace Portaqor;

/// <summary>How a calling system proves itself. Secrets are read from <c>Portaqor:Callers:{name}</c>.</summary>
public sealed class CallerSignIn
{
    private CallerSignIn(CallerSignInKind kind, string? header = null, Func<IHeaderDictionary, SignatureParts?>? read = null)
    {
        Kind = kind;
        Header = header;
        ReadSignature = read;
    }

    internal CallerSignInKind Kind { get; }

    /// <summary>Only for <see cref="CallerSignInKind.ApiKey"/>.</summary>
    internal string? Header { get; }

    /// <summary>Only for <see cref="CallerSignInKind.HmacSha256"/>. Consumer code: an exception refuses the call.</summary>
    internal Func<IHeaderDictionary, SignatureParts?>? ReadSignature { get; }

    /// <summary>A fixed key in this header. Only its hash is configured. Whoever has the key can forge calls.</summary>
    public static CallerSignIn ApiKey(string header)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(header);
        return new(CallerSignInKind.ApiKey, header);
    }

    /// <summary>An OAuth access token from the configured issuer, for the configured audience and client.</summary>
    public static CallerSignIn OAuth() => new(CallerSignInKind.OAuth);

    /// <summary>The Standard Webhooks format. The event ID is the <c>webhook-id</c> header.</summary>
    public static CallerSignIn StandardWebhooks() => new(CallerSignInKind.StandardWebhooks);

    /// <summary>
    /// A provider's own HMAC-SHA256 signature. The function only finds the parts in the headers; Portaqor computes and compares.
    /// It returns null when a header is missing or malformed, which refuses the call.
    /// </summary>
    public static CallerSignIn HmacSha256(Func<IHeaderDictionary, SignatureParts?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        return new(CallerSignInKind.HmacSha256, read: read);
    }
}

/// <summary>Parts of a provider's signature.</summary>
/// <param name="Signature">The signature as bytes, decoded from hex or Base64.</param>
/// <param name="SignedPrefix">Text the provider signs in front of the body, such as <c>"{timestamp}."</c>. Often empty.</param>
/// <param name="SignedAt">
/// Time inside the signed text. Calls older than five minutes are then refused. Null when the provider signs no time.
/// </param>
public sealed record SignatureParts(ReadOnlyMemory<byte> Signature, string SignedPrefix = "", DateTimeOffset? SignedAt = null);

/// <summary>
/// A trusted Dataverse plug-in supplies the organization and initiating system user from its execution context.
/// The application must authorize the work for this user. The event runs as its registered system caller.
/// </summary>
public interface IDataversePluginEvent
{
    /// <summary>The organization in which the step ran.</summary>
    Guid OrganizationId { get; }

    /// <summary>The system user who started the pipeline, independent of the step's run-as user.</summary>
    Guid InitiatingUserId { get; }

    /// <summary>A stable ID for one request. Reuse it for retries by this user.</summary>
    Guid RequestId { get; }
}

/// <summary>A registered calling system. Keep it in a variable to register several events.</summary>
public sealed class CallerBuilder
{
    private readonly CallerDraft _draft;

    internal CallerBuilder(CallerDraft draft) => _draft = draft;

    /// <summary>
    /// The sites its events concern, all in one environment. Required when there are several environments; otherwise every site.
    /// An event is handled once, belongs to the first site and announces changes to all of them.
    /// </summary>
    public CallerBuilder OnSites(params string[] sites)
    {
        _draft.Once(nameof(OnSites)).Sites = sites;
        return this;
    }

    /// <summary>
    /// An event, received with <c>POST /v1/hooks/{caller}/{event}</c>. Only the properties of <typeparamref name="TEvent"/>
    /// are kept from the body.
    /// </summary>
    public EventBuilder<TEvent> Event<TEvent>(string name) where TEvent : class
    {
        var draft = new EventDraft(_draft, name, typeof(TEvent));
        _draft.Events.Add(draft);
        return new(draft);
    }

    /// <summary>
    /// Accepts a typed request from a trusted plug-in using a dedicated API key or application token.
    /// Checks the organization against Dataverse and deduplicates per initiating user and request.
    /// Keep the caller credential in the plug-in. Anyone holding it can assert a user.
    /// </summary>
    public EventBuilder<TEvent> DataversePlugin<TEvent>(string name) where TEvent : class, IDataversePluginEvent
    {
        var draft = new EventDraft(_draft, name, typeof(TEvent)) { IsDataverse = true, IsPlugin = true };
        _draft.Events.Add(draft);
        return new(draft);
    }

    /// <summary>
    /// A webhook for one unbound Dataverse action or custom API. Only declared input parameters reach the handler.
    /// Match the parameter names exactly with JSON property names. Portaqor builds the event ID from the execution context.
    /// </summary>
    /// <param name="name">Last part of the address.</param>
    /// <param name="message">Exact Dataverse message name, such as <c>smp_RequestReview</c>.</param>
    /// <param name="ignoreOwnChanges">Skips actions called directly by Portaqor.</param>
    public EventBuilder<TEvent> DataverseAction<TEvent>(string name, string message, bool ignoreOwnChanges = true) where TEvent : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        var draft = new EventDraft(_draft, name, typeof(TEvent)) { IsDataverse = true, ActionMessage = message, IgnoresOwnChanges = ignoreOwnChanges };
        _draft.Events.Add(draft);
        return new(draft);
    }

    /// <summary>
    /// An event sent by a webhook registered in Dataverse. Portaqor builds the event ID itself. Read the row again in the
    /// handler, because events can be late or out of order.
    /// </summary>
    /// <param name="name">Last part of the address.</param>
    /// <param name="ignoreOwnChanges">Skips changes made directly by Portaqor, so that a handler does not trigger itself.</param>
    public EventBuilder<DataverseChange> DataverseEvent(string name, bool ignoreOwnChanges = true) =>
        RowEvent(name, null, ignoreOwnChanges);

    /// <summary>A Dataverse webhook limited to changes of a single table, checked before the event is stored.</summary>
    public EventBuilder<DataverseChange> DataverseTableEvent(string name, string table, bool ignoreOwnChanges = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        return RowEvent(name, table, ignoreOwnChanges);
    }

    private EventBuilder<DataverseChange> RowEvent(string name, string? table, bool ignoreOwnChanges)
    {
        var draft = new EventDraft(_draft, name, typeof(DataverseChange)) { IsDataverse = true, Table = table, IgnoresOwnChanges = ignoreOwnChanges };
        _draft.Events.Add(draft);
        return new(draft);
    }
}

/// <summary>A change reported by a Dataverse webhook. It holds no column values.</summary>
/// <param name="Message">Dataverse message, such as <c>Create</c>, <c>Update</c> or <c>Delete</c>.</param>
/// <param name="Row">The changed row.</param>
/// <param name="Columns">Columns in the change. Empty when Dataverse removed them because the content was too large.</param>
/// <param name="OccurredAt">When Dataverse ran the step.</param>
public sealed record DataverseChange(string Message, RowReference Row, IReadOnlyList<string> Columns, DateTimeOffset OccurredAt);

/// <summary>
/// An incoming event. It is stored, acknowledged and then handled as a job. End with <c>Handle</c> or <c>Starts</c>. An event ID
/// is required, except for Standard Webhooks and Dataverse webhooks.
/// </summary>
public sealed class EventBuilder<TEvent> where TEvent : class
{
    private readonly EventDraft _draft;

    internal EventBuilder(EventDraft draft) => _draft = draft;

    /// <summary>The field that holds the event ID. A second event with the same ID is ignored for <c>Retention:EventKeys</c>, 30 days by default.</summary>
    public EventBuilder<TEvent> EventId(Func<TEvent, string?> field)
    {
        ArgumentNullException.ThrowIfNull(field);
        _draft.Once(nameof(EventId)).IdField = body => field((TEvent)body);
        return this;
    }

    /// <summary>The header that holds the event ID. The ID is stored with the job. Use a dedicated header without credentials.</summary>
    public EventBuilder<TEvent> EventIdHeader(string header)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(header);
        _draft.Once(nameof(EventIdHeader)).IdHeader = header;
        return this;
    }

    /// <summary>After authentication, limit the body of this event to 1 to 102400 KB. The caller limit still applies while reading.</summary>
    public EventBuilder<TEvent> MaxBodyKb(int bodyKb)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bodyKb, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bodyKb, 102400);
        _draft.Once(nameof(MaxBodyKb)).BodyKb = bodyKb;
        return this;
    }

    /// <summary>Limit validation information returned to this sender and failure information stored by its event worker.</summary>
    public EventBuilder<TEvent> FailureDisclosure(FailureDisclosure value)
    {
        if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
        _draft.Once(nameof(FailureDisclosure)).FailureDisclosure = value;
        return this;
    }

    /// <summary>Attempts before the event fails. Default 5.</summary>
    public EventBuilder<TEvent> Attempts(int count)
    {
        _draft.Once(nameof(Attempts)).Attempts = count;
        return this;
    }

    /// <summary>How long one attempt may run. Default one hour.</summary>
    public EventBuilder<TEvent> TimeLimit(TimeSpan limit)
    {
        _draft.Once(nameof(TimeLimit)).TimeLimit = limit;
        return this;
    }

    /// <summary>Fields that may appear in detailed logs.</summary>
    public EventBuilder<TEvent> Logs(Func<TEvent, object?> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        _draft.Once(nameof(Logs)).Logs = body => fields((TEvent)body);
        return this;
    }

    /// <summary>Queues the named job with this event as input, in a saved step. The job checks the incoming caller's access.</summary>
    public void Starts(string job) => Starts(job, static input => input);

    /// <summary>
    /// Maps the event to the named job's input and queues it in a saved step. Keep the mapping free of side effects.
    /// The worker validates the mapped input and checks the caller against the job's start rule.
    /// </summary>
    public void Starts<TInput>(string job, Func<TEvent, TInput> map) where TInput : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(job);
        ArgumentNullException.ThrowIfNull(map);
        _draft.Once(nameof(Starts)).Starts = (job, typeof(TInput), async (context, input, cancellationToken) =>
        {
            var delivery = (EventContext)context;
            await delivery.StepAsync("queue", (_, stop) => delivery.Jobs.StartAsync(job, map((TEvent)input), stop), cancellationToken);
            return None.Value;
        });
    }

    /// <summary>The code to run.</summary>
    public void Handle(Func<EventContext, TEvent, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _draft.Once(nameof(Handle)).Handler = async (context, input, cancellationToken) =>
        {
            await handler((EventContext)context, (TEvent)input, cancellationToken);
            return None.Value;
        };
    }

    /// <summary>A class to run, created by dependency injection for each attempt.</summary>
    public void Handle<THandler>() where THandler : class, IHandler<EventContext, TEvent>
    {
        _draft.Caller.Owner.Services.TryAddTransient<THandler>();
        _draft.Once(nameof(Handle)).Handler = static async (context, input, cancellationToken) =>
        {
            await context.Call.Services.GetRequiredService<THandler>().HandleAsync((EventContext)context, (TEvent)input, cancellationToken);
            return None.Value;
        };
    }
}

/// <summary>A catch-up job. <see cref="Reads"/>, <see cref="Every"/> and <c>Handle</c> are required.</summary>
public sealed class CatchUpBuilder
{
    private readonly CatchUpDraft _draft;

    internal CatchUpBuilder(CatchUpDraft draft) => _draft = draft;

    /// <summary>Columns to read.</summary>
    public CatchUpBuilder Reads(params string[] columns)
    {
        _draft.Reads.AddRange(columns);
        return this;
    }

    /// <summary>When it runs: a five-field cron expression and an IANA time zone.</summary>
    public CatchUpBuilder Every(string cron, string timeZone = "UTC")
    {
        _draft.Once(nameof(Every)).Cron = cron;
        _draft.TimeZone = timeZone;
        return this;
    }

    /// <inheritdoc cref="ScheduleBuilder.OnSites"/>
    public CatchUpBuilder OnSites(params string[] sites)
    {
        _draft.Once(nameof(OnSites)).Sites = sites;
        return this;
    }

    /// <summary>
    /// The code to run for each page of changes. The position is saved when it returns, so a page can arrive again after a
    /// failure. Step names count for each page.
    /// </summary>
    public void Handle(Func<WorkContext, ChangeSet, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _draft.Once(nameof(Handle)).Handler = async (context, input, cancellationToken) =>
        {
            await handler((WorkContext)context, (ChangeSet)input, cancellationToken);
            return None.Value;
        };
    }

    /// <summary>A class to run, created by dependency injection for each attempt.</summary>
    public void Handle<THandler>() where THandler : class, IHandler<WorkContext, ChangeSet>
    {
        _draft.Owner.Services.TryAddTransient<THandler>();
        _draft.Once(nameof(Handle)).Handler = static async (context, input, cancellationToken) =>
        {
            await context.Call.Services.GetRequiredService<THandler>().HandleAsync((WorkContext)context, (ChangeSet)input, cancellationToken);
            return None.Value;
        };
    }
}

/// <summary>One page of changes.</summary>
/// <param name="Changed">Created and updated rows, without telling which.</param>
/// <param name="Deleted">Deleted rows. Always empty in a full read.</param>
/// <param name="FullRead">
/// True on the first run and after the stored position expired. Every row then arrives as changed, and the consumer finds
/// deletions by what is missing.
/// </param>
/// <param name="IsLast">True for the last page of this run.</param>
public sealed record ChangeSet(IReadOnlyList<Row> Changed, IReadOnlyList<Guid> Deleted, bool FullRead, bool IsLast);

/// <summary>What an outside service does with certain requests.</summary>
public sealed class ServiceBuilder
{
    private readonly PortaqorBuilder _owner;
    private readonly string _name;

    internal ServiceBuilder(PortaqorBuilder owner, string name) => (_owner, _name) = (owner, name);

    /// <summary>
    /// Paths that take a question by POST and change nothing. Such a request counts as a read, like GET: a read-only operation can send it, and
    /// Portaqor can repeat it. Never name a path that changes, sends or books something, or that accepts a value only once.
    /// </summary>
    /// <param name="paths">
    /// Relative to the registered address, such as <c>versions</c>. A request must have exactly this path, in the same case and with the same query
    /// string if there is one. There are no patterns.
    /// </param>
    public ServiceBuilder Asks(params string[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _owner.Questions.Add((_name, paths));
        return this;
    }

    /// <summary>
    /// Paths where every request changes something, also GET and HEAD, as some old services do. Such a request counts as a write, like POST: it is
    /// sent once unless it has an <c>Idempotency-Key</c>, and a read-only operation cannot send it.
    /// </summary>
    /// <param name="paths">
    /// Relative to the registered address, such as <c>start-copy</c>, without a query string. It counts with every query string, in any case and
    /// with or without a slash at the end.
    /// </param>
    /// <seealso cref="ServiceRequests.HasEffect"/>
    public ServiceBuilder Changes(params string[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _owner.ChangingPaths.Add((_name, paths));
        return this;
    }
}

/// <summary>What Portaqor cannot see in a request to a service.</summary>
public static class ServiceRequests
{
    private static readonly HttpRequestOptionsKey<bool> Effect = new("Portaqor.HasEffect");

    /// <summary>
    /// This request changes something at the service, although it is GET or HEAD. It then counts as a write, like POST: it is sent once unless it
    /// has an <c>Idempotency-Key</c>, a lost answer ends in <see cref="ErrorCode.OutcomeUnknown"/>, and a read-only operation cannot send it.
    /// </summary>
    /// <returns>The same request.</returns>
    /// <seealso cref="ServiceBuilder.Changes"/>
    public static HttpRequestMessage HasEffect(this HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Options.Set(Effect, true);
        return request;
    }

    internal static bool IsMarked(HttpRequestMessage request) => request.Options.TryGetValue(Effect, out var marked) && marked;
}

/// <summary>How Portaqor signs in to an outside service. Secrets are read from <c>Portaqor:Services:{name}</c>.</summary>
public sealed class ServiceSignIn
{
    private ServiceSignIn(
        ServiceSignInKind kind, string? header = null, Action<IServiceCollection>? register = null, Func<IServiceProvider, DelegatingHandler>? create = null)
    {
        Kind = kind;
        Header = header;
        Register = register;
        CreateHandler = create;
    }

    internal ServiceSignInKind Kind { get; }

    /// <summary>Only for <see cref="ServiceSignInKind.ApiKey"/>.</summary>
    internal string? Header { get; }

    internal Action<IServiceCollection>? Register { get; }

    /// <summary>Only for <see cref="ServiceSignInKind.Handler"/>. Each call makes a new one, because a handler belongs to one chain.</summary>
    internal Func<IServiceProvider, DelegatingHandler>? CreateHandler { get; }

    /// <summary>A key in this header.</summary>
    public static ServiceSignIn ApiKey(string header)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(header);
        return new(ServiceSignInKind.ApiKey, header);
    }

    /// <summary>OAuth client credentials with the configured secret or certificate.</summary>
    public static ServiceSignIn ClientCredentials() => new(ServiceSignInKind.ClientCredentials);

    /// <summary>The managed identity of the host, for the configured scope.</summary>
    public static ServiceSignIn ManagedIdentity() => new(ServiceSignInKind.ManagedIdentity);

    /// <summary>The consumer's own code, a standard .NET message handler created by dependency injection.</summary>
    public static ServiceSignIn Handler<THandler>() where THandler : DelegatingHandler => new(
        ServiceSignInKind.Handler,
        register: static services => services.TryAddTransient<THandler>(),
        create: static services => services.GetRequiredService<THandler>());

    /// <summary>The service needs no sign-in.</summary>
    public static ServiceSignIn None() => new(ServiceSignInKind.None);

    /// <summary>
    /// The setting <c>Portaqor:Services:{name}:SignIn</c> says how: <c>ManagedIdentity</c>, <c>ClientCredentials</c>, <c>ApiKey</c> or <c>None</c>. So one
    /// build can use a managed identity in the cloud and a secret or a key elsewhere. The start checks the other settings of the chosen type.
    /// </summary>
    /// <param name="keyHeader">The header for <c>ApiKey</c>. The setting <c>KeyHeader</c> wins over it.</param>
    public static ServiceSignIn FromSettings(string? keyHeader = null) => new(ServiceSignInKind.Settings, keyHeader);

    /// <summary>Only these choices of <c>SignIn</c> are allowed. For an API key the settings must also name the header.</summary>
    public static ServiceSignIn FromSettings(ConfiguredSignIn allowed, params ConfiguredSignIn[] also)
    {
        ArgumentNullException.ThrowIfNull(also);
        if (!Enum.IsDefined(allowed) || also.Any(choice => !Enum.IsDefined(choice))) throw new ArgumentOutOfRangeException(nameof(allowed));
        return new ServiceSignIn(ServiceSignInKind.Settings) { Allowed = [allowed, .. also] };
    }

    internal ConfiguredSignIn[]? Allowed { get; private init; }

    /// <summary>What the settings chose, in place of <see cref="FromSettings(string)"/>.</summary>
    internal ServiceSignIn Choose(ConfiguredSignIn chosen, string? header) => chosen switch
    {
        ConfiguredSignIn.ApiKey => new(ServiceSignInKind.ApiKey, header ?? Header),
        ConfiguredSignIn.ClientCredentials => ClientCredentials(),
        ConfiguredSignIn.ManagedIdentity => ManagedIdentity(),
        _ => None(),
    };
}

internal enum CallerSignInKind
{
    ApiKey,
    OAuth,
    StandardWebhooks,
    HmacSha256,
}

internal enum ServiceSignInKind
{
    ApiKey,
    ClientCredentials,
    ManagedIdentity,
    Handler,
    None,

    /// <summary>Only in a registration. The definition has the one that the settings chose.</summary>
    Settings,
}

/// <summary>The values of the setting <c>SignIn</c>.</summary>
public enum ConfiguredSignIn
{
    /// <summary>A managed identity of the host.</summary>
    ManagedIdentity,
    /// <summary>OAuth client credentials with a secret or certificate.</summary>
    ClientCredentials,
    /// <summary>A key in a request header.</summary>
    ApiKey,
    /// <summary>Unauthenticated requests.</summary>
    None,
}

/// <summary>Limits of one outside service. What is null has the usual default. A setting of the same name wins over the value here.</summary>
public sealed record ServiceLimits
{
    /// <summary>For each attempt, from one second to ten minutes. Default 30 seconds.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Simultaneous calls of one instance, from 1 to 1000. Default 16.</summary>
    public int? MaxParallel { get; init; }

    /// <summary>Largest answer, from 1 to 1024 MB. Default 10.</summary>
    public int? MaxResponseMb { get; init; }

    /// <summary>Extra transport attempts for repeatable requests, from 0 to 5. Default 2. Zero disables these retries.</summary>
    public int? MaxRetries { get; init; }

    /// <summary>After a 401 with a built-in bearer token, refresh it and repeat once if possible. Default true.</summary>
    public bool? RefreshOnUnauthorized { get; init; }

    /// <summary>Log the method, status and time of each call. Defaults to true. Warnings and health counters remain active.</summary>
    public bool? LogCalls { get; init; }

    /// <summary>Time for the built-in provider to obtain a token, one second to ten minutes. Default ten seconds.</summary>
    public TimeSpan? TokenTimeout { get; init; }

    /// <summary>Shorten the reuse of built-in tokens, from zero to one day. Zero shares only requests already in progress.</summary>
    public TimeSpan? TokenReuse { get; init; }
}
