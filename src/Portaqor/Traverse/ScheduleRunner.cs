using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Pipeline;
using Portaqor.Scry;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>
/// Starts the jobs of schedules. Every instance runs it, and PostgreSQL lets one of them have each due time. All times come from the clock of the
/// database, because the one of the instance can be wrong.
/// </summary>
internal sealed partial class ScheduleRunner(
    IDatabase database,
    WorkUnits units,
    Registrations registrations,
    PortaqorSettings settings,
    StartupState startup,
    JobControl control,
    IRedactor redactor,
    EngineTimes times,
    TimeProvider time,
    ILogger<ScheduleRunner> logger) : BackgroundService
{
    private readonly Dictionary<string, byte[]> _hashes = registrations.Schedules.Values.ToDictionary(schedule => schedule.Name, Hash, StringComparer.Ordinal);

    /// <summary>The next due time of each schedule that this instance may run.</summary>
    private readonly Dictionary<string, DateTimeOffset> _due = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // After a restore staff decide what runs.
        if (!settings.Workers.Worker || settings.Paused || registrations.Schedules.Count == 0) return;
        await startup.WaitUntilReadyAsync(stoppingToken);
        long? registeredAt = null;
        var databaseTime = default(DateTimeOffset);
        while (true)
        {
            try
            {
                if (registeredAt is null || time.GetElapsedTime(registeredAt.Value) >= times.RegisterSchedulesEvery)
                {
                    var askedAt = time.GetTimestamp();
                    databaseTime = await RegisterAsync(stoppingToken);
                    registeredAt = askedAt;
                }

                // Goes on with the monotonic clock until the next question.
                var now = databaseTime + time.GetElapsedTime(registeredAt.Value);
                foreach (var (name, due) in _due.Where(entry => entry.Value <= now).ToList())
                {
                    if (!await RunAsync(registrations.Schedules[name], due, now, stoppingToken)) registeredAt = null;
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(logger, redactor.Describe(exception));
                registeredAt = null;
                _due.Clear();
                await Task.Delay(times.SweepEvery, time, stoppingToken);
            }

            await Task.Delay(times.PollEvery, time, stoppingToken);
        }
    }

    /// <summary>
    /// Tells PostgreSQL that this instance has these schedules. The answer names those that it may run: during an upgrade only one definition counts.
    /// </summary>
    /// <returns>The time of the database.</returns>
    private async Task<DateTimeOffset> RegisterAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(times.QueryLimit);
        // This estimates when to wake up. The database checks the time again under the schedule lock.
        var now = (await database.QueryAsync("SELECT clock_timestamp()", [], reader => reader.GetFieldValue<DateTimeOffset>(0), limit.Token))[0];
        // The schedules of an environment that was never checked wait, as its jobs do.
        var open = registrations.Schedules.Values.Where(schedule => startup.IsChecked(schedule.Sites[0].Environment)).ToList();
        NpgsqlParameter[] parameters =
        [
            DbValue.Of(open.Select(schedule => schedule.Sites[0].Environment.Name)), DbValue.Of(open.Select(schedule => schedule.Sites[0].Name)),
            DbValue.Of(open.Select(schedule => schedule.Name)), DbValue.Bytes(open.Select(schedule => _hashes[schedule.Name])),
            DbValue.Of(open.Select(schedule => schedule.Cron)), DbValue.Of(open.Select(schedule => schedule.TimeZone.Id)),
            DbValue.Of(open.Select(schedule => ScheduleTimes.NextAfter(schedule, now))),
            // A new clock rule can take over a time in the five-minute handover window.
            // With the same rule the database preserves the pending time, even when only the grace period changed.
            DbValue.Of(open.Select(schedule => ScheduleTimes.NextAfter(schedule, now - ScheduleDefinition.DefaultGrace))),
        ];
        var mine = await database.QueryAsync(
            ScheduleSql.Register, parameters, reader => (Name: reader.GetString(0), Due: reader.IsDBNull(1) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(1)), limit.Token);
        _due.Clear();
        foreach (var (name, due) in mine)
        {
            if (due is { } moment) _due[name] = moment;
        }

        return now;
    }

    /// <returns>False when the clock or the schedule changed and the next poll must read both again.</returns>
    private async Task<bool> RunAsync(ScheduleDefinition schedule, DateTimeOffset due, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var plan = ScheduleTimes.Of(schedule, due, now);
        // The estimate chooses the occurrence. The database makes the final decision after waiting for the lock.
        var earlier = plan.IsStarted ? plan.Skipped : plan.Skipped - 1;
        DateTimeOffset? deadline = schedule.Missed is Missed.RunOnce || schedule.Grace >= DateTimeOffset.MaxValue - plan.Due
            ? null : plan.Due + schedule.Grace;
        var site = schedule.Sites[0];
        var job = Guid.CreateVersion7();
        string? outcome = null;
        var skipped = plan.Skipped;
        await control.PrepareScheduleAsync(schedule.Name, cancellationToken);
        NpgsqlParameter[] name = [DbValue.Of(site.Environment.Name), DbValue.Of(site.Name), DbValue.Of(schedule.Name)];
        var work = units.Begin();
        work.Add(WorkPhase.Write, ScheduleSql.Lock, name);
        work.Add(
            WorkPhase.Write, ScheduleSql.Run,
            [
                .. name, DbValue.Bytes(_hashes[schedule.Name]), DbValue.Of(due), DbValue.Of(plan.Due), DbValue.Of(plan.Next), DbValue.Of(deadline),
                DbValue.Of(job), DbValue.Of(earlier), .. control.JobOf(schedule, new ScheduleRun(plan.Due, earlier)),
                DbValue.Of(control.NeedsLockNow(schedule)),
            ],
            async (reader, token) =>
            {
                outcome = await reader.ReadAsync(token) ? reader.GetString(0) : null;
                skipped = outcome is null ? 0 : reader.GetInt32(1);
            });
        if (control.NeedsLockNow(schedule)) ExclusiveLocks.AddTake(work, job, null);
        control.Show(work, schedule, job);
        // Sent again after a lost answer it changes nothing, because the due time that was read does not stand any more.
        work.VerifyWith(static (_, _) => Task.FromResult(false));
        work.Ring(Hints.Job);
        try
        {
            await work.CommitAsync(cancellationToken);
        }
        catch (PortaqorException exception) when (DatabaseErrors.IsSecondJob(exception) || DatabaseErrors.IsLockBusy(exception))
        {
            // Somebody else started a job with the same key, or took its lock, in this moment. The next look sees it and stores an overlap.
            return false;
        }

        var originator = $"schedule:{schedule.Name}";
        if (outcome == "started") LogStarted(logger, schedule.Name, plan.Due, schedule.JobType, job, skipped, site.Environment.Name, site.Name, originator);
        else LogNotStarted(logger, schedule.Name, plan.Due, outcome ?? "clock or schedule changed", skipped, site.Environment.Name, site.Name, originator);
        if (outcome is null) return false;
        if (plan.Next is { } next) _due[schedule.Name] = next;
        else _due.Remove(schedule.Name);
        return true;
    }

    /// <summary>Changes with everything that decides when and what runs.</summary>
    internal static byte[] Hash(ScheduleDefinition schedule)
    {
        // Preserve the original hash for existing schedules during a rolling upgrade.
        var original = KeyHash.Of(
            Encoding.UTF8.GetBytes(schedule.Cron), Encoding.UTF8.GetBytes(schedule.TimeZone.Id), Encoding.UTF8.GetBytes(schedule.JobType), BitConverter.GetBytes(schedule.JobVersion),
            BitConverter.GetBytes(schedule.MaxFailures), schedule.Input ?? [], [(byte)schedule.Missed], Encoding.UTF8.GetBytes(string.Join('/', schedule.Sites.Select(site => site.Name))));
        return schedule.Grace == ScheduleDefinition.DefaultGrace ? original : KeyHash.Of(original, BitConverter.GetBytes(schedule.Grace.Ticks));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The schedule {Schedule} started job {Type} {JobId} for {Due:u}. {Skipped} due times before it were missed. {Environment}/{Site}, {Originator}.")]
    private static partial void LogStarted(
        ILogger logger, string schedule, DateTimeOffset due, string type, Guid jobId, int skipped, string environment, string site, string originator);

    [LoggerMessage(Level = LogLevel.Information, Message = "The schedule {Schedule} starts nothing here for {Due:u}. Reason {Reason}. Skipped {Skipped}. {Environment}/{Site}, {Originator}.")]
    private static partial void LogNotStarted(ILogger logger, string schedule, DateTimeOffset due, string reason, int skipped, string environment, string site, string originator);

    [LoggerMessage(Level = LogLevel.Error, Message = "Schedules cannot run now. They are tried again: {Error}")]
    private static partial void LogFailed(ILogger logger, string error);
}
