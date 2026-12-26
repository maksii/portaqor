using Portaqor.Threshold;

namespace Portaqor.Traverse;

internal static class JobDecisions
{
    /// <summary>
    /// An operation shows an empty page to somebody who may see no row at all. A job has no page: whoever lost every permission on its table must not
    /// run it or see its result.
    /// </summary>
    public static bool AllowsJob(this Decision decision) => decision.IsAllowed && decision.Access is not RowAccess.Refused;
}
