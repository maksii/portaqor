using Portaqor.Calls;
using Portaqor.Storage;

namespace Portaqor.Rift;

/// <summary>Makes the members of a context that reach other systems. Singleton.</summary>
internal interface IOutboundFactory
{
    /// <summary>
    /// Writes one job of the type <c>webhook:{endpoint}</c> for each receiver through <see cref="CallState.SaveAsync"/>. Nothing is sent
    /// before the commit.
    /// </summary>
    IWebhooks CreateWebhooks(CallState call);

    /// <summary>
    /// A client for a registered service. Every request passes the gate and is measured. It counts as an effect unless it is GET, HEAD or a
    /// registered question (<see cref="ServiceBuilder.Asks"/>), or the call is a check (<see cref="CallState.IsCheck"/>): asking a CAPTCHA provider by
    /// POST changes nothing.
    /// An unknown name throws <see cref="InvalidOperationException"/>. The handler may dispose the client or not.
    /// </summary>
    HttpClient CreateClient(CallState call, string service);
}

/// <summary>
/// What staff can do with outgoing webhooks. Singleton. Like <see cref="Traverse.IJobControl"/>: the caller checks the role and writes the audit in
/// the same unit of work, and the commit throws <see cref="ErrorCode.Conflict"/> when the state does not allow the action.
/// </summary>
internal interface IDeliveryControl
{
    /// <summary>
    /// Adds a new job that sends a delivery again with the same message ID. It reads the delivery first; one that does not exist throws
    /// <see cref="ErrorCode.Conflict"/>, and one that still runs is a conflict at the commit.
    /// </summary>
    Task<(Guid JobId, string Reference)> SendAgainAsync(UnitOfWork work, Guid deliveryId, CancellationToken cancellationToken);

    /// <summary>Ends the pause of a receiver that failed too often. A receiver that is not paused is a conflict.</summary>
    /// <remarks><c>by</c>: <c>staff:{object ID}</c>.</remarks>
    void Resume(UnitOfWork work, Configuration.SiteRuntime site, string endpoint, string by);

    /// <summary>Holds the messages of a receiver, for example while it is repaired. A receiver that is paused already is a conflict.</summary>
    void Pause(UnitOfWork work, Configuration.SiteRuntime site, string endpoint, string by);
}
