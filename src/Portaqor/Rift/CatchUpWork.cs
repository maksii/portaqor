using System.Text;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Pipeline;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.Traverse;

namespace Portaqor.Rift;

/// <summary>
/// Reads the changes of a table since the last run and gives them to the handler, page by page. The position is saved only after the handler has
/// returned, so a process that dies repeats a page and never loses one. Singleton.
/// </summary>
internal sealed partial class CatchUpWork(
    Registrations registrations, IApplicationConnection dataverse, IDatabase database, WorkUnits units, ILogger<CatchUpWork> logger) : IWorkSource
{
    private const string Load =
        "SELECT marker, reading_all, organization_id FROM portaqor.catch_up WHERE environment = $1 AND name = $2 AND marker IS NOT NULL";

    private const string Save = """
        INSERT INTO portaqor.catch_up AS c (environment, name, marker, marker_at, reading_all, full_read_at, organization_id)
        VALUES ($1, $2, $3, now(), $4 AND $5, CASE WHEN $4 AND NOT $5 THEN now() END, $6)
        ON CONFLICT (environment, name) DO UPDATE
           SET marker = excluded.marker, marker_at = excluded.marker_at, reading_all = excluded.reading_all,
               full_read_at = coalesce(excluded.full_read_at, c.full_read_at), organization_id = excluded.organization_id
        """;

    public IReadOnlyList<WorkType> Types { get; } =
    [
        .. registrations.CatchUps.Values.Select(definition => new WorkType
        {
            Name = definition.JobType,
            Version = CatchUpDefinition.JobVersion,
            Kind = CallKind.CatchUp,
            // The first run reads the whole table.
            TimeLimit = TimeSpan.FromDays(1),
            // Two at once would save their positions over each other.
            AtMostPerSite = 1,
            RunAsync = (attempt, cancellationToken) => RunAsync(definition, attempt, dataverse, database, units, logger, cancellationToken),
        }),
    ];

    private static async Task<WorkResult> RunAsync(
        CatchUpDefinition definition, WorkAttempt attempt, IApplicationConnection dataverse, IDatabase database, WorkUnits units, ILogger logger,
        CancellationToken cancellationToken)
    {
        var call = attempt.Call;
        var environment = call.Site.Environment;
        List<(string Marker, bool ReadingAll, Guid? Organization)> saved;
        using (call.Timings.Measure(CallPart.Database))
            saved = await database.QueryAsync(
                Load,
                [DbValue.Of(environment.Name), DbValue.Of(definition.Name)],
                row => (row.GetString(0), row.GetBoolean(1), row.IsDBNull(2) ? (Guid?)null : row.GetGuid(2)),
                cancellationToken);
        await call.Gate.PassAsync(cancellationToken);
        Guid organization;
        using (call.Timings.Measure(CallPart.Dataverse)) organization = await dataverse.ReadOrganizationAsync(environment, cancellationToken);
        // A position means something only to the organization that gave it.
        var marker = saved.Where(position => position.Organization == organization).Select(position => position.Marker).SingleOrDefault();
        if (saved.Count > 0 && marker is null) LogOtherOrganization(logger, definition.Name, environment.Name);
        var readsAll = marker is null || saved[0].ReadingAll;
        var hasExpired = false;
        // A run without any change does not bother the handler. A run that continues may have shown it something before.
        var isKnown = call.Run.Attempt > 1;
        var context = ContextFactory.Create(call);
        while (true)
        {
            await call.Gate.PassAsync(cancellationToken);
            ChangePage page;
            using (call.Timings.Measure(CallPart.Dataverse))
                page = await dataverse.ReadChangesAsync(environment, definition.Table, definition.Reads, marker, cancellationToken);
            if (page.MustReadAgain)
            {
                if (marker is null || hasExpired) throw new PortaqorException(ErrorCode.Failed, $"Dataverse asks again and again to read the table '{definition.Table}' from the beginning.");
                (marker, readsAll, hasExpired) = (null, true, true);
                continue;
            }

            marker = page.Marker ?? throw new PortaqorException(ErrorCode.Failed, $"Dataverse gave no position for the changes of the table '{definition.Table}'.");
            isKnown |= readsAll || page.Changed.Count + page.Deleted.Count > 0;
            if (isKnown)
            {
                call.Run.BeginPart(Key(page, organization, readsAll, attempt.Version));
                // What is missing in a full read is deleted. A few single deletions beside it would only look like the whole truth.
                await definition.Handler(context, new ChangeSet(page.Changed, readsAll ? [] : page.Deleted, readsAll, !page.HasMore), cancellationToken);
            }

            var work = units.Begin(call.Lease);
            work.Add(WorkPhase.Write, Save,
                [DbValue.Of(environment.Name), DbValue.Of(definition.Name), DbValue.Of(marker), DbValue.Of(readsAll), DbValue.Of(page.HasMore), DbValue.Of(organization)]);
            // The same values again change nothing.
            work.VerifyWith(static (_, _) => Task.FromResult(false));
            await call.CommitFinalAsync(work);
            if (!page.HasMore) return WorkResult.Done;
        }
    }

    /// <summary>Another key as soon as a row in the page is another one or has changed, so finished steps are never used for new content.</summary>
    private static string Key(ChangePage page, Guid organization, bool readsAll, int version)
    {
        var text = new StringBuilder(page.Marker);
        foreach (var row in page.Changed) text.Append('|').Append(row.Id).Append(row.Values.GetValueOrDefault(Row.VersionColumn));
        foreach (var id in page.Deleted) text.Append("|-").Append(id);
        // A retry must still find the steps saved by a previous worker. Only new jobs use the richer key.
        return Convert.ToHexStringLower(version == 1 ? KeyHash.Of(text.ToString())
            : KeyHash.Of(organization.ToString("D"), readsAll ? "full" : "changes", page.HasMore ? "more" : "last", text.ToString()));
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Catch-up {Name}: another Dataverse organization answers at the address of {Environment} than the one of the saved position. The table is read from the beginning.")]
    private static partial void LogOtherOrganization(ILogger logger, string name, string environment);
}
