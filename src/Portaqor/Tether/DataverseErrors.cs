using System.Collections.Frozen;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Portaqor.Tether;

/// <summary>What went wrong with one request.</summary>
/// <param name="Code">For the caller.</param>
/// <param name="NothingDone">Dataverse said that it did nothing, or never got the request. Then a write can be sent again.</param>
/// <param name="IsPassing">A repetition can help.</param>
/// <param name="Status">Null without an answer.</param>
/// <param name="ErrorNumber">Such as <c>0x80040217</c>.</param>
/// <param name="Text">Text of Dataverse. It can contain values.</param>
/// <param name="Cause">When there was no answer.</param>
internal sealed partial record DataverseProblem(
    ErrorCode Code, bool NothingDone, bool IsPassing, HttpStatusCode? Status = null, string? ErrorNumber = null, string? Text = null, Exception? Cause = null)
{
    /// <summary>The syntax or size of the query is at fault, although the status is 500.</summary>
    private const string QueryError = "0x80044150";

    /// <summary>The marker of change tracking is too old. Everything must be read again.</summary>
    public const string ExpiredMarker = "0x80044352";

    /// <summary>A row does not exist, or not for this user.</summary>
    public const string NotFound = "0x80040217";

    /// <summary>The message is only for tables whose rows have an owner.</summary>
    public const string NotUserOwned = "0x80040800";

    /// <summary>The directory object of <c>RetrieveAadUserRoles</c> is not known.</summary>
    public const string UnknownDirectoryObject = "0x80041d28";

    /// <summary>
    /// Dataverse does not let the application user act as the user of a contact. It lacks <c>prvActOnBehalfOfAnotherUser</c> (the first) or
    /// <c>prvPortalApplication</c>.
    /// </summary>
    private static readonly FrozenSet<string> CannotAct = Set("8004a110", "8004d24b");

    /// <summary>A role is missing: a mistake of the configuration that no other request can get around.</summary>
    public const string ActingRefused =
        "Dataverse does not let the application user act as the user of a contact. Give it the role 'Portaqor Act For Contacts' of the solution "
        + "(prvActOnBehalfOfAnotherUser and prvPortalApplication).";

    public static bool IsActingRefused(string? errorNumber) => errorNumber is not null && CannotAct.Contains(errorNumber);

    /// <summary>A row with this ID or key exists. The last one comes from the bulk messages.</summary>
    private static readonly FrozenSet<string> Duplicates = Set("80040237", "80060892", "80040333", "80073002");

    public static bool IsDuplicate(string? errorNumber) => errorNumber is not null && Duplicates.Contains(errorNumber);

    /// <summary>Overload and short faults, whatever the status is.</summary>
    private static readonly FrozenSet<string> Passing = Set(
        "80072321", "80072322", "80072326", "80048544", "80048644", "80048744", "80048745", "80050544",
        "80044151", "80048564", "80048559", "80048553", "80071154", "80072324", "80072327", "80044358", "8004a104");

    /// <summary>
    /// A plug-in or a synchronous workflow stopped the request. The numbers are <c>IsvAborted</c> and those that it gets with a status of its own
    /// choice. With a status above 500 it reports a fault and no refusal.
    /// </summary>
    private static readonly FrozenSet<string> Aborted =
        Set("80040265", "80048d02", "80048d06", "80048d08", "80048d09", "80048d0a", "80048d0b", "80048d0c", "80048d0d", "80048d11");

    /// <summary><c>IsvUnExpected</c>: the plug-in threw something else than a refusal.</summary>
    private const string Crashed = "0x80040224";

    /// <summary>
    /// The business logic stopped the request. With the status 500 a crash of a plug-in counts too: it is no outage, and work that waits for the end
    /// of one would wait for ever.
    /// </summary>
    private bool IsRefusal => ErrorNumber is not null && Status is { } status
        && (((int)status is >= 400 and <= 500 && Aborted.Contains(ErrorNumber)) || (status is HttpStatusCode.InternalServerError && ErrorNumber == Crashed));

    /// <summary>Only numbers can be printed. A malformed code can repeat values just like the message.</summary>
    public string? DiagnosticNumber => ErrorNumber is { } number && Number().IsMatch(number) ? number : null;

    /// <summary>What the header <c>Retry-After</c> asked for.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Such as <c>prvReadAccount</c>, when a right of a user is missing. It names no person and no row.</summary>
    private string? MissingPrivilege => Status is HttpStatusCode.Forbidden && Text is not null && Privilege().Match(Text) is { Success: true } match ? match.Value : null;

    /// <summary>Nobody answered, or the answer cannot be used.</summary>
    public static DataverseProblem NoAnswer(Exception? cause, bool neverSent = false) => new(ErrorCode.Unavailable, neverSent, true, Cause: cause);

    /// <summary>Reads an error answer. Null when the status is a success.</summary>
    public static DataverseProblem? Read(HttpStatusCode status, JsonElement? json)
    {
        if ((int)status is >= 200 and < 300) return null;
        var (number, text) = ReadError(json);
        // Only an answer of Dataverse itself proves that nothing was done. A gateway knows only that it got none.
        var itself = number is not null;
        if (number == QueryError) return new(ErrorCode.Failed, true, false, status, number, text);
        if (IsDuplicate(number)) return new(ErrorCode.Conflict, true, false, status, number, text);
        if (number is not null && Passing.Contains(number))
            return new(ErrorCode.Unavailable, (int)status is < 500 or 503, true, status, number, text);
        // Never an answer with the rights of the application instead.
        if (status is HttpStatusCode.Forbidden && IsActingRefused(number)) return new(ErrorCode.Unavailable, true, false, status, number, text);
        var problem = new DataverseProblem(ErrorCode.Invalid, true, false, status, number, text);
        // Business logic says no to what was sent. Who it is for stays the business of the status.
        if (problem.IsRefusal && status is not (HttpStatusCode.Forbidden or HttpStatusCode.NotFound)) return problem;
        return status switch
        {
            HttpStatusCode.Unauthorized => new(ErrorCode.Unavailable, true, false, status, number, text),
            HttpStatusCode.Forbidden or HttpStatusCode.NotFound => new(ErrorCode.Denied, true, false, status, number, text),
            HttpStatusCode.PreconditionFailed => new(ErrorCode.Conflict, true, false, status, number, text),
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => new(ErrorCode.Unavailable, itself, true, status, number, text),
            HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout => new(ErrorCode.Unavailable, false, true, status, number, text),
            >= HttpStatusCode.InternalServerError => new(status is HttpStatusCode.NotImplemented ? ErrorCode.Failed : ErrorCode.Unavailable, false, false, status, number, text),
            >= HttpStatusCode.BadRequest => new(ErrorCode.Failed, true, false, status, number, text),
            _ => new(ErrorCode.Failed, false, false, status, number, text),
        };
    }

    /// <summary>
    /// The exception for the caller. Its message goes to the log and has no text of Dataverse. What a plug-in says when it refuses is only
    /// in <see cref="PortaqorException.PlugInMessage"/>, for the handler; detailed logging has it like every other error text.
    /// </summary>
    public PortaqorException ToException(DataverseRequest request, bool mayBeDone, TimeSpan? retryAfter = null)
    {
        var what = $"{request.Effect ?? "question"} ({request.Table})";
        var message = Status is null ? $"Dataverse did not answer: {what}."
            : $"Dataverse answered {(int)Status}{(DiagnosticNumber is { } number ? $" {number}" : "")}: {what}."
                + (MissingPrivilege is { } privilege ? $" The user lacks {privilege}." : "")
                + (IsActingRefused(ErrorNumber) ? $" {ActingRefused}" : "")
                + (IsRefusal ? " A plug-in or workflow refused it. To see what it said, switch on detailed logging for the contact or the operation and repeat." : "");
        return new PortaqorException(Code, message, new DataverseException(Status, ErrorNumber, message, mayBeDone && request.Effect is not null, Cause))
        {
            PlugInMessage = IsRefusal ? Text : null,
            RetryAfter = Code is ErrorCode.Unavailable ? retryAfter ?? RetryAfter ?? TimeSpan.FromSeconds(5) : null,
        };
    }

    /// <summary>The usual form is <c>error</c>. An unknown caller ID gives only <c>_error</c>.</summary>
    private static (string? Number, string? Text) ReadError(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Object } root) return default;
        return root.TryGetProperty("error"u8, out var error) ? (Member(error, "code"), Member(error, "message"))
            : root.TryGetProperty("_error"u8, out error) ? (Member(error, "Code"), Member(error, "Description"))
            : default;

#pragma warning disable CA1308 // The numbers are hexadecimal, and the sets here are in lower case.
        static string? Member(JsonElement parent, string name) =>
            parent.ValueKind is JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String
                ? name.EndsWith("ode", StringComparison.Ordinal) ? value.GetString()!.ToLowerInvariant() : value.GetString()
                : null;
#pragma warning restore CA1308
    }

    private static FrozenSet<string> Set(params string[] numbers) => numbers.Select(number => $"0x{number}").ToFrozenSet(StringComparer.Ordinal);

    [GeneratedRegex(@"\A(?:0x[0-9a-f]{8}|-?[0-9]{1,10})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    [GeneratedRegex(@"\bprv[A-Za-z0-9_]{1,120}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Privilege();
}
