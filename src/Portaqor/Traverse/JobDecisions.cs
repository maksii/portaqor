using Portaqor.Definitions;
using Portaqor.Threshold;

namespace Portaqor.Traverse;

internal static class JobDecisions
{
    /// <summary>
    /// An operation shows an empty page to somebody who may see no row at all. A job has no page: whoever lost every permission on its table must not
    /// run it or see its result.
    /// </summary>
    public static bool AllowsJob(this Decision decision) => decision.IsAllowed && decision.Access is not RowAccess.Refused;

    /// <summary>Never switch between a one-time public rule and a repeated check. Older contact jobs use the current registration.</summary>
    public static bool MatchesPublicStart(this JobDefinition job, OriginatorKind kind, bool? publicStart) => kind switch
    {
        OriginatorKind.Visitor => job.Public is not null,
        OriginatorKind.Contact when publicStart is { } known => known == (job.Public is not null),
        _ => true,
    };

    /// <summary>A changed registration must never authorize the stored row ID on a different table, or drop the row check altogether.</summary>
    public static bool MatchesTarget(this JobDefinition job, RowReference? record) =>
        job.Data.Target is TargetKind.Record or TargetKind.FoundRecord ? record is { } row && row.Table == job.Data.Table : record is null;
}
