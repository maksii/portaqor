using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>What the published test host needs: a job whose worker is gone, without the minute until its lease ends.</summary>
internal sealed partial class JobEngine
{
    /// <summary>
    /// This instance loses the job as if its process had died: the handler is stopped, nothing that it still does is stored, and the job is put back with
    /// the statement that puts back every job of a lost worker.
    /// </summary>
    /// <param name="job">Its ID.</param>
    /// <param name="stepBack">Another instance can take it. This one claims nothing until the job has moved on.</param>
    /// <param name="cancellationToken">Ends the requests to PostgreSQL.</param>
    /// <returns>False when this instance does not run the job.</returns>
    public async Task<bool> LoseAsync(Guid job, bool stepBack, CancellationToken cancellationToken)
    {
        JobAttempt? attempt;
        lock (_lock)
        {
            attempt = _running.GetValueOrDefault(job);
            if (attempt is null) return false;
            // As long as all slots count as taken, no new claim is sent.
            if (stepBack) _adopting += _workers.Count;
        }

        try
        {
            // A claim that is on its way could still take the job.
            while (stepBack && IsClaiming()) await Task.Delay(TimeSpan.FromMilliseconds(5), _time, cancellationToken);
            attempt.Stop(StopReason.Lost);
            var ended = await services.Database.QueryAsync(
                "UPDATE portaqor.job SET lease_until = '-infinity' WHERE id = $1 AND attempt = $2 AND worker_id = $3 AND state = 'running' RETURNING 1",
                [DbValue.Of(job), DbValue.Of(attempt.Lease.Attempt), DbValue.Of(attempt.Lease.InstanceId)], reader => reader.GetInt32(0), cancellationToken);
            await SweepAsync(EngineSql.SweepLeases, [DbValue.Of(_isPaused)], Swept, cancellationToken);
            signal.Ring(Hints.Job);
            if (stepBack) Track(StepBackAsync(attempt.Lease));
            // Without a row the job had ended or waited just before.
            return ended.Count == 1;
        }
        catch
        {
            if (stepBack) ReturnSlots();
            throw;
        }

        bool IsClaiming()
        {
            lock (_lock) return _claiming;
        }
    }

    private async Task StepBackAsync(JobLease lease)
    {
        try
        {
            // The others may have no free slot. Then this instance takes the job after a while.
            var since = _time.GetTimestamp();
            while (_time.GetElapsedTime(since) < TimeSpan.FromSeconds(5) && !_stopping.IsCancellationRequested)
            {
                // A second worker may have lost it again between two reads. Only sit out our own attempt.
                var queued = await services.Database.QueryAsync(
                    "SELECT 1 FROM portaqor.job WHERE id = $1 AND attempt = $2 AND state = 'queued'",
                    [DbValue.Of(lease.JobId), DbValue.Of(lease.Attempt)], reader => reader.GetInt32(0), _stopping.Token);
                if (queued.Count == 0) return;
                await Task.Delay(TimeSpan.FromMilliseconds(20), _time, _stopping.Token);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or PortaqorException)
        {
            // The instance stops, or PostgreSQL is away. Its own loops deal with both.
        }
        finally
        {
            ReturnSlots();
        }
    }

    private void ReturnSlots()
    {
        lock (_lock) _adopting -= _workers.Count;
        _bell.Ring();
    }
}
