using Portaqor.Configuration;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Rift;

/// <inheritdoc cref="IDeliveryControl"/>
internal sealed class DeliveryControl(IDatabase database, IJobStarter jobs, SiteRegistry sites, PortaqorSettings settings) : IDeliveryControl
{
    private const string Read = """
        SELECT d.site, d.endpoint, j.reference, d.environment, d.event_type
          FROM portaqor.webhook_delivery d LEFT JOIN portaqor.job j ON j.id = d.job_id
         WHERE d.id = $1
        """;

    private const string Lock = "SELECT 1 FROM portaqor.webhook_delivery WHERE id = $1 FOR NO KEY UPDATE";

    // A statement of its own after the lock, so it sees a job that another click has just added.
    private const string Again = """
        WITH d AS (
            UPDATE portaqor.webhook_delivery d SET job_id = $2
             WHERE d.id = $1 AND NOT EXISTS (SELECT 1 FROM portaqor.job j WHERE j.id = d.job_id AND j.finished_at IS NULL)
         RETURNING 1
        )
        SELECT portaqor.require(EXISTS (SELECT 1 FROM d), 'PQ004')
        """;

    private const string IsPaused = """
        SELECT portaqor.require((
            SELECT true FROM portaqor.webhook_endpoint
             WHERE environment = $1 AND site = $2 AND name = $3 AND paused_at IS NOT NULL FOR NO KEY UPDATE), 'PQ004')
        """;

    private const string EndPause = """
        UPDATE portaqor.webhook_endpoint SET paused_at = NULL, failures = 0, failing_since = NULL, changed_by = $4
         WHERE environment = $1 AND site = $2 AND name = $3
        """;

    private const string BeginPause = """
        WITH paused AS (
            INSERT INTO portaqor.webhook_endpoint AS e (environment, site, name, failures, paused_at, changed_by)
            VALUES ($1, $2, $3, 0, clock_timestamp(), $4)
            ON CONFLICT (environment, site, name) DO UPDATE SET paused_at = clock_timestamp(), changed_by = $4 WHERE e.paused_at IS NULL
            RETURNING 1
        )
        SELECT portaqor.require(EXISTS (SELECT 1 FROM paused), 'PQ004')
        """;

    private const string StartWaiting = """
        UPDATE portaqor.job SET run_after = clock_timestamp() - interval '5 seconds'
         WHERE state = 'queued' AND environment = $1 AND site = $2 AND job_type = 'webhook:' || $3
        """;

    public async Task<(Guid JobId, string Reference)> SendAgainAsync(UnitOfWork work, Guid deliveryId, CancellationToken cancellationToken)
    {
        var found = await database.QueryAsync(
            Read, [DbValue.Of(deliveryId)], row => new Delivery(row.GetString(0), row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2),
                row.GetString(3), row.GetString(4)), cancellationToken);
        if (found is not [var delivery]) throw new PortaqorException(ErrorCode.Conflict, "The delivery does not exist.");
        // Nobody would run the job of an endpoint or site that is no longer configured.
        if (sites.Find(delivery.Site) is not { } site || site.Environment.Name != delivery.Environment
            || !settings.WebhookEndpoints.TryGetValue(delivery.Endpoint, out var endpoint) || !endpoint.Accepts(site.Name, delivery.Type))
            throw new PortaqorException(ErrorCode.Conflict, $"The endpoint '{delivery.Endpoint}' or the site '{delivery.Site}' is no longer configured.");
        var start = WebhookJob.Create(deliveryId, delivery.Endpoint, site, delivery.Reference ?? Calls.Reference.New());
        work.Add(WorkPhase.JobRow, Lock, [DbValue.Of(deliveryId)]);
        work.Add(WorkPhase.JobRow, Again, [DbValue.Of(deliveryId), DbValue.Of(start.Id)]);
        jobs.Add(work, start);
        return (start.Id, start.Reference);
    }

    public void Resume(UnitOfWork work, SiteRuntime site, string endpoint, string by)
    {
        var (environment, name) = (site.Environment.Name, site.Name);
        work.Add(WorkPhase.JobRow, IsPaused, [DbValue.Of(environment), DbValue.Of(name), DbValue.Of(endpoint)]);
        work.Add(WorkPhase.Write, EndPause, [DbValue.Of(environment), DbValue.Of(name), DbValue.Of(endpoint), DbValue.Of(by)]);
        work.Add(WorkPhase.Write, StartWaiting, [DbValue.Of(environment), DbValue.Of(name), DbValue.Of(endpoint)]);
        work.Ring(Hints.Job);
    }

    public void Pause(UnitOfWork work, SiteRuntime site, string endpoint, string by) =>
        work.Add(WorkPhase.Write, BeginPause, [DbValue.Of(site.Environment.Name), DbValue.Of(site.Name), DbValue.Of(endpoint), DbValue.Of(by)]);

    private sealed record Delivery(string Site, string Endpoint, string? Reference, string Environment, string Type);
}
