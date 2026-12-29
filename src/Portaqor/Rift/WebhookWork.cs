using System.Collections.Frozen;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Rift;

/// <summary>Sends outgoing webhooks: one attempt of a job sends once. Singleton.</summary>
internal sealed partial class WebhookWork : IWorkSource, IDisposable
{
    /// <summary>With ten attempts the last comes 71 hours and 35 minutes after the first.</summary>
    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(5), TimeSpan.FromHours(10),
        TimeSpan.FromHours(14), TimeSpan.FromHours(20), TimeSpan.FromHours(20),
    ];

    private const string Load = """
        SELECT d.body, e.paused_at IS NOT NULL, j.created_at < now() - $4::interval, d.event_type
          FROM portaqor.webhook_delivery d
          JOIN portaqor.job j ON j.id = d.job_id
          LEFT JOIN portaqor.webhook_endpoint e ON e.environment = d.environment AND e.site = d.site AND e.name = d.endpoint
         WHERE d.id = $1 AND d.job_id = $2 AND d.environment = j.environment AND d.site = j.site AND d.endpoint = $3
        """;

    private const string Tried = """
        UPDATE portaqor.webhook_delivery
           SET tries = tries + 1, last_status = $2, last_error = $3, last_try_at = clock_timestamp()
         WHERE id = $1
        """;

    // A healthy endpoint writes nothing here, so its deliveries do not wait for each other.
    private const string Count = """
        INSERT INTO portaqor.webhook_endpoint AS e (environment, site, name, failures, failing_since)
        SELECT $1, $2, $3, CASE WHEN $4 THEN 0 ELSE 1 END, CASE WHEN NOT $4 THEN clock_timestamp() END
         WHERE NOT $4 OR EXISTS (SELECT 1 FROM portaqor.webhook_endpoint
                                  WHERE environment = $1 AND site = $2 AND name = $3 AND failures > 0)
        ON CONFLICT (environment, site, name) DO UPDATE
           SET failures = CASE WHEN $4 THEN 0 ELSE e.failures + 1 END,
               failing_since = CASE WHEN NOT $4 THEN coalesce(e.failing_since, excluded.failing_since) END,
               paused_at = CASE WHEN NOT $4 AND e.failures + 1 >= $5 AND e.failing_since <= clock_timestamp() - $6::interval
                                THEN coalesce(e.paused_at, clock_timestamp()) ELSE e.paused_at END
        RETURNING paused_at IS NOT NULL
        """;

    private readonly FrozenDictionary<string, HttpMessageInvoker> _connections;
    private readonly IDatabase _database;
    private readonly IRedactor _redactor;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    public WebhookWork(PortaqorSettings settings, OutboundTransport transport, IDatabase database, IRedactor redactor, TimeProvider time, ILogger<WebhookWork> logger)
    {
        (_database, _redactor, _time, _logger) = (database, redactor, time, logger);
        _connections = settings.WebhookEndpoints.Values.ToFrozenDictionary(
            endpoint => endpoint.Name, endpoint => new HttpMessageInvoker(transport.Create(endpoint.AllowedNetworks)), StringComparer.Ordinal);
        Types =
        [
            .. settings.WebhookEndpoints.Values.Select(endpoint => new WorkType
            {
                Name = WorkNames.Webhook(endpoint.Name),
                Kind = CallKind.Webhook,
                TimeLimit = endpoint.Timeout + TimeSpan.FromSeconds(30),
                Delays = endpoint.RetryDelay is { } delay ? [delay] : Delays,
                Jitter = 0,
                RunAsync = (attempt, cancellationToken) => RunAsync(endpoint, attempt, cancellationToken),
            }),
        ];
    }

    public IReadOnlyList<WorkType> Types { get; }

    public void Dispose()
    {
        foreach (var connection in _connections.Values) connection.Dispose();
    }

    private async Task<WorkResult> RunAsync(WebhookEndpointSettings endpoint, WorkAttempt attempt, CancellationToken cancellationToken)
    {
        var call = attempt.Call;
        var id = WebhookJob.Read(attempt.Input).Delivery;
        List<Delivery> found;
        using (call.Timings.Measure(CallPart.Database))
            found = await _database.QueryAsync(Load, [DbValue.Of(id), DbValue.Of(call.Run.JobId), DbValue.Of(endpoint.Name), DbValue.Of(endpoint.MaxAge)],
                row => new Delivery(row.GetString(0), row.GetBoolean(1), row.GetBoolean(2), row.GetString(3)), cancellationToken);
        if (found is not [var delivery]) throw new PermanentJobException("The delivery was erased or replaced, so it is not sent.");
        if (!endpoint.Accepts(call.Site.Name, delivery.Type))
            throw new PermanentJobException("The receiver no longer accepts this site or message type.");
        if (delivery.IsTooOld) throw new PermanentJobException(endpoint.MaxAge == TimeSpan.FromDays(3)
            ? "The delivery is older than three days. It can be sent again by hand."
            : $"The delivery is older than {endpoint.MaxAge:c}. It can be sent again by hand.");
        if (delivery.IsPaused) throw new PortaqorException(ErrorCode.Unavailable, $"The webhook endpoint '{endpoint.Name}' is paused.") { RetryAfter = TimeSpan.FromMinutes(5) };

        await call.Gate.PassAsync(cancellationToken);
        var (status, error) = await SendAsync(endpoint, id, delivery.Body, call, cancellationToken);
        return new WorkResult { Failure = error, Finish = work => AddOutcome(work, call.Site, endpoint, id, status, error) };
    }

    private async Task<(int? Status, string? Error)> SendAsync(WebhookEndpointSettings endpoint, Guid id, string text, CallState call, CancellationToken cancellationToken)
    {
        // Settings can change while the service runs, and only the start checks them.
        var all = endpoint.Secrets.Values;
        var secrets = all.Where(SettingsLoader.IsWebhookSecret).ToList();
        if (secrets.Count < all.Count) LogBadSecret(_logger, endpoint.Secrets.Path, secrets.Count);
        if (secrets.Count == 0) return (null, $"No value of {endpoint.Secrets.Path} is a secret of Standard Webhooks, so nothing was sent.");
        var body = Encoding.UTF8.GetBytes(text);
        var message = id.ToString("D");
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Portaqor", null));
        request.Headers.Add(WebhookSignature.IdHeader, message);
        request.Headers.Add(WebhookSignature.TimestampHeader, now.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(WebhookSignature.SignatureHeader, WebhookSignature.Sign(secrets, message, now, body));

        using var limit = new CancellationTokenSource(endpoint.Timeout, _time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            HttpResponseMessage response;
            using (call.Timings.Measure(CallPart.Service)) response = await _connections[endpoint.Name].SendAsync(request, stop.Token);
            // Nobody reads the body: the status says everything, and texts of others are not stored.
            using (response) return ((int)response.StatusCode, response.IsSuccessStatusCode ? null : $"The receiver answered {(int)response.StatusCode}.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, $"The receiver did not answer within {endpoint.Timeout.TotalSeconds:0.#} seconds.");
        }
        catch (HttpRequestException exception)
        {
            return (null, $"The receiver cannot be reached: {_redactor.Redact((exception.InnerException as AddressRefusedException ?? (Exception)exception).Message)}");
        }
    }

    private void AddOutcome(UnitOfWork work, SiteRuntime site, WebhookEndpointSettings endpoint, Guid delivery, int? status, string? error)
    {
        work.Add(WorkPhase.Write, Tried, [DbValue.Of(delivery), DbValue.Of(status), DbValue.Of(error)]);
        var isPaused = false;
        work.Add(WorkPhase.Write, Count,
            [DbValue.Of(site.Environment.Name), DbValue.Of(site.Name), DbValue.Of(endpoint.Name), DbValue.Of(error is null), DbValue.Of(endpoint.PauseAfterFailures), DbValue.Of(endpoint.PauseAfter)],
            async (reader, token) => isPaused = await reader.ReadAsync(token) && reader.GetBoolean(0));
        work.OnCommitted(() =>
        {
            if (isPaused && error is not null) LogPaused(_logger, endpoint.Name, site.Environment.Name, site.Name);
        });
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A value of {Setting} is not 'whsec_' followed by Base64 of 24 to 64 bytes, so it signs nothing. Values that sign: {Count}.")]
    private static partial void LogBadSecret(ILogger logger, string setting, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The webhook endpoint {Endpoint} of {Environment}/{Site} has failed too often and is paused. Staff can resume it.")]
    private static partial void LogPaused(ILogger logger, string endpoint, string environment, string site);

    private sealed record Delivery(string Body, bool IsPaused, bool IsTooOld, string Type);
}
