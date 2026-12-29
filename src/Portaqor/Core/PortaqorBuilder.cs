using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Portaqor.Definitions;
using Portaqor.Hosting;

namespace Portaqor;

/// <summary>A group of registrations, so a large consumer can keep each area in its own class.</summary>
public interface IPortaqorModule
{
    /// <summary>Registers this module's operations, jobs and other items.</summary>
    void Register(PortaqorBuilder p);
}

/// <summary>
/// Everything a consumer registers. What is not registered does not exist. Startup checks all registrations together and
/// lists every error. Evaluators, handlers and bot checks named here are created by dependency injection for each call and
/// need no registration of their own.
/// </summary>
public sealed class PortaqorBuilder
{
    internal PortaqorBuilder(IServiceCollection services) => Services = services;

    // What was registered, in order. RegistrationsBuilder judges it when the configuration is complete.
    internal List<CallDraft> Calls { get; } = [];

    internal List<ScopeDraft> Scopes { get; } = [];

    internal List<ScheduleDraft> Schedules { get; } = [];

    internal List<(string Name, TimeSpan Every, Func<IServiceProvider, CancellationToken, Task<bool>> Run)> RetentionTasks { get; } = [];

    internal List<CallerDraft> Callers { get; } = [];

    internal List<CatchUpDraft> CatchUps { get; } = [];

    internal List<MessageDraft> Messages { get; } = [];

    internal List<StateDraft> States { get; } = [];

    internal List<(string Name, ServiceSignIn SignIn, ServiceLimits? Limits)> OutsideServices { get; } = [];

    internal List<(string Service, string?[] Paths)> Questions { get; } = [];

    internal List<(string Service, string?[] Paths)> ChangingPaths { get; } = [];

    internal List<(string Type, Type Payload)> Webhooks { get; } = [];

    internal List<(string Name, int MaxLength, string? Pattern, bool MayContainIds)> InformationFields { get; } = [];

    internal List<StampDefinition> Stamps { get; } = [];

    internal List<(string[] Columns, ContactCardOptions Options)> ContactColumns { get; } = [];

    internal List<Func<DataverseTokenRequest, CancellationToken, Task<DataverseToken>>> TokenSources { get; } = [];

    internal TimeSpan? ResultLifetime { get; private set; }

    /// <summary>
    /// Limits how long a stored response may be replayed, independently of the time the request key prevents duplicate work.
    /// A registration can use a shorter period or discard the answer entirely.
    /// </summary>
    public PortaqorBuilder LimitResultRetention(TimeSpan maximum)
    {
        if (ResultLifetime is not null) throw new InvalidOperationException("LimitResultRetention was called twice for this host.");
        ResultLifetime = maximum;
        return this;
    }

    internal AuditLimits? Notes { get; private set; }

    /// <summary>
    /// Limits the optional lines supplied by handlers. Set maxNotes to zero to omit them. Audit records and redaction remain mandatory.
    /// Each limit can only tighten the default of 20 lines of 500 characters each.
    /// </summary>
    public PortaqorBuilder LimitAuditNotes(int maxNotes, int maxCharacters = 500)
    {
        if (Notes is not null) throw new InvalidOperationException("LimitAuditNotes was called twice for this host.");
        Notes = new AuditLimits(maxNotes, maxCharacters);
        return this;
    }

    internal bool DiscardsResults { get; set; }

    /// <summary>Set by the administration package. Its settings are then required.</summary>
    internal bool HasAdmin { get; set; }

    /// <summary>The host's services, for a module's own classes.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Registers a module.</summary>
    public PortaqorBuilder Add<TModule>() where TModule : IPortaqorModule, new()
    {
        new TModule().Register(this);
        return this;
    }

    /// <summary>
    /// Required, once. Supplies tokens for Dataverse, for example from a managed identity or a certificate. Portaqor caches
    /// each token until shortly before it expires.
    /// </summary>
    /// <remarks>A host with Azure.Identity can set <c>PortaqorAzureCredentials</c> to <c>true</c> in its project to pass credentials directly.</remarks>
    public PortaqorBuilder DataverseToken(
        Func<DataverseTokenRequest, CancellationToken, Task<DataverseToken>> getToken)
    {
        ArgumentNullException.ThrowIfNull(getToken);
        TokenSources.Add(getToken);
        return this;
    }

    /// <summary>
    /// Stores for no operation of this host what it answered, only that it succeeded. A single one can still say <c>KeepResult</c>. An operation that
    /// answers <see cref="None"/> is not affected, because there is nothing in its answer. See
    /// <see cref="OperationBuilder{TContext,TInput,TResult}.DiscardResult"/>. Jobs lose their data some time after they end, as with
    /// <see cref="JobBuilder{TContext,TInput,TResult}.DiscardData"/>, unless one says <c>KeepData</c>.
    /// </summary>
    public PortaqorBuilder DiscardResults()
    {
        DiscardsResults = true;
        return this;
    }

    /// <summary>
    /// Declares a field of additional information that pages may send with any call. A call with an undeclared, too long or
    /// badly formed field is refused as <c>invalid</c>.
    /// </summary>
    /// <param name="name">Field name, as handlers find it in <see cref="PortaqorContext.Information"/>.</param>
    /// <param name="maxLength">Longest accepted value.</param>
    /// <param name="pattern">
    /// Optional regular expression that the whole value must match. It runs without backtracking, so look-around and back references
    /// are not possible.
    /// </param>
    /// <param name="mayContainIds">
    /// Keeps GUIDs in the value. Without it each one becomes <c>{id}</c>, because an ID that arrives here was never checked.
    /// </param>
    public PortaqorBuilder AdditionalInformation(
        string name, int maxLength, [StringSyntax(StringSyntaxAttribute.Regex)] string? pattern = null, bool mayContainIds = false)
    {
        InformationFields.Add((name, maxLength, pattern, mayContainIds));
        return this;
    }

    /// <summary>
    /// Fills columns with the originator whenever Portaqor writes a row of this table, also through
    /// <see cref="PortaqorContext.AsApplication"/>. A contact lookup receives the contact, or stays empty when nobody is signed
    /// in. A text column receives the originator as text, such as <c>contact:{id}</c> or <c>system:erp</c>.
    /// </summary>
    /// <param name="table">Logical name of the table.</param>
    /// <param name="onCreate">Column filled when a row is created.</param>
    /// <param name="onUpdate">
    /// Column filled when a row is created or updated. Startup refuses a column that decides access.
    /// </param>
    public PortaqorBuilder StampOriginator(string table, string? onCreate = null, string? onUpdate = null)
    {
        Stamps.Add(new StampDefinition(table, onCreate, onUpdate));
        return this;
    }

    /// <summary>
    /// Lets handlers turn IDs of active contacts into names with <see cref="PortaqorContext.Contacts"/>. Portaqor reads these columns as the application,
    /// <b>without any permission check</b>, and keeps them in memory for at most five minutes.
    /// </summary>
    /// <param name="columns">Columns of the table <c>contact</c>, such as <c>fullname</c>. Name only what people see.</param>
    public PortaqorBuilder ContactCards(params string[] columns) => ContactCards(TimeSpan.FromMinutes(5), columns);

    /// <inheritdoc cref="ContactCards(string[])"/>
    /// <param name="maxAge">
    /// How long a change in Dataverse can go unnoticed, from one second to one hour. A change that Portaqor makes or hears of, for example with a
    /// Dataverse webhook, applies at once.
    /// </param>
    /// <param name="columns">Columns of the table <c>contact</c>, such as <c>fullname</c>. Name only what people see.</param>
    public PortaqorBuilder ContactCards(TimeSpan maxAge, params string[] columns) =>
        ContactCards(new ContactCardOptions { MaxAge = maxAge }, columns);

    /// <summary>Choose whether to include inactive contacts and set cache and request limits for the registered columns. Reads as the application without a permission check.</summary>
    public PortaqorBuilder ContactCards(ContactCardOptions options, params string[] columns)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(columns);
        ContactColumns.Add((columns, options));
        return this;
    }

    /// <summary>
    /// Registers an operation, called with <c>POST /v1/{site}/operations/{name}</c>. The result type
    /// <see cref="OutgoingFile"/> makes it return a file, and <see cref="None"/> an empty object.
    /// </summary>
    /// <remarks>
    /// Properties of <typeparamref name="TInput"/> are the accepted fields; an unknown field is refused. Validation
    /// attributes such as <c>[StringLength]</c> are checked before the rule.
    /// </remarks>
    public OperationStart<TInput, TResult> Operation<TInput, TResult>(string name) where TInput : class
    {
        var draft = new CallDraft(this, DraftKind.Operation, name) { InputType = typeof(TInput), ResultType = typeof(TResult) };
        Calls.Add(draft);
        return new(draft);
    }

    /// <summary>Registers a job type.</summary>
    /// <param name="name">Name used to start it.</param>
    /// <param name="version">
    /// Version of the input. Raise it when stored input can no longer be read, and add
    /// <see cref="JobBuilder{TContext,TInput,TResult}.FromVersion"/>.
    /// </param>
    public JobStart<TInput, TResult> Job<TInput, TResult>(string name, int version = 1) where TInput : class
    {
        var draft = new CallDraft(this, DraftKind.Job, name) { InputType = typeof(TInput), ResultType = typeof(TResult), Version = version };
        Calls.Add(draft);
        return new(draft);
    }

    /// <summary>Starts a job at the times of a five-field cron expression.</summary>
    /// <param name="name">Name shown to staff, and the name of the originator.</param>
    /// <param name="cron">Five-field cron expression.</param>
    /// <param name="timeZone">IANA time zone, such as <c>Europe/Kyiv</c>.</param>
    public ScheduleBuilder Schedule(string name, string cron, string timeZone)
    {
        var draft = new ScheduleDraft(name, cron, timeZone);
        Schedules.Add(draft);
        return new(draft);
    }

    /// <summary>
    /// Registers the notes of a table's rows as files: the operations <c>{name}.list</c>, <c>.upload</c>, <c>.download</c>,
    /// <c>.replace</c> and <c>.delete</c>, as far as <see cref="FilesBuilder.Can"/> allows them.
    /// </summary>
    public FilesBuilder Files(string name, string table)
    {
        var draft = new CallDraft(this, DraftKind.Files, name) { Table = table, Target = TargetKind.Record };
        Calls.Add(draft);
        return new(draft);
    }

    /// <summary>Registers something pages can follow in the live stream, such as one record.</summary>
    public ScopeBuilder Scope(string name)
    {
        var draft = new ScopeDraft(name);
        Scopes.Add(draft);
        return new(this, draft);
    }

    /// <summary>
    /// Registers a message type for pages. The properties of <typeparamref name="TMessage"/> are what the page receives.
    /// </summary>
    /// <param name="name">Type name in the stream.</param>
    /// <param name="scopes">
    /// Scopes it may be sent to. The scope's rule is checked for each receiver. Without a scope it can be sent to one
    /// contact or an audience of contacts and web roles.
    /// </param>
    public PortaqorBuilder Message<TMessage>(string name, params string[] scopes) where TMessage : class =>
        Message<TMessage>(name, LiveDelivery.AllTabs, scopes);

    /// <summary>Registers a message to contacts or audiences, optionally limited to authorized followers of a scope.</summary>
    /// <param name="name">Type name on the page.</param>
    /// <param name="delivery">Whether every authorized stream or one active tab per signed-in contact receives the message.</param>
    /// <param name="scopes">When specified, the message must be sent to one of these scopes.</param>
    public PortaqorBuilder Message<TMessage>(string name, LiveDelivery delivery, params string[] scopes) where TMessage : class
    {
        ArgumentNullException.ThrowIfNull(scopes);
        Messages.Add(new MessageDraft(name, typeof(TMessage), scopes, false, delivery));
        return this;
    }

    /// <summary>
    /// Registers a public message for every authorized stream on a site, including visitors following their own job.
    /// Only a trusted handler should call <see cref="ILive.BroadcastAsync{TMessage}(TMessage, CancellationToken)"/>.
    /// </summary>
    public PortaqorBuilder Broadcast<TMessage>(string name) where TMessage : class =>
        Broadcast<TMessage>(name, LiveDelivery.AllTabs);

    /// <summary>Registers a site-wide message. Only <see cref="LiveDelivery.AllTabs"/> includes visitor job streams.</summary>
    public PortaqorBuilder Broadcast<TMessage>(string name, LiveDelivery delivery) where TMessage : class
    {
        Messages.Add(new MessageDraft(name, typeof(TMessage), [], true, delivery) { IncludeVisitors = delivery == LiveDelivery.AllTabs });
        return this;
    }

    /// <summary>Registers a broadcast to every signed-in contact, optionally also to visitors following their own job.</summary>
    public PortaqorBuilder Broadcast<TMessage>(string name, bool includeVisitors) where TMessage : class
    {
        Messages.Add(new MessageDraft(name, typeof(TMessage), [], true, LiveDelivery.AllTabs) { IncludeVisitors = includeVisitors });
        return this;
    }

    /// <summary>
    /// Delivers the last message or broadcast only to active streams. Polls and reconnections cannot retrieve it.
    /// The short-lived event still travels between instances. Use KeptFor to shorten its storage lifetime.
    /// </summary>
    public PortaqorBuilder WithoutReplay()
    {
        if (Messages.Count == 0 || !Messages[^1].Replay) throw new InvalidOperationException("Use WithoutReplay once after Message or Broadcast.");
        Messages[^1] = Messages[^1] with { Replay = false };
        return this;
    }

    /// <summary>
    /// Requires a direct contact, the sender's own tabs or an audience of explicit contact IDs for the last message registration.
    /// No role, whole-scope or broadcast delivery. Access to the scope is still checked at delivery.
    /// </summary>
    public PortaqorBuilder NamedRecipientsOnly()
    {
        if (Messages.Count == 0 || Messages[^1].IsBroadcast || Messages[^1].NamedRecipientsOnly)
            throw new InvalidOperationException("Use NamedRecipientsOnly once after Message.");
        Messages[^1] = Messages[^1] with { NamedRecipientsOnly = true };
        return this;
    }

    /// <summary>
    /// Shortens the lifetime of the last registered message or broadcast. Call directly after its registration.
    /// The upper bound is Retention:StreamEvents, or Retention:Notifications for one active tab.
    /// </summary>
    public PortaqorBuilder KeptFor(TimeSpan lifetime)
    {
        if (Messages.Count == 0 || Messages[^1].Lifetime is not null) throw new InvalidOperationException("Use KeptFor once after Message or Broadcast.");
        Messages[^1] = Messages[^1] with { Lifetime = lifetime };
        return this;
    }

    /// <summary>
    /// Registers temporary state shared by the pages that follow a scope, such as presence. The scope's rule decides who sees
    /// it. Only handlers change it.
    /// </summary>
    public PortaqorBuilder State<TValue>(string name, string scope, TimeSpan expiresAfter) where TValue : class
    {
        State<TValue>(name, scope, expiresAfter, durable: true);
        return this;
    }

    /// <summary>Registers shared state with a maximum lifetime of one day.</summary>
    public StateBuilder State<TValue>(string name, string scope, bool durable = true) where TValue : class =>
        State<TValue>(name, scope, TimeSpan.FromDays(1), durable);

    /// <summary>Registers shared state. With durable false the values live in an unlogged table and are lost after database failure.</summary>
    public StateBuilder State<TValue>(string name, string scope, TimeSpan expiresAfter, bool durable) where TValue : class =>
        State<TValue>(name, scope, new StateOptions { ExpiresAfter = expiresAfter, Durable = durable });

    /// <summary>Choose the audience policy, lifetime, storage and limits for this state.</summary>
    public StateBuilder State<TValue>(string name, string scope, StateOptions options) where TValue : class
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(options);
        var draft = new StateDraft(name, typeof(TValue), scope) { Options = options };
        States.Add(draft);
        return new StateBuilder(draft);
    }

    /// <summary>Site-local state for trusted handlers. No scope or stream events. The handler decides which keys and values a caller may use.</summary>
    public PortaqorBuilder ServerState<TValue>(string name, TimeSpan expiresAfter, bool durable = true) where TValue : class =>
        ServerState<TValue>(name, new StateOptions { ExpiresAfter = expiresAfter, Durable = durable });

    /// <summary>Choose limits for handler-only state. It has no scope or events and cannot be tied to presence.</summary>
    public PortaqorBuilder ServerState<TValue>(string name, StateOptions options) where TValue : class
    {
        ArgumentNullException.ThrowIfNull(options);
        States.Add(new StateDraft(name, typeof(TValue), null) { Options = options });
        return this;
    }

    /// <summary>
    /// Registers a system that calls Portaqor. Its credential is the rule for its events: whoever proves to be this caller may
    /// send every event registered on it, and nothing else. Secrets are read from <c>Portaqor:Callers:{name}</c>, where two can
    /// be active at once.
    /// </summary>
    public CallerBuilder Caller(string name, CallerSignIn signIn)
    {
        ArgumentNullException.ThrowIfNull(signIn);
        var draft = new CallerDraft(this, name, signIn);
        Callers.Add(draft);
        return new(draft);
    }

    /// <summary>
    /// Registers an outside service for <see cref="PortaqorContext.Service"/>. Address, secrets, limits and permission to use
    /// private network addresses are read from <c>Portaqor:Services:{name}</c>.
    /// </summary>
    public PortaqorBuilder Service(string name, ServiceSignIn signIn) => AddService(name, signIn, null);

    /// <inheritdoc cref="Service(string,ServiceSignIn)"/>
    /// <param name="name">Its name in the settings and in <see cref="PortaqorContext.Service"/>.</param>
    /// <param name="signIn">How Portaqor signs in.</param>
    /// <param name="limits">What fits this service better than the usual limits. A setting still wins over it.</param>
    public PortaqorBuilder Service(string name, ServiceSignIn signIn, ServiceLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return AddService(name, signIn, limits);
    }

    /// <summary>Says more about a service that this host registers with <see cref="Service(string,ServiceSignIn)"/>, before or after.</summary>
    public ServiceBuilder Service(string name) => new(this, name);

    private PortaqorBuilder AddService(string name, ServiceSignIn signIn, ServiceLimits? limits)
    {
        ArgumentNullException.ThrowIfNull(signIn);
        signIn.Register?.Invoke(Services);
        OutsideServices.Add((name, signIn, limits));
        return this;
    }

    /// <summary>
    /// Cleans up application data alongside the built-in retention tasks. Instances sharing a database elect one at a time for each name.
    /// Keep a batch short and safe to repeat after a crash. A failure is logged and ends this round.
    /// </summary>
    /// <param name="name">A unique registration name. Keep it stable across versions.</param>
    /// <param name="every">Time between rounds, from 100 milliseconds to 3,650 days. The first check is within a minute of startup.</param>
    /// <param name="runBatchAsync">
    /// Runs one batch in a fresh service scope. Honor cancellation on shutdown or loss of the lock. Return true for a full batch to ask for another
    /// after a short pause, false to wait for the next round.
    /// </param>
    public PortaqorBuilder Retention(string name, TimeSpan every, Func<IServiceProvider, CancellationToken, Task<bool>> runBatchAsync)
    {
        ArgumentNullException.ThrowIfNull(runBatchAsync);
        RetentionTasks.Add((name, every, runBatchAsync));
        return this;
    }

    /// <summary>
    /// Adds a check of the host to the start, for example of its own options. It runs with the checks of Portaqor, also in the command <c>check</c>. An
    /// error stops the start, and while the check waits for something, <c>/health/ready</c> answers 503.
    /// </summary>
    /// <typeparam name="TCheck">Created by dependency injection for each run, in a scope of its own.</typeparam>
    public PortaqorBuilder StartCheck<TCheck>() where TCheck : class, IStartCheck => StartCheck<TCheck>(TimeSpan.FromSeconds(30));

    /// <summary>Time for each run of this host check, from one second to ten minutes. The first registration of a check sets its timeout.</summary>
    public PortaqorBuilder StartCheck<TCheck>(TimeSpan timeout) where TCheck : class, IStartCheck
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.FromSeconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, TimeSpan.FromMinutes(10));
        // Two modules may need the same check.
        if (Services.Any(service => service.ServiceType == typeof(HostCheck<TCheck>))) return this;
        Services.TryAddTransient<TCheck>();
        Services.AddSingleton(services => new HostCheck<TCheck>(services.GetRequiredService<IServiceScopeFactory>(), timeout));
        Services.AddSingleton<IStartupCheck>(static services => services.GetRequiredService<HostCheck<TCheck>>());
        return this;
    }

    /// <summary>
    /// Registers an outgoing webhook type. Receivers are read from <c>Portaqor:WebhookEndpoints</c>. Each type
    /// <typeparamref name="TPayload"/> can be registered once.
    /// </summary>
    public PortaqorBuilder Webhook<TPayload>(string type) where TPayload : class
    {
        Webhooks.Add((type, typeof(TPayload)));
        return this;
    }

    /// <summary>
    /// Registers a job that reads a table's changes, including deletions, and so finds what a missed webhook did not report.
    /// The table needs change tracking.
    /// </summary>
    public CatchUpBuilder CatchUp(string name, string table)
    {
        var draft = new CatchUpDraft(this, name, table);
        CatchUps.Add(draft);
        return new(draft);
    }

    /// <summary>Registers the evaluators of a rule for dependency injection.</summary>
    internal Rule Use(Rule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        foreach (var custom in rule.SelfAndParts().OfType<CustomRule>()) custom.Register(Services);
        return rule;
    }
}

/// <summary>What a Dataverse token is needed for.</summary>
/// <param name="Environment">Name of the Dataverse environment.</param>
/// <param name="Url">Address of the environment.</param>
/// <param name="Purpose">Which of the two application users is needed.</param>
public sealed record DataverseTokenRequest(string Environment, Uri Url, DataversePurpose Purpose)
{
    /// <summary>What to ask the sign-in service for: <c>{Url}/.default</c>.</summary>
    public string Scope => new Uri(Url, ".default").AbsoluteUri;
}

/// <summary>The two application users of an environment.</summary>
public enum DataversePurpose
{
    /// <summary>Calls from pages and from Portaqor itself.</summary>
    Pages,

    /// <summary>Jobs, including incoming events and catch-up.</summary>
    Jobs,
}

/// <summary>A bearer token for Dataverse.</summary>
/// <param name="Value">The token.</param>
/// <param name="ExpiresOn">When it ends.</param>
public sealed record DataverseToken(string Value, DateTimeOffset ExpiresOn)
{
    /// <summary>Hides the token, so that it cannot reach a log by accident.</summary>
    public override string ToString() => $"Dataverse token, ends {ExpiresOn:u}";
}
