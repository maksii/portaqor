using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>Times of the engine, and one moment at which a test can step in. Only tests use others.</summary>
internal sealed record EngineTimes
{
    /// <summary>How long a job belongs to an instance that says nothing. By the clock of the database.</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan RenewEvery { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// A handler is stopped when its lease was not renewed for this time. It counts from before the last successful request was sent, so the lease in
    /// the database ends later.
    /// </summary>
    public TimeSpan StopAfter { get; init; } = TimeSpan.FromSeconds(40);

    /// <summary>A notification can be lost, so the queue is read in any case.</summary>
    public TimeSpan PollEvery { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan SweepEvery { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// After an outage of PostgreSQL all leases have ended at once. Without this pause the first sweep would count that as a failure of every job.
    /// </summary>
    public TimeSpan SweepAfterConnected { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>A claim whose answer was lost can still be on its way when its jobs are asked for, so they are asked for once more.</summary>
    public TimeSpan AskLostAgain { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan CheckAccessEvery { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How old facts about a contact may be. A little less than <see cref="CheckAccessEvery"/>: with facts of exactly that age a removed role could
    /// pass two checks and last longer than a minute.
    /// </summary>
    public TimeSpan AccessAge { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary>One question about access. A slower answer is none.</summary>
    public TimeSpan AccessTimeLimit { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a job is held while nobody can say whether access still exists.</summary>
    public TimeSpan HoldAccess { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>While a handler asks another system again and again: a longer pause gives the worker back.</summary>
    public TimeSpan LongPause { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a handler may ask with short pauses until it gives the worker back as well.</summary>
    public TimeSpan PollInPlace { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan ReportEvery { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>What a stopped handler gets to end by itself. Then nobody waits for it any more.</summary>
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>After the signal to stop. The host waits 30 seconds.</summary>
    public TimeSpan ShutdownLimit { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary>One request of the engine to PostgreSQL.</summary>
    public TimeSpan QueryLimit { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan RegisterSchedulesEvery { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Runs after the result of a step is stored and before the handler goes on: when a test wants the worker to be lost.</summary>
    public Func<JobLease, string, Task>? StepStored { get; init; }
}
