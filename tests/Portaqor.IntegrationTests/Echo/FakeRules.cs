using System.Collections.Concurrent;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>One question about the scopes of one receiver.</summary>
internal sealed record ScopeQuestion(string Site, Guid? Contact, string[] Scopes, TimeSpan MaxAge);

/// <summary>
/// Stands in for Threshold and Traverse, so that a test decides who may see what, counts the questions and makes Dataverse fail. Everything is
/// allowed until it is refused; jobs exist only when they were added.
/// </summary>
internal sealed class FakeRules : IAccessControl, IJobAccess
{
    public Task<bool> MayCreateAsync(CallState call, string table, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) => throw new NotSupportedException();

    private readonly ConcurrentDictionary<string, bool> _refused = new();
    private readonly ConcurrentDictionary<Guid, (string Site, string Owner)> _jobs = new();

    /// <summary>Dataverse does not answer.</summary>
    public bool IsDown { get; set; }

    /// <summary>A scope with its key about which nobody can tell anything now.</summary>
    public string? Unclear { get; set; }

    /// <summary>Only the stream's contact or scope check fails. Operations can still send to the scope.</summary>
    public bool HoldContact { get; set; }

    public ConcurrentDictionary<Guid, string[]> Roles { get; } = new();

    public bool HoldScopes { get; set; }

    /// <summary>Every answer waits for it.</summary>
    public Task Gate { get; set; } = Task.CompletedTask;

    /// <summary>A mistake of a module: every question throws this.</summary>
    public Exception? Error { get; set; }

    /// <summary>Every call of <see cref="DecideScopesAsync"/>.</summary>
    public ConcurrentQueue<ScopeQuestion> Questions { get; } = new();

    public void AddJob(Guid id, string site, Guid owner) => _jobs[id] = (site, $"contact:{owner:D}");

    /// <summary>The job of a visitor with this key.</summary>
    public void AddJob(Guid id, string site, byte[] keyHash) => _jobs[id] = (site, $"visitor:{Convert.ToHexStringLower(keyHash)}");

    public void RemoveJob(Guid id) => _jobs.TryRemove(id, out _);

    /// <param name="contact">Null: everybody.</param>
    /// <param name="scope">Name and key, such as <c>case/{id}</c>. Null: the contact is inactive.</param>
    public void Refuse(Guid? contact, string? scope = null) => _refused[$"{contact}|{scope}"] = true;

    public void Allow(Guid? contact, string? scope = null) => _refused.TryRemove($"{contact}|{scope}", out _);

    public async Task<IReadOnlyList<ScopeAnswer>> DecideScopesAsync(
        CallState call, IReadOnlyList<(ScopeDefinition Scope, ScopeKey Key)> scopes, TimeSpan maxAge, string?[]? reasons, CancellationToken cancellationToken)
    {
        Questions.Enqueue(new ScopeQuestion(call.Site.Name, call.Originator.ContactId, [.. scopes.Select(scope => $"{scope.Scope.Name}/{scope.Key.Value}")], maxAge));
        await WaitAsync(cancellationToken);
        return [.. scopes.Select(scope =>
        {
            var name = $"{scope.Scope.Name}/{scope.Key.Value}";
            if (IsDown || name == Unclear || (HoldScopes && call.Kind == CallKind.Stream)) return ScopeAnswer.Unknown;
            return IsRefused(call.Originator.ContactId, name) || IsRefused(null, name) || IsRefused(null, $"{call.Site.Name}:{name}") ? ScopeAnswer.Refused : ScopeAnswer.Allowed;
        })];
    }

    public Task<(Guid Id, bool MayReuse)?> FindSingleAsync(CallState call, JobStart start, Portaqor.Files.StoredFile? file, TimeSpan maxAge, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public async Task<IReadOnlyList<(ScopeAnswer Answer, SiteRuntime? Site)>> DecideManyAsync(
        CallState call, IReadOnlyList<Guid> jobIds, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        await WaitAsync(cancellationToken);
        return [.. jobIds.Select(id => IsDown ? (ScopeAnswer.Unknown, null)
            : _jobs.TryGetValue(id, out var job) && job.Site == call.Site.Name && job.Owner == OriginatorText.Of(call) ? (ScopeAnswer.Allowed, call.Site)
            : (ScopeAnswer.Refused, (SiteRuntime?)null))];
    }

    public async Task<Decision> DecideAsync(AccessRequest request, CancellationToken cancellationToken)
    {
        await WaitAsync(cancellationToken);
        if (IsDown || (HoldContact && request.Call.Kind == CallKind.Stream)) throw new PortaqorException(ErrorCode.Unavailable, "Dataverse does not answer.");
        var authorization = new AuthorizationInfo("signed in", Roles.GetValueOrDefault(request.Call.Originator.ContactId ?? Guid.Empty) ?? []);
        return IsRefused(request.Call.Originator.ContactId, null) ? Decision.Denied(authorization, "The contact is inactive.") : Decision.Allowed(authorization);
    }

    public Task<JobView> FindAsync(CallState call, Guid jobId, JobAction action, string? input, TimeSpan maxAge, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CheckedUpdate> CheckUpdateAsync(CallState call, DataRules rules, CheckedRow row, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<CreateAnswer>> CheckCreatesAsync(
        CallState call, DataRules rules, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CheckedRow> CheckDeleteAsync(CallState call, DataRules rules, CheckedRow row, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CheckedLink> CheckLinkAsync(CallState call, DataRules rules, CheckedRow row, string relationship, Guid otherId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public void AccessChanged(EnvironmentRuntime environment, string table, Guid? id, IReadOnlyCollection<string>? names) { }

    public Task<IReadOnlyList<string>> ExplainAsync(AccessRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task CheckStampAsync(CallState call, DataRules rules, string table, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<string>> ExplainOperationAsync(AccessRequest request, AccessRequest? notes, string notAsked, string? updates, CancellationToken cancellationToken) => throw new NotSupportedException();

    private bool IsRefused(Guid? contact, string? scope) => _refused.ContainsKey($"{contact}|{scope}");

    private async Task WaitAsync(CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        if (Error is { } error) throw error;
    }
}
