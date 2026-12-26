namespace Portaqor;

/// <summary>The one table of status, wire code and title for each <see cref="ErrorCode"/>.</summary>
internal static class ErrorCodes
{
    /// <summary>Status 200: the work was done before, and its result is not repeated.</summary>
    public const string AlreadyDone = "already_done";

    public static (int Status, string Code, string Title) Describe(ErrorCode code) => code switch
    {
        ErrorCode.Invalid => (400, "invalid", "Bad Request"),
        ErrorCode.SignIn => (401, "sign_in", "Unauthorized"),
        ErrorCode.Denied => (403, "denied", "Forbidden"),
        ErrorCode.Conflict => (409, "conflict", "Conflict"),
        ErrorCode.InProgress => (409, "in_progress", "Conflict"),
        ErrorCode.OutcomeUnknown => (409, "outcome_unknown", "Conflict"),
        ErrorCode.TooLarge => (413, "too_large", "Content Too Large"),
        ErrorCode.WrongType => (415, "wrong_type", "Unsupported Media Type"),
        ErrorCode.KeyReused => (422, "key_reused", "Unprocessable Content"),
        ErrorCode.Limited => (429, "limited", "Too Many Requests"),
        ErrorCode.Failed => (500, "failed", "Internal Server Error"),
        ErrorCode.Unavailable => (503, "unavailable", "Service Unavailable"),
        _ => throw new ArgumentOutOfRangeException(nameof(code)),
    };

    /// <summary>The code as pages, jobs and bulk results show it.</summary>
    public static string Text(ErrorCode code) => Describe(code).Code;
}
