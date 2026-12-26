using Portaqor.Definitions;

namespace Portaqor.Traverse;

/// <summary>What to do with the due times of a schedule that have passed.</summary>
/// <param name="Due">The newest one.</param>
/// <param name="Next">The first in the future. Null when there is none.</param>
/// <param name="IsStarted">Whether a job starts for <paramref name="Due"/>.</param>
/// <param name="Skipped">Due times without a job.</param>
internal readonly record struct ScheduleTimes(DateTimeOffset Due, DateTimeOffset? Next, bool IsStarted, int Skipped)
{
    /// <summary>A due time that is only a little late counts as on time, so a restart at three does not cancel the nightly job.</summary>
    public static readonly TimeSpan OnTime = TimeSpan.FromMinutes(5);

    /// <remarks><c>due</c>: The oldest due time that nobody has handled, not after <c>now</c>.</remarks>
    public static ScheduleTimes Of(ScheduleDefinition schedule, DateTimeOffset due, DateTimeOffset now)
    {
        var before = 0;
        var next = NextAfter(schedule, due);
        // At most one step for each minute of the time that the service was off.
        while (next <= now)
        {
            due = next.Value;
            next = NextAfter(schedule, due);
            before++;
        }

        var isStarted = now - due <= OnTime || schedule.Missed is Missed.RunOnce;
        return new ScheduleTimes(due, next, isStarted, isStarted ? before : before + 1);
    }

    /// <summary>
    /// The first due time after a moment, in UTC. Cronos moves a time that the clock change skips to the next valid moment, and takes a repeated
    /// one once unless the expression runs in intervals.
    /// </summary>
    public static DateTimeOffset? NextAfter(ScheduleDefinition schedule, DateTimeOffset after) =>
        schedule.Expression.GetNextOccurrence(after, schedule.TimeZone)?.ToUniversalTime();
}
