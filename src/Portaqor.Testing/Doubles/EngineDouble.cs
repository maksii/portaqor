using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.Testing;

/// <summary>
/// Runs your registered handlers in memory, for unit tests without a host and a database. Steps, waits, shared state, live messages and jobs follow
/// the rules of the engine. The access rules of the registrations are not asked.
/// </summary>
/// <remarks>
/// The clock stands still until <see cref="Advance"/>. A job runs only when the test calls <see cref="JobDouble.RunAsync"/>, one run for each call.
/// </remarks>
public sealed class EngineDouble : IAsyncDisposable
{
    private const string SiteName = "customers";
    private const string EnvironmentName = "main";

    private readonly Lock _lock = new();
    private readonly ServiceProvider _services;
    private readonly PortaqorModel _model;
    private readonly ManualTime _time = new();
    private readonly List<JobDouble> _jobs = [];
    private readonly List<SentMessage> _messages = [];
    private readonly List<object> _webhooks = [];
    private readonly Dictionary<(string Name, string Key, string Entry), (byte[] Json, string Owner, DateTimeOffset ExpiresAt)> _state = [];
    private readonly Dictionary<(string Scope, string Key), Guid[]> _viewers = [];

    /// <summary>Reads the registrations and checks them as the host does at its start, except for the tables in Dataverse.</summary>
    /// <param name="register">The registrations of the application, as in <c>AddPortaqor</c>.</param>
    /// <param name="options">What the handlers need beside them.</param>
    public EngineDouble(Action<PortaqorBuilder> register, EngineDoubleOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(register);
        Options = options ?? new EngineDoubleOptions();
        const string Site = $"Portaqor:Sites:{SiteName}";
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Portaqor"] = "Host=unused",
            ["Portaqor:Proxy:None"] = "true",
            [$"Portaqor:Environments:{EnvironmentName}:Url"] = "https://dataverse.example.com",
            [$"Portaqor:Environments:{EnvironmentName}:Primary"] = "true",
            [$"{Site}:Environment"] = EnvironmentName,
            [$"{Site}:WebsiteId"] = "10000000-0000-0000-0000-000000000001",
            [$"{Site}:PermissionModel"] = "Standard",
            [$"{Site}:Issuer"] = "portal.example.com",
            [$"{Site}:Origin"] = "https://portal.example.com",
            [$"{Site}:ClientId"] = "pages",
            [$"{Site}:PublicKeys:0"] = "unused.pem",
        };
        foreach (var (name, value) in Options.Settings) settings[name] = value;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        var builder = new PortaqorBuilder(services);
        builder.DataverseToken((_, _) => throw new PortaqorTestException("The double does not call Dataverse."));
        register(builder);
        Options.Services(services);
        _services = services.BuildServiceProvider();
        try
        {
            _model = new PortaqorModel(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), builder, _services).Require();
        }
        catch
        {
            _services.Dispose();
            throw;
        }

        var modules = new MemoryModules(this);
        // Every member that writes to the database is replaced, so no unit of work is ever stored.
        var units = new WorkUnits(null!, null!, NullLogger<UnitOfWork>.Instance);
        Calls = new CallFactory(modules, modules, modules, modules, modules, modules, units, _time, NullLoggerFactory.Instance);
    }

    /// <summary>The time of the engine and of every handler that asks a <see cref="TimeProvider"/>.</summary>
    public DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>All jobs, in the order of their start: of the test, of a handler, and the work after an end.</summary>
    public IReadOnlyList<JobDouble> Jobs
    {
        get
        {
            lock (_lock) return [.. _jobs];
        }
    }

    /// <summary>What handlers have sent to pages. Nothing of an operation or step that failed.</summary>
    public IReadOnlyList<SentMessage> Messages
    {
        get
        {
            lock (_lock) return [.. _messages];
        }
    }

    /// <summary>The payloads that handlers have sent with <c>Webhooks</c>.</summary>
    public IReadOnlyList<object> Webhooks
    {
        get
        {
            lock (_lock) return [.. _webhooks];
        }
    }

    internal EngineDoubleOptions Options { get; }

    internal MemoryStage Stage { get; } = new();

    internal MemoryLocks Locks { get; } = new();

    internal CallFactory Calls { get; }

    internal Registrations Registrations => _model.Registrations;

    internal PortaqorSettings Settings => _model.Settings;

    internal IReadOnlyList<SiteRuntime> Sites => _model.Sites.Sites;

    internal IServiceScopeFactory Scopes => _services.GetRequiredService<IServiceScopeFactory>();

    /// <summary>Moves the clock. Waits whose deadline passes end, and shared state expires.</summary>
    public void Advance(TimeSpan time)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(time, TimeSpan.Zero);
        _time.Advance(time);
        foreach (var job in Jobs) job.PassDeadline();
    }

    /// <summary>
    /// Calls the handler of an operation. What it stores is visible when it has succeeded. An exception of the handler arrives as it is.
    /// </summary>
    /// <remarks>
    /// When other work holds its lock from <c>Exclusive</c>, it throws the conflict with the reason <c>busy</c>. With <c>WhenBusy.Queue</c> the clock moves by half of
    /// the time limit before that, and the operation runs when the lock is free by then.
    /// </remarks>
    /// <param name="operation">Registered name.</param>
    /// <param name="input">Any object whose JSON is the input, as a page sends it.</param>
    /// <param name="call">Who calls. Default: a new contact.</param>
    /// <param name="cancellationToken">Reaches the handler.</param>
    /// <returns>The result, after it was JSON. An <see cref="OutgoingFile"/> as the handler returned it.</returns>
    public async Task<TOutput?> CallAsync<TOutput>(string operation, object? input = null, CallDouble? call = null, CancellationToken cancellationToken = default)
    {
        var definition = Registrations.Operations.GetValueOrDefault(operation) ?? throw new InvalidOperationException($"The operation '{operation}' is not registered.");
        var setup = call ?? new CallDouble();
        CheckFile(definition, setup.File);
        await using var scope = Scopes.CreateAsyncScope();
        var state = Begin(definition, setup, scope.ServiceProvider, null, CallKind.Operation, definition.Input.Read(Json(input), scope.ServiceProvider));
        if (setup.File is { } file) state.SetFile(new MemoryFile(file));
        var held = MemoryLocks.KeyOf(definition, state.Input!);
        if (held is not null)
        {
            var id = Guid.CreateVersion7();
            if (!Locks.TryTake(held, id))
            {
                if (definition.Exclusive!.WhenBusy is WhenBusy.Queue) Advance(definition.TimeLimit / 2);
                Locks.Take(definition, held, id);
            }

            state.LockId = id;
        }

        try
        {
            return await RunAsync<TOutput>(definition, setup, state, cancellationToken);
        }
        finally
        {
            // A job that goes on with the lock keeps it.
            if (held is not null) Locks.Free(held, state.LockId!.Value);
        }
    }

    private async Task<TOutput?> RunAsync<TOutput>(OperationDefinition definition, CallDouble setup, CallState state, CancellationToken cancellationToken)
    {
        if (definition.ExpectsVersion?.Invoke(state.Input!) is { Length: > 0 } version && setup.Record is { } record && version != record.Version)
            throw new PortaqorException(ErrorCode.Conflict, "The row has another version than the page has seen.");

        var work = new MemoryWork();
        var result = await Stage.CollectAsync(work, () => definition.Handler(ContextFactory.Create(state), state.Input!, cancellationToken));
        if (definition.ReturnsFile) return Finish((TOutput?)result);
        var json = definition.Result.Write(result);
        return Finish(JsonSerializer.Deserialize<TOutput>(json, PortaqorJson.Plain));

        TOutput? Finish(TOutput? output)
        {
            state.Gate.Close(new InvalidOperationException($"{definition.Label} has ended."));
            work.Apply();
            return output;
        }
    }

    /// <summary>Stores a job as a page starts it. It does not run yet.</summary>
    /// <param name="job">Registered name.</param>
    /// <param name="input">Any object whose JSON is the input, as a page sends it.</param>
    /// <param name="call">Who starts it, and what its handler gets. Default: a new contact.</param>
    /// <exception cref="PortaqorException">Other work holds its lock from <c>Exclusive</c>: a conflict with the reason <c>busy</c>.</exception>
    public JobDouble StartJob(string job, object? input = null, CallDouble? call = null)
    {
        var definition = Registrations.Jobs.GetValueOrDefault(job) ?? throw new InvalidOperationException($"The job '{job}' is not registered.");
        var setup = call ?? new CallDouble();
        CheckFile(definition, setup.File);
        using var scope = Scopes.CreateScope();
        var value = definition.Input.Read(Json(input), scope.ServiceProvider);
        var key = definition.SingleKeyOf(value) is { } single ? $"{definition.Name}/{Convert.ToHexStringLower(single)}" : null;
        if (key is not null && Jobs.FirstOrDefault(other => other.SingleKey == key && !other.HasEnded) is { } existing) return existing;
        var held = MemoryLocks.KeyOf(definition, value);
        var started = new JobDouble(this, definition, definition.Input.Write(value), setup) { SingleKey = key, LockKey = held };
        if (held is not null && definition.Exclusive!.WhenBusy is WhenBusy.Refuse) Locks.Take(definition, held, started.Id);
        Add(started);
        return started;
    }

    /// <summary>The entries of a shared state that are stored now, by name.</summary>
    public IReadOnlyDictionary<string, TValue> State<TValue>(string name, ScopeKey key) where TValue : class
    {
        var definition = StateOf(name, typeof(TValue));
        lock (_lock)
        {
            return _state.Where(entry => entry.Key.Name == definition.Name && entry.Key.Key == key.Value && entry.Value.ExpiresAt > Now)
                .ToDictionary(entry => entry.Key.Entry, entry => JsonSerializer.Deserialize<TValue>(entry.Value.Json, PortaqorJson.Plain)!, StringComparer.Ordinal);
        }
    }

    /// <summary>Stores an entry of a shared state before a handler runs.</summary>
    /// <param name="name">Registered name.</param>
    /// <param name="key">The key of its scope.</param>
    /// <param name="entry">The name of the entry.</param>
    /// <param name="value">Its value.</param>
    /// <param name="owner">Who holds it. <c>TrySetAsync</c> of somebody else fails until it expires. Default: a new contact.</param>
    public void SetState<TValue>(string name, ScopeKey key, string entry, TValue value, Originator? owner = null) where TValue : class
    {
        CallScopes.CheckKey(StateOf(name).Scope, key);
        Store(name, key, entry, ContentOf(name, entry, value), OriginatorText.Of(owner ?? new Originator(OriginatorKind.Contact, Guid.NewGuid())));
    }

    /// <summary>Says who follows a scope, for handlers that ask <c>Live.Presence</c>.</summary>
    public void SetViewers(string scope, ScopeKey key, params Guid[] contacts)
    {
        ArgumentNullException.ThrowIfNull(contacts);
        if (!Registrations.Scopes.ContainsKey(scope)) throw new InvalidOperationException($"The scope '{scope}' is not registered.");
        lock (_lock) _viewers[(scope, key.Value)] = [.. contacts.Distinct().Order()];
    }

    /// <summary>Ends the services that the registrations have created.</summary>
    public ValueTask DisposeAsync() => _services.DisposeAsync();

    /// <summary>A call as the pipeline or the engine builds it, after its access was decided.</summary>
    internal CallState Begin(CallDefinition? definition, CallDouble setup, IServiceProvider services, Traverse.IJobRun? run, CallKind kind, object? input, string? name = null)
    {
        var call = Calls.Create(new CallStart
        {
            Kind = kind,
            Name = name ?? definition!.Name,
            Site = definition?.Sites.OrderBy(site => site.Name, StringComparer.Ordinal).First() ?? Sites[0],
            Originator = setup.Originator,
            VisitorKeyHash = setup.Originator.Kind is OriginatorKind.Visitor ? new byte[32] : null,
            Reference = "test",
            Information = setup.Information,
            Services = new MemoryCallServices(services, setup),
            Definition = definition,
            ReadOnly = definition is OperationDefinition { ReadOnly: true },
            Run = run,
        });
        call.Input = input;
        if (definition is null) return call;
        CheckedRow? row = null;
        if (definition.Data is { Target: TargetKind.Record or TargetKind.FoundRecord, Table: { } table })
        {
            var id = setup.Record?.Id ?? definition.RecordId?.Invoke(input!) ?? Guid.Empty;
            // Only its table and ID are used: the record of the test does the rest.
            row = new CheckedRow(table, id, "", Row.Create(table, id, new Dictionary<string, object?>()), 0, null!);
        }

        call.Allow(Decision.Allowed(new AuthorizationInfo(definition.Data.Rule.ToString()!, setup.Roles), null, row));
        return call;
    }

    /// <summary>No rule is asked, so it needs nobody who decides.</summary>
    internal CallScopes ScopesOf(CallState call) => new(call, Registrations, null!, TimeSpan.Zero);

    internal StateDefinition StateOf(string name, Type? type = null)
    {
        var definition = Registrations.States.GetValueOrDefault(name) ?? throw new InvalidOperationException($"The state '{name}' is not registered.");
        return type is null || type == definition.Content.Type ? definition
            : throw new InvalidOperationException($"The state '{name}' is registered with {definition.Content.Type.Name}, not {type.Name}.");
    }

    internal static void CheckEntry(string entry)
    {
        if (!Names.IsScopeKey(entry)) throw new PortaqorException(ErrorCode.Invalid, "The name of an entry has 1 to 64 letters, digits, '_' or '-'.");
    }

    internal byte[] ContentOf<TValue>(string name, string entry, TValue value) where TValue : class
    {
        ArgumentNullException.ThrowIfNull(value);
        CheckEntry(entry);
        return EventPublisher.Limited(StateOf(name, typeof(TValue)).Content.Write(value), name);
    }

    /// <returns>False when somebody else holds the entry and only a free one was wanted.</returns>
    internal bool Store(string name, ScopeKey key, string entry, byte[] json, string owner, bool onlyWhenFree = false)
    {
        var place = (name, key.Value, entry);
        lock (_lock)
        {
            if (onlyWhenFree && _state.TryGetValue(place, out var held) && held.Owner != owner && held.ExpiresAt > Now) return false;
            _state[place] = (json, owner, Now + StateOf(name).ExpiresAfter);
            return true;
        }
    }

    internal void Remove(string name, ScopeKey key, string? entry)
    {
        lock (_lock)
        {
            foreach (var place in _state.Keys.Where(place => place.Name == name && place.Key == key.Value && (entry is null || place.Entry == entry)).ToList()) _state.Remove(place);
        }
    }

    internal IReadOnlyList<Guid> ViewersOf(string scope, string key)
    {
        lock (_lock) return _viewers.GetValueOrDefault((scope, key)) ?? [];
    }

    internal IReadOnlyList<ActiveScope> ActiveKeys(string scope)
    {
        lock (_lock)
        {
            return [.. _viewers.Where(entry => entry.Key.Scope == scope && entry.Value.Length > 0).OrderBy(entry => entry.Key.Key, StringComparer.Ordinal)
                .Select(entry => new ActiveScope(entry.Key.Key, entry.Value.Length))];
        }
    }

    /// <summary>For the message of a job that waits for a lock.</summary>
    internal string DescribeHolder(string key) => Locks.HolderOf(key) is not { } holder ? "other work"
        : Jobs.FirstOrDefault(job => job.Id == holder) is { } job ? $"the job {job.Name}, which is {job.State}" : "an operation that still runs";

    internal void Add(JobDouble job)
    {
        lock (_lock) _jobs.Add(job);
    }

    internal void Add(SentMessage message)
    {
        lock (_lock) _messages.Add(message);
    }

    internal void AddWebhook(object payload)
    {
        lock (_lock) _webhooks.Add(payload);
    }

    private static byte[] Json(object? input) => input is null ? "{}"u8.ToArray() : JsonSerializer.SerializeToUtf8Bytes(input, input.GetType(), PortaqorJson.Plain);

    private static void CheckFile(CallDefinition definition, PageFile? file)
    {
        if (definition.File is null != file is null)
            throw new InvalidOperationException(definition.File is null ? $"{definition.Label} does not register AcceptsFile." : $"{definition.Label} needs a file. Set CallDouble.File.");
    }
}
