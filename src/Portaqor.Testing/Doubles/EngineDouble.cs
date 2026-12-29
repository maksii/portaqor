using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
public sealed partial class EngineDouble : IAsyncDisposable
{
    private const string SiteName = "customers";
    private const string EnvironmentName = "main";

    private readonly Lock _lock = new();
    private readonly ServiceProvider _services;
    private readonly PortaqorModel _model;
    private readonly ManualTime _time = new();
    private readonly OrderedDictionary<Guid, JobDouble> _jobs = [];
    private readonly List<(SentMessage Message, MessageStamp? Stamp, DateTimeOffset? Expires)> _messages = [];
    private readonly List<object> _webhooks = [];
    private readonly Dictionary<(string Name, string Key, string Entry), MemoryEntry> _state = [];
    private readonly Dictionary<(string Scope, string Key), MemoryViewer[]> _viewers = [];
    private readonly Dictionary<Guid, Row> _contacts = [];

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
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        services.TryAddSingleton<IConfiguration>(configuration);
        _services = services.BuildServiceProvider();
        try
        {
            _model = new PortaqorModel(configuration, builder, _services).Require();
        }
        catch
        {
            _services.Dispose();
            throw;
        }

        var modules = new MemoryModules(this);
        // Every member that writes to the database is replaced, so no unit of work is ever stored.
        var units = new WorkUnits(null!, null!, NullLogger<UnitOfWork>.Instance);
        Calls = new CallFactory(modules, modules, modules, modules, modules, modules, units, _time, NullLoggerFactory.Instance, registrations: Registrations);
    }

    /// <summary>The time of the engine and of every handler that asks a <see cref="TimeProvider"/>.</summary>
    public DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>All jobs, in the order of their start: of the test, of a handler, and the work after an end.</summary>
    public IReadOnlyList<JobDouble> Jobs
    {
        get
        {
            lock (_lock) return [.. _jobs.Values];
        }
    }

    /// <summary>What handlers have sent to pages. Nothing of an operation or step that failed.</summary>
    public IReadOnlyList<SentMessage> Messages
    {
        get
        {
            lock (_lock) return [.. _messages.Select(entry => entry.Message)];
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
        lock (_lock) _messages.RemoveAll(entry => entry.Expires <= Now);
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
        TOutput? output;
        try
        {
            var result = await Stage.CollectAsync(work, () => definition.Handler(ContextFactory.Create(state), state.Input!, cancellationToken));
            output = definition.ReturnsFile ? (TOutput?)result : JsonSerializer.Deserialize<TOutput>(definition.Result.Write(result), PortaqorJson.Plain);
        }
        finally
        {
            state.Gate.Close(new InvalidOperationException($"{definition.Label} has ended."));
        }

        work.Apply();
        return output;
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
        if (key is not null && ActiveJob(key) is { } existing) return existing.Reuse(value, setup.File);
        var held = MemoryLocks.KeyOf(definition, value);
        var started = new JobDouble(this, definition, definition.Input.Write(value), setup) { SingleKey = key, LockKey = held };
        if (held is not null && definition.Exclusive!.WhenBusy is WhenBusy.Refuse) Locks.Take(definition, held, started.Id);
        Add(started);
        return started;
    }

    /// <summary>The entries of a shared state that are stored now, by name.</summary>
    public IReadOnlyDictionary<string, TValue> State<TValue>(string name, ScopeKey key) where TValue : class =>
        State<TValue>(name, key, null);

    internal IReadOnlyDictionary<string, TValue> State<TValue>(string name, ScopeKey key, CallState? call) where TValue : class
    {
        var definition = StateOf(name, typeof(TValue));
        lock (_lock)
        {
            return _state.Where(entry => entry.Key.Name == definition.Name && entry.Key.Key == key.Value && entry.Value.ExpiresAt > Now && entry.Value.Includes(call, definition.Options))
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
        if (StateOf(name).Scope is { } scope) CallScopes.CheckKey(scope, key);
        Store(name, key, entry, ContentOf(name, entry, value), OriginatorText.Of(owner ?? new Originator(OriginatorKind.Contact, Guid.NewGuid())));
    }

    /// <summary>Says who follows a scope, for handlers that ask <c>Live.Presence</c>.</summary>
    public void SetViewers(string scope, ScopeKey key, params Guid[] contacts)
    {
        ArgumentNullException.ThrowIfNull(contacts);
        SetViewers(ScopeOf(scope), key, contacts.Distinct().Select(contact => new MemoryViewer(contact, Now, null)));
    }

    /// <summary>The same with the time of their arrival and what their pages have set, for a scope with <c>Details</c>.</summary>
    /// <exception cref="PortaqorException">The details are not what the scope declares, so no page could set them.</exception>
    public void SetViewers<TDetails>(string scope, ScopeKey key, params PresentContact<TDetails>[] contacts) where TDetails : class
    {
        ArgumentNullException.ThrowIfNull(contacts);
        var definition = ScopeOf(scope);
        var contract = LivePresence.DetailsOf<TDetails>(definition);
        using var services = Scopes.CreateScope();
        SetViewers(definition, key, [.. contacts.DistinctBy(contact => contact.ContactId).Select(contact => new MemoryViewer(contact.ContactId, contact.Since, Checked(contact.Details))
        {
            Roles = Array.AsReadOnly<string>([.. definition.ViewerRoles.Where(name => contact.Roles.Contains(name, StringComparer.Ordinal))]),
        })]);

        byte[]? Checked(TDetails? details)
        {
            if (details is null) return null;
            contract.Validate(details, services.ServiceProvider);
            var bytes = contract.Write(details);
            if (bytes.Length > definition.MaxDetailBytes) throw PortaqorException.InvalidField("details", $"Details have at most {definition.MaxDetailBytes} bytes.");
            return bytes;
        }
    }

    /// <summary>Stores a contact for handlers that ask <c>Contacts.DescribeAsync</c>. Without it the contact does not exist.</summary>
    /// <param name="id">ID of the contact.</param>
    /// <param name="columns">Values of the columns from <c>ContactCards</c>. One that is missing here is empty.</param>
    public void SetContact(Guid id, IReadOnlyDictionary<string, object?> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        StoreContact(id, columns, null);
    }

    /// <summary>Stores an active or inactive contact for <c>Contacts.DescribeAsync</c>. Inactive contacts respect <c>IncludeInactive</c>.</summary>
    public void SetContact(Guid id, IReadOnlyDictionary<string, object?> columns, bool active)
    {
        ArgumentNullException.ThrowIfNull(columns);
        StoreContact(id, columns, active);
    }

    private void StoreContact(Guid id, IReadOnlyDictionary<string, object?> columns, bool? active)
    {
        var definition = Registrations.ContactCards ?? throw new InvalidOperationException("ContactCards is not registered.");
        var registered = definition.Columns;
        // With a mark, such as the label of a choice, it is still the same column.
        if (columns.Keys.FirstOrDefault(name => !registered.Contains(name.Split('@')[0])) is { } unknown) throw new InvalidOperationException($"ContactCards does not register the column '{unknown}'.");
        var values = registered.Union(columns.Keys).ToDictionary(name => name, name => columns.GetValueOrDefault(name));
        if (active is { } status && registered.Contains("statecode")) values["statecode"] = status ? 0 : 1;
        var isActive = active ?? (values.GetValueOrDefault("statecode") is null or 0);
        var row = Row.Create("contact", id, values);
        lock (_lock)
        {
            if (isActive || definition.Options.IncludeInactive) _contacts[id] = row;
            else _contacts.Remove(id);
        }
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
        return SharedState.Limited(StateOf(name, typeof(TValue)), value);
    }

    /// <summary>Validate all visits before applying any changes of this operation or step.</summary>
    internal void StageStore(string name, ScopeKey key, string entry, byte[] json, string owner, LiveAudience? audience = null, int keep = 0, TimeSpan? lifetime = null)
    {
        MemoryEntry? prepared = null;
        Stage.Add(Apply, take: () => prepared = Prepare(name, key, json, owner, audience, keep > 0, lifetime));

        void Apply()
        {
            lock (_lock)
            {
                var value = prepared!;
                // A concurrent departure after the guards ran means this entry has already ended.
                if (value.Visits is { } visits && !visits.IsSubsetOf(ViewersOf(StateOf(name).Scope!.Name, key.Value).Select(viewer => viewer.Ref))) return;
                if (keep > 0) Append(name, key, value, keep);
                else _state[(name, key.Value, entry)] = value;
            }
        }
    }

    private MemoryEntry Prepare(string name, ScopeKey key, byte[] json, string owner, LiveAudience? audience, bool appended, TimeSpan? lifetime = null)
    {
        var state = StateOf(name);
        if (audience is null) SharedState.CheckUnaddressed(state);
        HashSet<Guid>? visits = null;
        if (state.EndsWithPresence)
        {
            HashSet<Guid> contacts = [.. audience?.Contacts ?? []];
            if (owner.StartsWith("contact:", StringComparison.Ordinal)) contacts.Add(Guid.Parse(owner[8..]));
            visits = [.. ViewersOf(state.Scope!.Name, key.Value).Where(viewer => contacts.Contains(viewer.Contact)).Select(viewer => viewer.Ref)];
            if (visits.Count == 0 || visits.Count != contacts.Count) throw new PortaqorException(ErrorCode.Conflict, "A viewer is missing.");
        }

        return new MemoryEntry(json, owner, Now + (lifetime ?? state.ExpiresAfter), audience, visits, appended);
    }

    /// <returns>False when somebody else holds the entry and only a free one was wanted.</returns>
    internal bool Store(string name, ScopeKey key, string entry, byte[] json, string owner, bool onlyWhenFree = false)
    {
        var place = (name, key.Value, entry);
        lock (_lock)
        {
            SharedState.CheckUnaddressed(StateOf(name));
            if (onlyWhenFree && _state.TryGetValue(place, out var held) && (held.Owner != owner || held.Audience is not null) && held.ExpiresAt > Now) return false;
            try
            {
                _state[place] = Prepare(name, key, json, owner, null, false);
                return true;
            }
            catch (PortaqorException exception) when (onlyWhenFree && exception.Code is ErrorCode.Conflict)
            {
                return false;
            }
        }
    }

    internal void Remove(string name, ScopeKey key, string? entry)
    {
        lock (_lock)
        {
            foreach (var place in _state.Keys.Where(place => place.Name == name && place.Key == key.Value && (entry is null || place.Entry == entry)).ToList()) _state.Remove(place);
        }
    }

    /// <summary>What is stored now, or null.</summary>
    internal MemoryEntry? Find(string name, ScopeKey key, string entry, CallState? call = null)
    {
        lock (_lock)
        {
            if (!_state.TryGetValue((name, key.Value, entry), out var held) || held.ExpiresAt <= Now) return null;
            return held.Includes(call, StateOf(name).Options) ? held : throw new PortaqorException(ErrorCode.Denied, "This contact cannot update the entry.");
        }
    }

    /// <returns>False when the entry has another value than <paramref name="old"/> by now.</returns>
    internal bool Replace(string name, ScopeKey key, string entry, MemoryEntry? old, byte[]? next, string owner)
    {
        lock (_lock)
        {
            var current = Find(name, key, entry);
            if (!ReferenceEquals(current, old)) return false;
            if (next is null) Remove(name, key, entry);
            else if (old is null) Store(name, key, entry, next, owner);
            else _state[(name, key.Value, entry)] = old with
            {
                Json = next, Owner = owner, ExpiresAt = Now + StateOf(name).ExpiresAfter,
                Visits = UpdatedVisits(name, key, old, owner),
            };
            return true;
        }
    }

    private HashSet<Guid>? UpdatedVisits(string name, ScopeKey key, MemoryEntry old, string owner)
    {
        if (old.Visits is null || old.Owner == owner || !owner.StartsWith("contact:", StringComparison.Ordinal)) return old.Visits;
        var contact = Guid.Parse(owner[8..]);
        var viewer = ViewersOf(StateOf(name).Scope!.Name, key.Value).FirstOrDefault(viewer => viewer.Contact == contact)
            ?? throw new PortaqorException(ErrorCode.Conflict, "A viewer is missing.");
        return [.. old.Visits, viewer.Ref];
    }

    /// <summary>The names sort as those of the host: by a time that never goes back.</summary>
    private void Append(string name, ScopeKey key, MemoryEntry value, int keep)
    {
        var known = _state.Where(entry => entry.Key.Name == name && entry.Key.Key == key.Value && entry.Value.Appended)
            .OrderByDescending(entry => entry.Value.ExpiresAt > Now).ThenByDescending(entry => entry.Key.Entry, StringComparer.Ordinal).Select(entry => entry.Key).ToList();
        var number = known.Select(place => long.Parse(place.Entry.AsSpan(0, 16), CultureInfo.InvariantCulture) + 1).Append((Now - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond).Max();
        _state[(name, key.Value, $"{number.ToString("D16", CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}")] = value;
        foreach (var place in known.Skip(keep - 1)) _state.Remove(place);
    }

    internal IReadOnlyDictionary<Guid, Row> ContactsOf(IEnumerable<Guid> ids)
    {
        lock (_lock) return ids.Where(_contacts.ContainsKey).ToDictionary(id => id, id => _contacts[id]);
    }

    internal IReadOnlyList<MemoryViewer> ViewersOf(string scope, string key)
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
        : FindJob(holder) is { } job ? $"the job {job.Name}, which is {job.State}" : "an operation that still runs";

    internal JobDouble? FindJob(Guid id)
    {
        lock (_lock) return _jobs.GetValueOrDefault(id);
    }

    internal JobDouble? ActiveJob(string key)
    {
        lock (_lock)
        {
            foreach (var job in _jobs.Values)
                if (job.SingleKey == key && !job.HasEnded) return job;
            return null;
        }
    }

    internal void Add(JobDouble job)
    {
        lock (_lock) _jobs.Add(job.Id, job);
    }

    internal void Add(SentMessage message, MessageStamp? stamp)
    {
        lock (_lock) _messages.Add((message, stamp, Now + stamp?.Lifetime));
    }

    internal void Withdraw(Guid id, string origin, string sender)
    {
        lock (_lock) _messages.RemoveAll(entry => entry.Stamp is { } stamp && stamp.Id == id && stamp.Origin == origin && stamp.Sender == sender);
    }

    internal void AddWebhook(object payload)
    {
        lock (_lock) _webhooks.Add(payload);
    }

    private ScopeDefinition ScopeOf(string scope) => Registrations.Scopes.GetValueOrDefault(scope) ?? throw new InvalidOperationException($"The scope '{scope}' is not registered.");

    private void SetViewers(ScopeDefinition scope, ScopeKey key, IEnumerable<MemoryViewer> viewers)
    {
        lock (_lock)
        {
            var known = ViewersOf(scope.Name, key.Value).ToDictionary(viewer => viewer.Contact);
            var active = viewers.OrderBy(viewer => viewer.Contact).ToArray();
            for (var i = 0; i < active.Length; i++)
                if (known.Remove(active[i].Contact, out var old)) active[i] = active[i] with { Ref = old.Ref };
            _viewers[(scope.Name, key.Value)] = active;

            // Only departed visits remain in known. A refresh with no departures cannot end state.
            if (known.Count == 0) return;
            HashSet<Guid>? departed = null;
            foreach (var (place, entry) in _state)
            {
                if (place.Key != key.Value || entry.Visits is null || StateOf(place.Name).Scope != scope) continue;
                departed ??= known.Values.Select(viewer => viewer.Ref).ToHashSet();
                if (departed.Overlaps(entry.Visits)) _state.Remove(place);
            }
        }
    }

    private static byte[] Json(object? input) => input is null ? "{}"u8.ToArray() : JsonSerializer.SerializeToUtf8Bytes(input, input.GetType(), PortaqorJson.Plain);

    private static void CheckFile(CallDefinition definition, PageFile? file)
    {
        if (definition.File is null != file is null)
            throw new InvalidOperationException(definition.File is null ? $"{definition.Label} does not register AcceptsFile." : $"{definition.Label} needs a file. Set CallDouble.File.");
    }
}

/// <summary>Somebody who has a scope open.</summary>
/// <param name="Contact">Who.</param>
/// <param name="Since">When the contact came.</param>
/// <param name="Details">As a page has set them.</param>
internal sealed record MemoryViewer(Guid Contact, DateTimeOffset Since, byte[]? Details)
{
    public Guid Ref { get; init; } = Guid.NewGuid();

    public IReadOnlyList<string> Roles { get; init; } = [];
}

internal sealed record MemoryEntry(byte[] Json, string Owner, DateTimeOffset ExpiresAt, LiveAudience? Audience, HashSet<Guid>? Visits, bool Appended)
{
    public bool Includes(CallState? call, StateOptions options) => call is null || call.Originator.Kind is OriginatorKind.System or OriginatorKind.Schedule
        || (Audience is null ? !options.RequireAudience : call.Originator.ContactId is { } id && (Audience.Contacts.Contains(id)
            || options.AllowRoleAudience && Audience.Roles.Intersect(call.Authorization.Roles, StringComparer.Ordinal).Any()));
}
