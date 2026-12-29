using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>Stands in for Threshold. A test decides about contacts and rows; the custom rules of public registrations are really asked.</summary>
internal sealed class FakeAccess : IAccessControl
{
    public Task<bool> MayCreateAsync(CallState call, string table, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) => throw new NotSupportedException();

    private int _questions;

    /// <summary>How many decisions were asked for.</summary>
    public int Questions => _questions;

    /// <summary>These contacts lost their role.</summary>
    public ConcurrentDictionary<Guid, bool> Refused { get; } = new();

    /// <summary>Rows by ID with their version. A row that is asked for and is not here does not exist.</summary>
    public ConcurrentDictionary<Guid, string> Rows { get; } = new();

    /// <summary>Dataverse does not answer.</summary>
    public bool IsDown { get; set; }

    public async Task<Decision> DecideAsync(AccessRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _questions);
        await Task.Yield();
        if (IsDown) throw new PortaqorException(ErrorCode.Unavailable, "Dataverse MARKED-TEXT does not answer.");
        var authorization = new AuthorizationInfo(request.Rules.Rule.ToString()!, []);
        if (request.Call.Originator.ContactId is { } contact && Refused.ContainsKey(contact)) return Decision.Denied(authorization, "The role is missing.");
        if (request.Rules.Rule is CustomRule custom)
        {
            var question = new AccessQuestion(request.Call.ForCheck(), new QuestionTarget(request.Rules.Table, request.Rules.Named, request.RecordId, Input: request.Input));
            var answer = await custom.Create(request.Call.Services).EvaluateAsync(question, cancellationToken);
            if (answer.Kind is AccessAnswerKind.Deny) return Decision.Denied(authorization, answer.Reason!);
        }

        if (request.RecordId is not { } id) return Decision.Allowed(authorization);
        return Rows.TryGetValue(id, out var version)
            ? Decision.Allowed(authorization, row: new CheckedRow(request.Rules.Table!, id, version, null!, 0, null!))
            : Decision.Denied(authorization, "No row fits.", noRow: true);
    }

    public Task<CheckedUpdate> CheckUpdateAsync(CallState call, DataRules rules, CheckedRow row, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<CreateAnswer>> CheckCreatesAsync(
        CallState call, DataRules rules, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CheckedRow> CheckDeleteAsync(CallState call, DataRules rules, CheckedRow row, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CheckedLink> CheckLinkAsync(CallState call, DataRules rules, CheckedRow row, string relationship, Guid otherId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<ScopeAnswer>> DecideScopesAsync(
        CallState call, IReadOnlyList<(ScopeDefinition Scope, ScopeKey Key)> scopes, TimeSpan maxAge, string?[]? reasons, CancellationToken cancellationToken) => throw new NotSupportedException();

    public void AccessChanged(EnvironmentRuntime environment, string table, Guid? id, IReadOnlyCollection<string>? names) { }

    public Task<IReadOnlyList<string>> ExplainAsync(AccessRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task CheckStampAsync(CallState call, DataRules rules, string table, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<string>> ExplainOperationAsync(AccessRequest request, AccessRequest? notes, string notAsked, string? updates, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>Keeps what Scry would log and store.</summary>
internal sealed class FakeJournal : IRequestJournal
{
    public ConcurrentQueue<(CallState Call, int? Status, string? Code, Exception? Error)> Calls { get; } = new();

    public void StreamLost(CallState call, ErrorCode code, RowReference? record, string reason) => throw new NotSupportedException();

    public ConcurrentQueue<(SiteRuntime? Site, string Reference, RefusalReason Reason, string? Detail, IPAddress? Address)> Refusals { get; } = new();

    public void Completed(CallState call, int? status, string? code, Exception? error) => Calls.Enqueue((call, status, code, error));

    public void Refused(SiteRuntime? site, string reference, RefusalReason reason, string? detail, IPAddress? address, string? caller = null) => Refusals.Enqueue((site, reference, reason, detail, address));
}

internal sealed class FakeSwitches : ILogSwitches
{
    public Guid? Detailed { get; set; }

    public bool IsDetailed(CallState call) => Detailed is { } contact && call.Originator.ContactId == contact;

    public void Add(UnitOfWork work, LogSwitch entry) => throw new NotSupportedException();

    public void End(UnitOfWork work, Guid id) => throw new NotSupportedException();
}

/// <summary>A pool of its own for one module, which can be reached or not as a test has planned.</summary>
internal sealed class KeyDatabase(string connection) : IDatabase, IDisposable
{
    private readonly ConcurrentQueue<bool> _plan = new();

    public NpgsqlDataSource Source { get; } = NpgsqlDataSource.Create(connection);

    public NpgsqlDataSource Unprepared => Source;

    public bool IsAvailable => true;

    /// <summary>Whether each of the next connections can be opened. All later ones can.</summary>
    public void Plan(params ReadOnlySpan<bool> plan)
    {
        foreach (var works in plan) _plan.Enqueue(works);
    }

    public ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken) => _plan.TryDequeue(out var works) && !works
        ? throw new PortaqorException(ErrorCode.Unavailable, "PostgreSQL is away.")
        : Source.OpenConnectionAsync(cancellationToken);

    public void Dispose() => Source.Dispose();
}
