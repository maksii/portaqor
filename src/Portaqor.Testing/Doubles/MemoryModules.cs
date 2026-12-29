using System.Net;
using System.Text.Json;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Rift;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.Testing;

/// <summary>Makes the members of the contexts. They check what the real ones check, except the rules, and keep everything in memory.</summary>
internal sealed class MemoryModules(EngineDouble engine) : IJobsFactory, ILiveFactory, IOutboundFactory, IDataverseFactory, IAccessCacheFactory, ILogSwitches
{
    public IJobs Create(CallState call) => new MemoryJobs(engine, call);

    IAccessCache IAccessCacheFactory.Create(CallState call) => new MemoryAccess(engine);

    public IContacts CreateContacts(CallState call) => new MemoryContacts(engine, call);

    public ILive CreateLive(CallState call) => new MemoryLive(engine, call);

    public ISharedState CreateState(CallState call) => new MemoryState(engine, call);

    public IWebhooks CreateWebhooks(CallState call) => new MemoryWebhooks(engine, call);

    public HttpClient CreateClient(CallState call, string service)
    {
        var definition = engine.Registrations.Services.GetValueOrDefault(service) ?? throw new InvalidOperationException($"The service '{service}' is not registered.");
        var answers = engine.Options.Service ?? throw new PortaqorTestException($"Set EngineDoubleOptions.Service: the handler calls the service '{service}'.");
        // The handler of the test is used for more than one client.
        return new HttpClient(new MemoryServiceHandler(call, definition, answers(service)), disposeHandler: false) { BaseAddress = definition.Settings.Url };
    }

    public IDataverse CreateApplication(CallState call, string reason) => SetupOf(call).Application ?? throw Missing(call, nameof(CallDouble.Application));

    public IRecord CreateRecord(CallState call, CheckedRow row) => SetupOf(call).Record ?? throw Missing(call, nameof(CallDouble.Record));

    public IRecordList CreateList(CallState call) => SetupOf(call).List ?? throw Missing(call, nameof(CallDouble.List));

    public INewRecords CreateNewRecords(CallState call) => SetupOf(call).NewRecords ?? throw Missing(call, nameof(CallDouble.NewRecords));

    public bool IsDetailed(CallState call) => false;

    public void Add(UnitOfWork work, LogSwitch entry) => throw new NotSupportedException();

    public void End(UnitOfWork work, Guid id) => throw new NotSupportedException();

    private static CallDouble SetupOf(CallState call) => ((MemoryCallServices)call.Services).Setup;

    private static PortaqorTestException Missing(CallState call, string member) => new($"Set CallDouble.{member}: the handler of {call.Name} uses it.");
}

/// <summary>The services of one call, together with what the test has given to it.</summary>
internal sealed class MemoryCallServices(IServiceProvider services, CallDouble setup) : IServiceProvider
{
    public CallDouble Setup { get; } = setup;

    public object? GetService(Type serviceType) => services.GetService(serviceType);
}

internal sealed class MemoryJobs(EngineDouble engine, CallState call) : IJobs
{
    /// <summary>The latest start for each key of <c>OneAtATime</c> in work that is not stored yet.</summary>
    private readonly Dictionary<string, (MemoryWork Work, JobDouble Job)> _single = new(StringComparer.Ordinal);

    /// <summary>The locks of jobs in work that is not stored yet. Two jobs of one unit of work cannot both have the same one.</summary>
    private readonly HashSet<(MemoryWork Work, string Key)> _locks = [];

    public Task<Guid> StartAsync<TInput>(string job, TInput input, CancellationToken cancellationToken) where TInput : class => StartAsync(job, input, null, cancellationToken);

    Task<Guid> IJobs.StartAsync<TInput>(string job, TInput input, IncomingFile file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        return StartAsync(job, input, file, cancellationToken);
    }

    public async Task SendInputAsync<TValue>(Guid jobId, string input, TValue value, CancellationToken cancellationToken) where TValue : class
    {
        ArgumentNullException.ThrowIfNull(value);
        call.Effects.ThrowIfReadOnly("input for a job");
        await call.Gate.PassAsync(cancellationToken);
        var job = Find(jobId);
        var json = job.Check(input, value);
        engine.Stage.Add(() => job.Add(input, json, call.Originator));
    }

    public async Task CancelAsync(Guid jobId, CancellationToken cancellationToken)
    {
        call.Effects.ThrowIfReadOnly("cancellation of a job");
        await call.Gate.PassAsync(cancellationToken);
        var job = Find(jobId);
        // Now, and not at the end of the handler, when everything else would fail with it.
        job.ThrowIfTooLateToCancel();
        engine.Stage.Add(job.Cancel, job.ThrowIfTooLateToCancel);
    }

    private JobDouble Find(Guid id) => engine.Jobs.FirstOrDefault(job => job.Id == id) ?? throw new PortaqorException(ErrorCode.Denied, $"Job {id}: it does not exist.");

    private async Task<Guid> StartAsync(string name, object input, IncomingFile? file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        call.Effects.ThrowIfReadOnly("start of a job");
        await call.Gate.PassAsync(cancellationToken);
        if (!engine.Registrations.Jobs.TryGetValue(name, out var definition) || !definition.Sites.Contains(call.Site))
            throw new InvalidOperationException($"There is no job '{name}' on the site {call.Site.Name}.");
        if (definition.File is null != file is null)
            throw new InvalidOperationException(definition.File is null ? $"{definition.Label} does not register AcceptsFile." : $"{definition.Label} needs a file.");
        definition.Input.Validate(input, call.Services);
        if (call.IsPublic && definition.Public is null) throw new PortaqorException(ErrorCode.Denied, $"{definition.Label} is not public.");
        var key = definition.SingleKeyOf(input) is { } single ? $"{definition.Name}/{Convert.ToHexStringLower(single)}" : null;
        if (key is not null)
        {
            var work = engine.Stage.Current;
            lock (_single)
            {
                if (work is not null && _single.TryGetValue(key, out var started) && started.Work == work) return started.Job.Id;
            }

            if (engine.Jobs.FirstOrDefault(other => other.SingleKey == key && !other.HasEnded) is { } existing) return existing.Id;
        }

        var isRefused = definition.Exclusive?.WhenBusy is WhenBusy.Refuse;
        var held = MemoryLocks.KeyOf(definition, input);
        // Now, before the handler changes something in another system.
        if (isRefused && held is not null && engine.Locks.HolderOf(held) is { } holder && holder != call.LockId) throw ExclusiveLocks.IsBusy(definition);
        var setup = new CallDouble
        {
            Originator = call.Originator, Roles = call.Authorization.Roles, Information = call.Information,
            File = file is null ? null : await CopyAsync(file, cancellationToken),
        };
        var job = new JobDouble(engine, definition, definition.Input.Write(input), setup) { SingleKey = key, LockKey = held };
        if (key is not null && engine.Stage.Current is { } current)
        {
            lock (_single) _single[key] = (current, job);
        }

        if (!isRefused || held is null)
        {
            engine.Stage.Add(() => engine.Add(job));
            return job.Id;
        }

        if (engine.Stage.Current is { } together)
        {
            lock (_locks)
            {
                if (!_locks.Add((together, held))) throw ExclusiveLocks.IsBusy(definition);
            }
        }

        Guid? before = null;
        engine.Stage.Add(
            () => engine.Add(job),
            () =>
            {
                // An operation that has the lock hands it over.
                before = engine.Locks.HolderOf(held);
                engine.Locks.Take(definition, held, job.Id, call.LockId);
            },
            () => engine.Locks.GiveBack(held, job.Id, before));
        return job.Id;
    }

    private static async Task<PageFile> CopyAsync(IncomingFile file, CancellationToken cancellationToken)
    {
        await using var content = await file.OpenReadAsync(cancellationToken);
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, cancellationToken);
        return new PageFile(file.Name, copy.ToArray(), file.ContentType);
    }
}

internal sealed class MemoryLive(EngineDouble engine, CallState call) : ILive
{
    public ILivePresence Presence => field ??= new MemoryPresence(engine, call);

    public Task ChangedAsync(string scope, ScopeKey key, CancellationToken cancellationToken)
    {
        CheckScope(scope, key);
        return SendAsync(new SentMessage(SentTo.Scope, "changed", null) { Scope = scope, Key = key.Value }, cancellationToken);
    }

    public Task SendAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendScopedAsync(SentTo.Scope, scope, key, message, cancellationToken);

    public Task SendToOthersAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendScopedAsync(SentTo.Others, scope, key, message, cancellationToken);

    public Task SendToSelfAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendScopedAsync(SentTo.Self, scope, key, message, cancellationToken);

    public Task SendAsync<TMessage>(LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAudienceAsync(null, null, audience, message, cancellationToken);

    public Task SendAsync<TMessage>(string scope, ScopeKey key, LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class
    {
        CheckScope(scope, key);
        return SendAudienceAsync(scope, key.Value, audience, message, cancellationToken);
    }

    public Task BroadcastAsync<TMessage>(TMessage message, CancellationToken cancellationToken) where TMessage : class
    {
        if (call.IsPublic) throw new PortaqorException(ErrorCode.Denied, "Visitors cannot broadcast.");
        var type = Check(message);
        if (!type.IsBroadcast) throw new InvalidOperationException($"The message '{type.Name}' is not registered for broadcast.");
        return SendAsync(new SentMessage(SentTo.Everybody, type.Name, message), cancellationToken);
    }

    public Task SendToContactAsync<TMessage>(Guid contactId, TMessage message, CancellationToken cancellationToken) where TMessage : class
    {
        ArgumentOutOfRangeException.ThrowIfEqual(contactId, Guid.Empty);
        var type = Check(message);
        if (type.IsBroadcast) throw new InvalidOperationException($"The message '{type.Name}' is a broadcast. Use {nameof(BroadcastAsync)}.");
        if (type.Scopes.Count > 0) throw new InvalidOperationException($"The message '{type.Name}' is registered for scopes. Use {nameof(ILive.SendAsync)}.");
        return SendAsync(new SentMessage(SentTo.Contact, type.Name, message) { ContactId = contactId }, cancellationToken);
    }

    private Task SendScopedAsync(SentTo to, string scope, ScopeKey key, object message, CancellationToken cancellationToken)
    {
        if (to is not SentTo.Scope && call.Originator is not { Kind: OriginatorKind.Contact, ContactId: not null })
            throw new InvalidOperationException("Only a contact can restrict a scoped message by sender.");
        CheckScope(scope, key);
        var type = Check(message);
        if (!type.Scopes.Contains(scope)) throw new InvalidOperationException($"The message '{type.Name}' is not registered for the scope '{scope}'.");
        return SendAsync(new SentMessage(to, type.Name, message) { Scope = scope, Key = key.Value }, cancellationToken);
    }

    private Task SendAudienceAsync(string? scope, string? key, LiveAudience audience, object message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audience);
        if (call.IsPublic) throw new PortaqorException(ErrorCode.Denied, "Visitors cannot target an audience.");
        var type = Check(message);
        if (type.IsBroadcast || (scope is null ? type.Scopes.Count > 0 : !type.Scopes.Contains(scope)))
            throw new InvalidOperationException($"The registration of '{type.Name}' does not allow this audience.");
        return SendAsync(new SentMessage(SentTo.Audience, type.Name, message) { Scope = scope, Key = key, Audience = audience }, cancellationToken);
    }

    private void CheckScope(string scope, ScopeKey key)
    {
        var scopes = engine.ScopesOf(call);
        var definition = scopes.Find(scope);
        CallScopes.CheckKey(definition, key);
        scopes.Sites(definition);
    }

    /// <summary>Its registration, after it was written as JSON like the real one.</summary>
    private MessageDefinition Check(object message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var type = engine.Registrations.MessagesByType.GetValueOrDefault(message.GetType())
            ?? throw new InvalidOperationException($"The message {message.GetType().Name} is not registered.");
        EventPublisher.Limited(type.Content.Write(message), type.Name);
        return type;
    }

    private async Task SendAsync(SentMessage message, CancellationToken cancellationToken)
    {
        call.Effects.ThrowIfReadOnly("message");
        await call.Gate.PassAsync(cancellationToken);
        engine.Stage.Add(() => engine.Add(message));
    }
}

internal sealed class MemoryPresence(EngineDouble engine, CallState call) : ILivePresence
{
    public Task<int> CountAsync(string scope, ScopeKey key, CancellationToken cancellationToken)
    {
        CallScopes.CheckKey(Find(scope), key);
        return Task.FromResult(engine.ViewersOf(scope, key.Value).Count);
    }

    public Task<Page<Guid>> ViewersAsync(string scope, ScopeKey key, PageRequest page, CancellationToken cancellationToken)
    {
        var definition = Find(scope);
        if (definition.Presence != PresenceMode.Viewers) throw new InvalidOperationException($"The scope '{scope}' does not expose viewer IDs.");
        CallScopes.CheckKey(definition, key);
        return Task.FromResult(PageOf([.. engine.ViewersOf(scope, key.Value).Select(viewer => viewer.Contact)], page));
    }

    public Task<Page<PresentContact<TDetails>>> ViewersAsync<TDetails>(string scope, ScopeKey key, PageRequest page, CancellationToken cancellationToken) where TDetails : class
    {
        var definition = Find(scope);
        var contract = LivePresence.DetailsOf<TDetails>(definition);
        CallScopes.CheckKey(definition, key);
        return Task.FromResult(PageOf<PresentContact<TDetails>>(
        [
            .. engine.ViewersOf(scope, key.Value).Select(viewer => new PresentContact<TDetails>(
                viewer.Contact, viewer.Since, viewer.Details is { } json ? (TDetails)contract.Read(json, call.Services) : null) { Ref = viewer.Ref }),
        ], page));
    }

    public Task<LiveAudience> AudienceAsync(string scope, ScopeKey key, IReadOnlyCollection<Guid> references, CancellationToken cancellationToken)
    {
        var definition = Find(scope);
        if (definition.Presence != PresenceMode.Viewers) throw new InvalidOperationException($"The scope '{scope}' does not expose viewer IDs.");
        CallScopes.CheckKey(definition, key);
        var ids = LivePresence.CheckReferences(references);
        return Task.FromResult(LivePresence.AudienceOf(ids, [.. engine.ViewersOf(scope, key.Value).Where(viewer => ids.Contains(viewer.Ref)).Select(viewer => viewer.Contact)]));
    }

    public Task<Page<ActiveScope>> ActiveAsync(string scope, PageRequest page, CancellationToken cancellationToken)
    {
        Find(scope);
        return Task.FromResult(PageOf(engine.ActiveKeys(scope), page));
    }

    private ScopeDefinition Find(string name)
    {
        if (call.IsPublic) throw new PortaqorException(ErrorCode.Denied, "Visitors cannot read presence.");
        var definition = engine.ScopesOf(call).Find(name);
        if (!definition.IsOn(call.Site)) throw new PortaqorException(ErrorCode.Denied, "The scope is not available on this site.");
        return definition.Presence != PresenceMode.Off ? definition : throw new InvalidOperationException($"The scope '{name}' does not track presence.");
    }

    private static Page<T> PageOf<T>(IReadOnlyList<T> all, PageRequest page)
    {
        if (page.Size is < 1 or > 100) throw new PortaqorException(ErrorCode.Invalid, "A presence page has 1 to 100 entries.");
        var start = page.Token is { } token ? int.Parse(token, System.Globalization.CultureInfo.InvariantCulture) : 0;
        var next = start + page.Size;
        return new Page<T>([.. all.Skip(start).Take(page.Size)], next < all.Count ? next.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }
}

internal sealed class MemoryState(EngineDouble engine, CallState call) : ISharedState
{
    public async Task<IReadOnlyDictionary<string, TValue>> GetAsync<TValue>(string name, ScopeKey key, CancellationToken cancellationToken) where TValue : class
    {
        await OpenAsync(name, key, cancellationToken);
        // Only what is stored: the changes of this operation or step come with its success.
        return engine.State<TValue>(name, key, call);
    }

    public async Task SetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, CancellationToken cancellationToken) where TValue : class
    {
        await OpenAsync(name, key, cancellationToken, isChange: true);
        var json = engine.ContentOf(name, entry, value);
        engine.Stage.Add(() => engine.Store(name, key, entry, json, OriginatorText.Of(call)));
    }

    public async Task SetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, LiveAudience audience, CancellationToken cancellationToken) where TValue : class
    {
        ArgumentNullException.ThrowIfNull(audience);
        await OpenAsync(name, key, cancellationToken, isChange: true);
        SharedState.Recipients(call, engine.StateOf(name), audience);
        var json = engine.ContentOf(name, entry, value);
        engine.Stage.Add(() => engine.Store(name, key, entry, json, OriginatorText.Of(call), audience: audience));
    }

    public async Task<bool> TrySetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, CancellationToken cancellationToken) where TValue : class
    {
        await OpenAsync(name, key, cancellationToken, isChange: true);
        // At once, also inside an operation or step: the answer is needed now.
        return engine.Store(name, key, entry, engine.ContentOf(name, entry, value), OriginatorText.Of(call), onlyWhenFree: true);
    }

    public async Task RemoveAsync(string name, ScopeKey key, string entry, CancellationToken cancellationToken)
    {
        await OpenAsync(name, key, cancellationToken, isChange: true);
        EngineDouble.CheckEntry(entry);
        engine.Stage.Add(() => engine.Remove(name, key, entry));
    }

    public async Task ClearAsync(string name, ScopeKey key, CancellationToken cancellationToken)
    {
        await OpenAsync(name, key, cancellationToken, isChange: true);
        engine.Stage.Add(() => engine.Remove(name, key, null));
    }

    public async Task AppendAsync<TValue>(string name, ScopeKey key, TValue value, int keep, CancellationToken cancellationToken) where TValue : class
    {
        SharedState.CheckKept(keep);
        await OpenAsync(name, key, cancellationToken, isChange: true);
        var json = engine.ContentOf(name, "new", value);
        engine.Stage.Add(() => engine.Append(name, key, json, OriginatorText.Of(call), keep));
    }

    public async Task<TValue?> UpdateAsync<TValue>(string name, ScopeKey key, string entry, Func<TValue?, TValue?> change, CancellationToken cancellationToken) where TValue : class
    {
        ArgumentNullException.ThrowIfNull(change);
        await OpenAsync(name, key, cancellationToken, isChange: true);
        engine.StateOf(name, typeof(TValue));
        EngineDouble.CheckEntry(entry);
        // At once, as TrySetAsync. A test can run two handlers at the same time, and then the change is calculated again.
        while (true)
        {
            var old = engine.Find(name, key, entry, call);
            var next = change(old is null ? null : JsonSerializer.Deserialize<TValue>(old.Json, PortaqorJson.Plain));
            if (engine.Replace(name, key, entry, old, next is null ? null : engine.ContentOf(name, entry, next), OriginatorText.Of(call))) return next;
            await call.Gate.PassAsync(cancellationToken);
        }
    }

    private async Task OpenAsync(string name, ScopeKey key, CancellationToken cancellationToken, bool isChange = false)
    {
        if (isChange) call.Effects.ThrowIfReadOnly("change of shared state");
        var definition = engine.StateOf(name);
        if (definition.Scope is { } scope)
        {
            CallScopes.CheckKey(scope, key);
            engine.ScopesOf(call).Sites(scope);
        }

        await call.Gate.PassAsync(cancellationToken);
    }
}

internal sealed class MemoryWebhooks(EngineDouble engine, CallState call) : IWebhooks
{
    public async Task SendAsync<TPayload>(TPayload payload, CancellationToken cancellationToken) where TPayload : class
    {
        ArgumentNullException.ThrowIfNull(payload);
        call.Effects.ThrowIfReadOnly("webhook");
        var definition = engine.Registrations.WebhooksByType.GetValueOrDefault(typeof(TPayload)) ?? throw new InvalidOperationException($"The webhook {typeof(TPayload).Name} is not registered.");
        definition.Content.Write(payload);
        await call.Gate.PassAsync(cancellationToken);
        engine.Stage.Add(() => engine.AddWebhook(payload));
    }
}

internal sealed class MemoryContacts(EngineDouble engine, CallState call) : IContacts
{
    public async Task<IReadOnlyDictionary<Guid, Row>> DescribeAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var asked = ContactCards.Check(engine.Registrations.ContactCards, ids);
        await call.Gate.PassAsync(cancellationToken);
        return engine.ContactsOf(asked);
    }
}

/// <summary>Nothing is cached here, so there is nothing to clear.</summary>
internal sealed class MemoryAccess(EngineDouble engine) : IAccessCache
{
    public ValueTask ClearContactAsync(Guid contactId, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask ClearSiteAsync(string site, CancellationToken cancellationToken) => engine.Sites.Any(known => known.Name == site)
        ? ValueTask.CompletedTask : throw new ArgumentException($"There is no site '{site}'.", nameof(site));
}

/// <summary>Says after a failure whether the request may have arrived, as the client of the host does. <c>StartOnceAsync</c> depends on it.</summary>
internal sealed class MemoryServiceHandler(CallState call, ServiceDefinition definition, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private readonly ServiceTarget _target = new(definition.Name, definition.Settings.Url, definition.Questions, definition.Changes);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await SendCheckedAsync(request, cancellationToken);
        }
        catch (Exception exception)
        {
            call.Effects.Failed(exception);
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendCheckedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _target.Check(request);
        await call.Gate.PassAsync(cancellationToken);
        var effect = new ServiceEffect(call, request, _target);
        effect.Check(request);
        try
        {
            effect.Begin(definition.Name);
            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, cancellationToken);
            }
            catch (Exception exception)
            {
                effect.Sent(request, exception);
                throw;
            }

            effect.Sent(request, null);
            if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)) return response;
            using (response) throw Unavailable($"answered {(int)response.StatusCode}.", null, response.Headers.RetryAfter?.Delta);
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException)
        {
            throw Unavailable($"cannot be reached: {exception.Message}", exception, null);
        }
        finally
        {
            effect.End();
        }
    }

    private PortaqorException Unavailable(string reason, Exception? cause, TimeSpan? retryAfter) =>
        new(ErrorCode.Unavailable, $"The service '{definition.Name}' {reason}", cause) { RetryAfter = retryAfter };
}

/// <summary>A file of the test, as a handler gets it.</summary>
internal sealed class MemoryFile(PageFile file) : IncomingFile
{
    public override string Name => file.Name;

    public override string ContentType => file.ContentType ?? "application/octet-stream";

    public override Task<Stream> OpenReadAsync(CancellationToken cancellationToken) => Task.FromResult<Stream>(new MemoryStream(file.Content, writable: false));
}
