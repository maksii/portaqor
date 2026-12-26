using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Sigil;

/// <summary>
/// Tells staff in time that a portal's certificate must be replaced: before a pinned key ends, and when the portal publishes a key that is not
/// pinned. It only warns. A key is never taken over from the network, because whoever controls that answer could then sign in as anybody.
/// </summary>
internal sealed partial class PortalKeyWatch(PortaqorSettings settings, SiteRegistry sites, PortalKeys keys, Notices notices, StartupState state, TimeProvider time,
    IEnumerable<IExpiryWatch> others, ILogger<PortalKeyWatch> logger)
    : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(1);

    // The address is the configured one of the portal and nothing else, so there are no redirects.
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5), PooledConnectionLifetime = TimeSpan.FromMinutes(1),
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = PublicKeyFile.MaxLength,
    };

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await state.WaitUntilReadyAsync(stoppingToken);
            using var timer = new PeriodicTimer(Every, time);
            do
            {
                try
                {
                    // Certificates and keys of other modules that end on a date. Workers use some of them too.
                    foreach (var other in others) other.Look();
                    // Only an instance that answers pages reads tokens.
                    if (settings.Workers.Api) await Task.WhenAll(sites.Sites.Select(site => LookAsync(site, stoppingToken)));
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    // The next round comes. Left alone, the failure would end the watch, and with it the whole host.
                    LogFailed(logger, exception.GetType().Name);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The service stops.
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Keys and certificates could not be looked at: {Error}")]
    private static partial void LogFailed(ILogger logger, string error);

    private async Task LookAsync(SiteRuntime site, CancellationToken cancellationToken)
    {
        var published = await PublishedAsync(site, cancellationToken);
        var ends = keys.Warnings(site);
        notices.Set(PortalKeys.Source(site), published is null ? ends : [.. ends, published], site.Environment, site);
    }

    /// <summary>Null when the portal publishes a pinned key.</summary>
    private async Task<string?> PublishedAsync(SiteRuntime site, CancellationToken cancellationToken)
    {
        var address = new Uri(new Uri(site.Settings.Origins[0]), "/_services/auth/publickey");
        string fingerprint;
        try
        {
            using var response = await _http.GetAsync(address, cancellationToken);
            if (!response.IsSuccessStatusCode) return Unread($"status {(int)response.StatusCode}");
            fingerprint = PublicKeyFile.Fingerprint(PublicKeyFile.Read(await response.Content.ReadAsStringAsync(cancellationToken)).Key);
        }
        catch (FormatException exception)
        {
            return Unread($"the answer {exception.Message}");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Unread(exception is HttpRequestException { HttpRequestError: not HttpRequestError.Unknown and var error } ? $"{error}" : "no answer");
        }

        if (keys.Of(site).Any(key => key.Fingerprint == fingerprint)) return null;
        return $"The portal publishes a key that is not pinned (SHA-256 {fingerprint}). Nobody can sign in as soon as the portal signs with it. "
            + $"Compare it with the portal's certificate and add it to {site.Settings.Path}:PublicKeys.";

        // A private portal refuses this to everybody, so it is no error.
        string Unread(string reason) => $"The public key at {address} could not be read ({reason}), so a replaced certificate would not be noticed here.";
    }
}
