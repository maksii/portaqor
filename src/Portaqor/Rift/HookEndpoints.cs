using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Pipeline;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.Threshold;

namespace Portaqor.Rift;

/// <summary>
/// The address for calls of other systems: check, store, acknowledge. The work follows as a job. The site comes from the registration and never
/// from the call, and no contact is signed in here.
/// </summary>
internal sealed partial class HookEndpoints : IEndpointModule
{
    private const int LongestId = 200;
    private const int UnknownBodyKb = 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);

    private readonly Registrations _registrations;
    private readonly StartupState _startup;
    private readonly CallerVerifier _verifier;
    private readonly HookBodies _bodies;
    private readonly EventStore _store;
    private readonly IApplicationConnection _dataverse;
    private readonly IAccessControl _access;
    private readonly IRequestJournal _journal;
    private readonly IRedactor _redactor;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly FrozenDictionary<string, CallerPace> _paces;

    public HookEndpoints(
        Registrations registrations, StartupState startup, CallerVerifier verifier, HookBodies bodies, EventStore store, IApplicationConnection dataverse,
        IAccessControl access, IRequestJournal journal, IRedactor redactor, TimeProvider time, ILogger<HookEndpoints> logger)
    {
        (_registrations, _startup, _verifier, _bodies, _store) = (registrations, startup, verifier, bodies, store);
        (_dataverse, _journal, _redactor, _time, _logger) = (dataverse, journal, redactor, time, logger);
        _access = access;
        _paces = registrations.Callers.ToFrozenDictionary(entry => entry.Key, entry => new CallerPace(entry.Value.Settings.PerMinute, time), StringComparer.Ordinal);
    }

    public void Map(IEndpointRouteBuilder endpoints) => endpoints.MapPost("/v1/hooks/{caller}/{event}", ReceiveAsync);

    private async Task ReceiveAsync(HttpContext http)
    {
        var reference = Reference.New();
        PageHeaders.Protect(http.Response.Headers);
        // Who is called for is known from the address. So every line and every refusal names the caller and its site, also when nothing is proven.
        var caller = http.Request.RouteValues["caller"] is string name ? _registrations.Callers.GetValueOrDefault(name) : null;
        using var limit = new CancellationTokenSource(caller?.Settings.ReceiveTimeout ?? Patience, _time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, limit.Token);
        var site = caller?.Sites[0];
        using var scope = Scope(
            _logger, reference, site?.Environment.Name ?? "-", site?.Name ?? "-", caller?.Name ?? "unknown",
            KnownEvent(http.Request, caller),
            caller is null ? "unknown" : OriginatorText.Of(new Originator(OriginatorKind.System, Name: caller.Name)));
        var reading = new Reading();
        try
        {
            var first = await AuthenticateAsync(http.Request, caller, reference, reading, stop.Token);
            http.Response.StatusCode = StatusCodes.Status202Accepted;
            await http.Response.WriteAsJsonAsync(new Accepted(first), PortaqorJson.Plain, http.RequestAborted);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            // Nobody waits for the answer. The sender sends the event again, and what was stored is then a duplicate.
        }
        catch (HookRefusedException exception)
        {
            _journal.Refused(site, reference, exception.Reason, exception.Message, http.Connection.RemoteIpAddress, caller?.Name);
            await AnswerAsync(http, reference, exception.Answer, reading.Disclosure);
        }
        catch (Exception exception) when (reading.IsOfAnybody)
        {
            // Anybody can send a body in the name of any caller and leave it unfinished. That is not counted against the caller, whom staff would
            // then take for the sender, and it is no news for the log either.
            var failure = Meaning(exception);
            LogFailed(_logger, LogLevel.Information, reference, failure.Message);
            await AnswerAsync(http, reference, failure, reading.Disclosure);
        }
        catch (Exception exception)
        {
            var failure = Meaning(exception);
            // Staff see how often a sender is turned away, not only when its credential is wrong.
            if (caller is not null && failure.Code != ErrorCode.Failed)
            {
                var reason = failure.Code == ErrorCode.Unavailable ? RefusalReason.Unavailable : RefusalReason.Content;
                _journal.Refused(site, reference, reason, failure.Message, http.Connection.RemoteIpAddress, caller.Name);
            }

            var text = _redactor.Describe(failure);
            LogFailed(_logger, failure.Code == ErrorCode.Failed ? LogLevel.Error : LogLevel.Warning, reference, text);
            await AnswerAsync(http, reference, failure, reading.Disclosure);
        }
    }

    private static string KnownEvent(HttpRequest request, CallerDefinition? caller) =>
        request.RouteValues["event"] is string name && caller?.Events.ContainsKey(name) is true ? name : "unknown";

    private static PortaqorException Meaning(Exception exception) => exception switch
    {
        PortaqorException known => known,
        // It may be stored. The sender sends it again, and then it is a duplicate.
        CommitUnknownException or OperationCanceledException => new PortaqorException(ErrorCode.Unavailable, exception.Message, exception),
        BadHttpRequestException => new PortaqorException(ErrorCode.Invalid, "The request broke off.", exception),
        _ => new PortaqorException(ErrorCode.Failed, "The event could not be stored.", exception),
    };

    private async Task<string> AuthenticateAsync(HttpRequest request, CallerDefinition? caller, string reference, Reading reading, CancellationToken cancellationToken)
    {
        var most = BodyLimit(request, caller);
        var checkBody = await _verifier.CheckHeadersAsync(caller, request.Headers, cancellationToken);
        // A key or a token is checked by now. A signature is about the body, so until that is read the sender is anybody.
        (string, string)? stranger = caller?.SignIn.Kind is CallerSignInKind.ApiKey or CallerSignInKind.OAuth
            ? null
            : (caller!.Name, PublicCalls.Network(request.HttpContext.Connection.RemoteIpAddress));
        reading.IsOfAnybody = stranger is not null;
        return await _bodies.UseAsync(request, most, stranger, body =>
        {
            reading.IsOfAnybody = false;
            var proof = checkBody(body);
            if (request.RouteValues["event"] is not string @event || caller?.Events.GetValueOrDefault(@event) is not { } definition)
                throw new CallerRefusedException("The credential is right, and the event is not registered for this caller.");
            // Only a proven caller can learn that one event has stricter validation.
            reading.Disclosure = definition.FailureDisclosure;
            _paces[caller.Name].Count();
            if (definition.BodyLimit is { } limit && body.Length > limit) throw HookBodies.TooLarge(limit);
            return AcceptAsync(caller, definition, request, body, proof, reference, cancellationToken);
        }, cancellationToken);
    }

    private int BodyLimit(HttpRequest request, CallerDefinition? caller)
    {
        // A key in an address ends up in the logs of every proxy, so no address with a query works.
        if (request.QueryString.HasValue) throw new HookRefusedException(RefusalReason.QueryString, new PortaqorException(ErrorCode.Invalid, "The address has a query string."));
        if (!_startup.IsReady || (caller is not null && !_startup.IsChecked(caller.Sites[0].Environment)))
            throw new PortaqorException(ErrorCode.Unavailable, "The service or the environment of the caller is not ready.");
        if (request.Headers.ContentEncoding.Count > 0) throw new HookRefusedException(RefusalReason.ContentType, new PortaqorException(ErrorCode.WrongType, "The body has a Content-Encoding."));
        var most = (caller?.Settings.BodyKb ?? UnknownBodyKb) * 1024;
        if (request.ContentLength > most) throw HookBodies.TooLarge(most);
        return most;
    }

    private async Task<string> AcceptAsync(CallerDefinition caller, EventDefinition definition, HttpRequest request, ReadOnlyMemory<byte> body,
        CallerProof proof, string reference, CancellationToken cancellationToken)
    {
        var received = definition.IsDataverse ? await ReadDataverseAsync(caller, definition, body, request.HttpContext.RequestServices, cancellationToken) : ReadEvent(definition, request, body, proof);
        if (received is null)
        {
            if (caller.Settings.LogReceipts) LogOwnChange(_logger, caller.Name, definition.Name, reference);
            return reference;
        }

        var (first, isNew, takenBy) = await _store.StoreAsync(caller, received, reference, cancellationToken);
        if (caller.Settings.LogReceipts) LogReceived(_logger, caller.Name, definition.Name, first, isNew);
        if (takenBy is not null) LogOtherEvent(_logger, caller.Name, definition.Name, takenBy, first);
        return first;
    }

    private static IncomingEvent ReadEvent(EventDefinition definition, HttpRequest request, ReadOnlyMemory<byte> body, CallerProof proof)
    {
        var input = definition.Input.ReadLenient(body, request.HttpContext.RequestServices);
        var id = definition switch
        {
            { IdHeader: { } header } => CallerVerifier.Single(request.Headers, header),
            { IdField: { } field } => field(input),
            _ => proof.MessageId,
        };
        if (id is null || id.Length is 0 or > LongestId || id.Any(char.IsControl)) throw new PortaqorException(ErrorCode.Invalid, "The event has no ID with 1 to 200 characters.");
        byte[]? content = null;
        string? message = null;
        // Standard Webhooks signs the message ID. Other signatures prove only the signed bytes.
        if (proof.MessageId is { } own) message = $"id:{own}";
        else if (proof.SignedPrefix is { } prefix)
        {
            // Avoid a second copy of the entire request.
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(prefix);
            hash.AppendData(body.Span);
            var digest = hash.GetHashAndReset();
            message = $"body:{Convert.ToHexStringLower(digest)}";
            if (definition.IdHeader is not null)
            {
                // An unsigned header cannot distinguish events. Even an ID in the signed text could be another part of it, so remember the content too.
                if (Encoding.UTF8.GetString(prefix).Contains(id, StringComparison.Ordinal)) content = digest;
                else id = message;
            }
        }

        return new IncomingEvent(definition, id, definition.Input.Write(input), ContentHash: content, SignedMessage: message);
    }

    /// <summary>Null for a change that Portaqor made itself.</summary>
    private async Task<IncomingEvent?> ReadDataverseAsync(CallerDefinition caller, EventDefinition definition, ReadOnlyMemory<byte> body, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (definition.IsPlugin)
        {
            var plugin = (IDataversePluginEvent)definition.Input.Read(body, services);
            if (plugin.InitiatingUserId == Guid.Empty || plugin.RequestId == Guid.Empty || plugin.OrganizationId == Guid.Empty)
                throw new PortaqorException(ErrorCode.Invalid, "The plug-in request needs an organization, an initiator and a request ID.");
            var identity = await _dataverse.WhoAmIAsync(caller.Sites[0].Environment, cancellationToken);
            if (plugin.OrganizationId != identity.OrganizationId)
                throw new HookRefusedException(RefusalReason.Caller, new PortaqorException(ErrorCode.Denied, "The plug-in ran in another Dataverse organization."));
            return new IncomingEvent(definition, DataverseMessage.PluginId(plugin), definition.Input.Write(plugin));
        }
        var message = DataverseMessage.Read(body, definition);
        var own = await _dataverse.WhoAmIAsync(caller.Sites[0].Environment, cancellationToken);
        // A copy of the environment sends to this address as well, with the same key.
        if (message.OrganizationId != own.OrganizationId)
            throw new HookRefusedException(RefusalReason.Caller, new PortaqorException(ErrorCode.Denied, "The event comes from another Dataverse organization."));
        // Evict after authentication and organization checks, even for an own change or a duplicate delivery.
        if (message.Change is { } change) _access.AccessChanged(caller.Sites[0].Environment, change.Row.Table, change.Row.Id,
            change.Message == "Update" && change.Columns.Count > 0 ? change.Columns : null);
        if (definition.IgnoresOwnChanges && message.IsOwn(own)) return null;
        var input = message.Change ?? definition.Input.ReadLenient(message.Parameters, services);
        return new IncomingEvent(definition, message.EventId, definition.Input.Write(input), message.Change?.Row is { Table: "contact", Id: var contact } ? contact : null);
    }

    private static async Task AnswerAsync(HttpContext http, string reference, PortaqorException exception, FailureDisclosure disclosure)
    {
        if (http.Response.HasStarted || http.RequestAborted.IsCancellationRequested) return;
        var error = new PageError(exception.Code, disclosure == FailureDisclosure.Full ? exception.Fields : null,
            exception.Code == ErrorCode.Unavailable ? exception.RetryAfter ?? Pause : null, PageFailure.Of(exception, disclosure));
        await ErrorMapper.WriteAsync(http.Response, error, reference, http.RequestAborted);
    }

    private static readonly Func<ILogger, string, string, string, string, string, string, IDisposable?> Scope =
        LoggerMessage.DefineScope<string, string, string, string, string, string>("Reference {Reference}, {Environment}/{Site}, caller {Caller}, event {Event}, {Originator}");

    [LoggerMessage(Level = LogLevel.Information, Message = "The caller {Caller} sent {Event}, reference {Reference}. New: {IsNew}.")]
    private static partial void LogReceived(ILogger logger, string caller, string @event, string reference, bool isNew);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The caller {Caller}: {Event} has the signed content of a message that was received as {Other}, reference {Reference}. It does nothing: the signature does not cover the address. A sender that means both needs a caller of its own for each.")]
    private static partial void LogOtherEvent(ILogger logger, string caller, string @event, string other, string reference);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The caller {Caller} sent {Event} about a change that Portaqor made itself, reference {Reference}.")]
    private static partial void LogOwnChange(ILogger logger, string caller, string @event, string reference);

    [LoggerMessage(Message = "An incoming call was not accepted, reference {Reference}: {Error}")]
    private static partial void LogFailed(ILogger logger, LogLevel level, string reference, string error);

    /// <summary>How far a call got.</summary>
    private sealed class Reading
    {
        /// <summary>The body is being read, and only it could prove who sends it.</summary>
        public bool IsOfAnybody { get; set; }

        public FailureDisclosure Disclosure { get; set; }
    }

    /// <remarks><c>Reference</c>: The same for a repeated event, so that a sender and staff speak of the same job.</remarks>
    private sealed record Accepted(string Reference);
}

/// <summary>
/// An incoming call is refused because of who sends it or how, before anybody reads what it says. Staff see how often. Every other failure is an
/// ordinary exception.
/// </summary>
internal class HookRefusedException(RefusalReason reason, PortaqorException answer) : Exception(answer.Message)
{
    public RefusalReason Reason { get; } = reason;

    public PortaqorException Answer { get; } = answer;
}

/// <summary>The credential is missing or wrong. All of them get the same answer, and the reason is for the log only.</summary>
internal sealed class CallerRefusedException(string reason) : HookRefusedException(RefusalReason.Caller, new PortaqorException(ErrorCode.SignIn, reason));

/// <summary>Counts the accepted calls of one caller in each minute, on this instance.</summary>
internal sealed class CallerPace(int most, TimeProvider time)
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private long _start = time.GetTimestamp();
    private int _count;

    /// <summary>
    /// Throws <see cref="ErrorCode.Unavailable"/> over the limit. Not <see cref="ErrorCode.Limited"/>: Dataverse sends again after 503 and never after 429.
    /// </summary>
    public void Count()
    {
        lock (_lock)
        {
            var passed = time.GetElapsedTime(_start);
            if (passed >= Minute) (_start, _count, passed) = (time.GetTimestamp(), 0, TimeSpan.Zero);
            if (_count >= most)
                throw new HookRefusedException(RefusalReason.Limit, new PortaqorException(ErrorCode.Unavailable, $"The caller sent more than {most} events in a minute.") { RetryAfter = Minute - passed });
            _count++;
        }
    }
}
