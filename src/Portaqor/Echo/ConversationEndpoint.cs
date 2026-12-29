using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Pipeline;
using Portaqor.Storage;
using Portaqor.Threshold;

namespace Portaqor.Echo;

internal sealed record ConversationRequest(
    string Scope, string Key, string Action, Guid[]? Viewers = null, Guid? Id = null, Guid? Request = null, UncheckedJson? Data = null, long? Through = null,
    Guid? Revision = null, Guid? SeenAs = null)
{
    public byte[]? Validate(ConversationDefinition definition, ConversationOptions options, IServiceProvider services)
    {
        CheckPermission(options);
        CheckFields();
        if (Data is null) return null;
        var data = definition.Message.Write(definition.Message.Read(Data.Utf8, services));
        if (data.Length > options.MaxMessageBytes) throw PortaqorException.InvalidField("data", $"A message takes at most {options.MaxMessageBytes} bytes.");
        return data;
    }

    private void CheckPermission(ConversationOptions options)
    {
        if ((Viewers is not null && options.Audience == ConversationAudience.EveryoneOnly) ||
            (Viewers is null && options.Audience == ConversationAudience.PrivateOnly && Action != "read") ||
            (Action == "mark" && !options.TrackUnread) || (Action == "end" && options.End == ConversationEnd.Automatic))
            throw new PortaqorException(ErrorCode.Denied, "This action is not available here.");
    }

    private void CheckFields()
    {
        if (Viewers is { } refs && (refs.Length is < 1 or > 20 || refs.Contains(Guid.Empty) || refs.Distinct().Count() != refs.Length))
            throw PortaqorException.InvalidField("viewers", "Give 1 to 20 distinct viewer references, or leave viewers out for everybody.");
        if (Id == Guid.Empty || Request == Guid.Empty || (Action, Id, Request, Data, Through) is not
            (("read" or "open", null, null, null, null) or ("send", { }, { }, { }, null) or ("mark", { }, null, null, >= 0) or ("end", { }, null, null, null)))
            throw PortaqorException.InvalidField("action", "Use read, open, send, mark or end with its fields.");
        if ((Revision is not null || SeenAs is not null) && (Action != "read" || Revision is null || SeenAs is null || Revision == Guid.Empty || SeenAs == Guid.Empty))
            throw PortaqorException.InvalidField("revision", "Only a read accepts revision and seenAs together.");
    }
}

/// <summary>
/// No stream event, request result or notification contains a conversation or even announces one. The page asks for its own
/// snapshot. Like setting presence details, each call needs both a current grant and an existing lease on this site.
/// </summary>
internal sealed class ConversationEndpoint(
    IPageEdge edge, TopicQuestions questions, Registrations registrations, IDatabase database, TimeProvider time) : IEndpointModule
{
    private sealed record UnreadRequest(string Scope, string Key);

    private static readonly InputContract Input = new(typeof(ConversationRequest));
    private static readonly InputContract Unread = new(typeof(UnreadRequest));

    public void Map(IEndpointRouteBuilder endpoints)
    {
        // The page edge resolves the site for both actions before reading the body.
        var pages = endpoints.MapGroup("/v1/{site}");
        var route = new PageRoute(CallKind.Stream, "conversation");
        pages.MapPost("/conversation", http => edge.RunAsync(http, route, (caller, token) => AnswerAsync(caller, false, token)));
        // A separate allowance keeps checking badges from consuming the ability to send.
        var unread = new PageRoute(CallKind.Stream, "conversation-unread");
        pages.MapPost("/conversation/unread", http => edge.RunAsync(http, unread, (caller, token) => AnswerAsync(caller, true, token)));
    }

    private async Task AnswerAsync(PageCaller caller, bool summary, CancellationToken cancellationToken)
    {
        var call = caller.Call;
        if (call.Originator is not { Kind: OriginatorKind.Contact, ContactId: { } contact })
            throw new PortaqorException(ErrorCode.Denied, "Only signed-in contacts can talk.");
        var input = await caller.ReadAsync(summary ? Unread : Input, cancellationToken);
        var request = input is UnreadRequest only ? new ConversationRequest(only.Scope, only.Key, "read") : (ConversationRequest)input;
        var (definition, options, started) = await AuthorizeAsync(call, request, summary, cancellationToken);
        var data = request.Validate(definition, options, call.Services);
        byte[] answer;
        try
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            var store = new ConversationStore(connection, call.Site, contact, request, definition, options);
            if (summary)
            {
                answer = await store.ReadUnreadAsync(cancellationToken);
                Keep(caller.Http, answer.Length);
            }
            else if (request.Action == "read" && await store.TryReadAsync(cancellationToken) is { } snapshot)
            {
                answer = snapshot;
                Keep(caller.Http, answer.Length);
            }
            else
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                answer = await store.ApplyAsync(data, cancellationToken);
                CheckAge(caller, started);
                Keep(caller.Http, answer.Length);
                await transaction.CommitAsync(cancellationToken);
            }
        }
        catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }

        CheckAge(caller, started);
        caller.Http.Response.ContentType = "application/json";
        await caller.Http.Response.Body.WriteAsync(answer, cancellationToken);
    }

    private async Task<(ConversationDefinition Definition, ConversationOptions Options, long Started)> AuthorizeAsync(
        CallState call, ConversationRequest request, bool summary, CancellationToken cancellationToken)
    {
        if (!registrations.Scopes.TryGetValue(request.Scope, out var scope) || scope.Conversation is not { } definition ||
            !scope.IsOn(call.Site) || !Names.IsScopeKey(request.Key) || !scope.Accepts(new ScopeKey(request.Key)))
            throw new PortaqorException(ErrorCode.Denied, "No conversations here.");

        var started = time.GetTimestamp();
        var answers = await questions.AskAsync(call, [Question.AboutContact, Question.AboutScope(scope, new ScopeKey(request.Key))], TimeSpan.FromSeconds(10), cancellationToken);
        if (answers.Values.Any(a => a.Answer == ScopeAnswer.Refused)) throw new PortaqorException(ErrorCode.Denied, "The contact may not follow this scope.");
        if (answers.Count != 2 || answers.Values.Any(a => a.Answer != ScopeAnswer.Allowed))
            throw new PortaqorException(ErrorCode.Unavailable, "Access could not be checked.") { RetryAfter = TimeSpan.FromSeconds(5) };
        var options = definition.Choose is { } choose
            ? choose(new ConversationAddress(call.Site.Environment.Name, call.Site.Name, scope.Name, request.Key))
            : definition.Options;
        if (options is null || (summary && !options.TrackUnread) || options.Problem(definition.Keep, definition.Idle) is not null)
            throw new PortaqorException(ErrorCode.Denied, "No conversations here.");
        return (definition, options, started);
    }

    private static void Keep(HttpContext http, int size)
    {
        if (http.Features.Get<AnswerBody>()?.TryKeep(size) == false)
            throw new PortaqorException(ErrorCode.Unavailable, "No room for the conversation.") { RetryAfter = TimeSpan.FromSeconds(1) };
    }

    private void CheckAge(PageCaller caller, long started)
    {
        if (caller.ExpiresAt is { } end && time.GetUtcNow() >= end)
            throw new PortaqorException(ErrorCode.SignIn, "The sign-in expired during the request.");
        if (time.GetElapsedTime(started) >= LiveStreams.MostAge)
            throw new PortaqorException(ErrorCode.Unavailable, "The access check expired.") { RetryAfter = TimeSpan.FromSeconds(1) };
    }
}
