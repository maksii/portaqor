using System.Globalization;
using System.Net;

namespace Portaqor;

/// <summary>What the answer of an outside service means for the work that asked it.</summary>
public static class ServiceAnswer
{
    private static readonly TimeSpan LongestWait = TimeSpan.FromDays(1);

    /// <summary>
    /// Returns the answer when the service accepted the request. Otherwise it disposes the answer and throws what fits the status, so that a job does not
    /// send again what the service will never accept:
    /// <list type="bullet">
    /// <item>408, 425, 429, 502, 503 and 504 are temporary. The job tries again later, and this counts as no failure.</item>
    /// <item>401, 500 and the other codes from 505 count as a failure. The job runs again until its attempts are used up.</item>
    /// <item>3xx, 501 and every other 4xx end the job at once.</item>
    /// </list>
    /// The exception has only <paramref name="action"/> and the status code. What the service wrote, its address and the request stay out of the log and
    /// out of the database.
    /// </summary>
    /// <param name="response">The answer of a client from <see cref="PortaqorContext.Service"/>.</param>
    /// <param name="action">What was asked for, such as <c>Ship order</c>. It is stored and logged, so it must be a fixed text without data.</param>
    public static HttpResponseMessage EnsureAccepted(this HttpResponseMessage response, string action)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        if (response.IsSuccessStatusCode) return response;
        var message = string.Create(CultureInfo.InvariantCulture, $"{action}: the service answered {(int)response.StatusCode}.");
        var retryAfter = RetryAfter(response);
        var status = response.StatusCode;
        // Nobody reads it any more, and it holds one of the parallel calls of the service.
        response.Dispose();
        throw status switch
        {
            // A client of Portaqor reports 429, 502, 503 and 504 itself, so these get here only from another client.
            HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                or HttpStatusCode.RequestTimeout or (HttpStatusCode)425 => new PortaqorException(ErrorCode.Unavailable, message) { RetryAfter = retryAfter },
            // The credential of the host is wrong or has ended. A replaced one works at once, but nobody may wait for that for ever.
            HttpStatusCode.Unauthorized => new PortaqorException(ErrorCode.Failed, message),
            HttpStatusCode.NotImplemented => new PermanentJobException(message),
            >= HttpStatusCode.InternalServerError => new PortaqorException(ErrorCode.Failed, message),
            _ => new PermanentJobException(message),
        };
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var wait = response.Headers.RetryAfter is not { } header ? null : header.Delta ?? header.Date - DateTimeOffset.UtcNow;
        return wait is { } value ? TimeSpan.FromTicks(Math.Clamp(value.Ticks, 0, LongestWait.Ticks)) : null;
    }
}
