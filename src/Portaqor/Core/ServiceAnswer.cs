using System.Globalization;
using System.Net;

namespace Portaqor;

/// <summary>How an action handles an unsuccessful service response.</summary>
public enum ServiceFailure
{
    /// <summary>Use the built-in status mapping.</summary>
    Default,
    /// <summary>End the job without another attempt.</summary>
    Permanent,
    /// <summary>Try again later without counting a failed attempt.</summary>
    Temporary,
    /// <summary>Count a failed attempt against the job's budget.</summary>
    Counted,
}

/// <summary>What the answer of an outside service means for the work that asked it.</summary>
public static class ServiceAnswer
{
    private static readonly TimeSpan LongestWait = TimeSpan.FromDays(1);

    /// <summary>
    /// Returns the answer when the service accepted the request. Otherwise it disposes the answer and throws what fits the status, so that a job does not
    /// send again what the service will never accept:
    /// <list type="bullet">
    /// <item>408, 429, 502, 503 and 504 are temporary. The job tries again later, and this counts as no failure.</item>
    /// <item>500 and the codes from 505 count as a failure. The job runs again until its attempts are used up.</item>
    /// <item>3xx, 501 and every other 4xx end the job at once.</item>
    /// </list>
    /// The exception has only <paramref name="action"/> and the status code. What the service wrote, its address and the request stay out of the log and
    /// out of the database.
    /// </summary>
    /// <param name="response">The answer of a client from <see cref="PortaqorContext.Service"/>.</param>
    /// <param name="action">What was asked for, such as <c>Ship order</c>. It is stored and logged, so it must be a fixed text without data.</param>
    public static HttpResponseMessage EnsureAccepted(this HttpResponseMessage response, string action) =>
        EnsureAccepted(response, action, static _ => ServiceFailure.Default);

    /// <summary>
    /// Classifies unsuccessful responses for this action by status. The callback never gets the body, address or headers.
    /// Use <see cref="ServiceFailure.Default"/> for the usual classification. Successes pass through unchanged.
    /// </summary>
    public static HttpResponseMessage EnsureAccepted(this HttpResponseMessage response, string action, Func<HttpStatusCode, ServiceFailure> classify)
    {
        ArgumentNullException.ThrowIfNull(classify);
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        if (response.IsSuccessStatusCode) return response;
        var message = string.Create(CultureInfo.InvariantCulture, $"{action}: the service answered {(int)response.StatusCode}.");
        var retryAfter = RetryAfter(response);
        var status = response.StatusCode;
        // Nobody reads it any more, and it holds one of the parallel calls of the service.
        response.Dispose();
        var failure = classify(status);
        if (failure == ServiceFailure.Default) failure = status switch
        {
            // A client of Portaqor reports 429, 502, 503 and 504 itself, so these get here only from another client.
            HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                or HttpStatusCode.RequestTimeout => ServiceFailure.Temporary,
            HttpStatusCode.NotImplemented => ServiceFailure.Permanent,
            >= HttpStatusCode.InternalServerError => ServiceFailure.Counted,
            _ => ServiceFailure.Permanent,
        };
        throw failure switch
        {
            ServiceFailure.Temporary => new PortaqorException(ErrorCode.Unavailable, message) { RetryAfter = retryAfter },
            ServiceFailure.Permanent => new PermanentJobException(message),
            ServiceFailure.Counted => new PortaqorException(ErrorCode.Failed, message),
            _ => new ArgumentOutOfRangeException(nameof(classify)),
        };
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var wait = response.Headers.RetryAfter is not { } header ? null : header.Delta ?? header.Date - DateTimeOffset.UtcNow;
        return wait is { } value ? TimeSpan.FromTicks(Math.Clamp(value.Ticks, 0, LongestWait.Ticks)) : null;
    }
}
