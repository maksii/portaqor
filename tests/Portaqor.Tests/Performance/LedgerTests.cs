using Portaqor.Performance.Endurance;

namespace Portaqor.Tests.Performance;

/// <summary>
/// The judgements of the endurance scenario: the ledger must see lost and doubled work, and the trend must tell growth from noise. The scenario itself
/// is proved by the run of one hour of <c>tests/Portaqor.Performance</c>.
/// </summary>
public sealed class LedgerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private readonly Ledger _ledger = new();

    private Guid Finished(string marker, WorkKind kind = WorkKind.Job, string? delivery = null)
    {
        var job = Guid.NewGuid();
        _ledger.Accept(marker, kind, Start, job);
        _ledger.Effect(marker, kind, $"{job}/effect");
        _ledger.Done(marker, kind, delivery ?? $"{job}-done", job);
        return job;
    }

    [Fact]
    public void Work_that_ran_once_is_neither_lost_nor_doubled_also_when_its_effect_or_webhook_is_sent_again()
    {
        var job = Finished("job-1");
        _ledger.Effect("job-1", WorkKind.Job, $"{job}/effect");
        _ledger.Done("job-1", WorkKind.Job, $"{job}-done", job);
        Finished("hook-1", WorkKind.Hook);
        _ledger.Accept("create-1", WorkKind.Create, Start);

        var accounts = _ledger.Reconcile(["create-1"]);

        Assert.Equal((0, 0, 0), (accounts.LostTotal, accounts.TwiceTotal, accounts.Unfinished));
        Assert.Equal(1, accounts.RepeatedEffects);
        Assert.Equal(1, accounts.LateEffects);
    }

    [Fact]
    public void Accepted_work_without_its_end_is_lost_or_unfinished()
    {
        _ledger.Accept("job-gone", WorkKind.Job, Start, Guid.NewGuid());
        _ledger.State("job-gone", "gone", "404 denied");
        _ledger.Accept("job-failed", WorkKind.Job, Start, Guid.NewGuid());
        _ledger.State("job-failed", "failed", "failed");
        _ledger.Accept("hook-waiting", WorkKind.Hook, Start);
        _ledger.Accept("create-missing", WorkKind.Create, Start);

        var accounts = _ledger.Reconcile([]);

        Assert.Equal(3, accounts.LostTotal);
        Assert.Equal(1, accounts.Unfinished);
        Assert.Equal(["create-missing", "hook-waiting", "job-failed", "job-gone"], accounts.Faults.Select(fault => fault.Marker).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Two_jobs_two_webhooks_two_keys_or_two_rows_for_one_piece_of_work_are_twice_also_when_it_was_never_accepted()
    {
        var job = Finished("job-webhooks");
        _ledger.Done("job-webhooks", WorkKind.Job, "another", job);
        Finished("job-keys");
        _ledger.Effect("job-keys", WorkKind.Job, "another job/effect");
        _ledger.Accept("create-rows", WorkKind.Create, Start);

        // The second creation was answered with "the outcome is not known", so the ledger never accepted it.
        var accounts = _ledger.Reconcile(["create-rows", "create-rows", "create-unknown", "create-unknown"]);

        Assert.Equal(4, accounts.TwiceTotal);
    }

    [Fact]
    public void A_webhook_that_ends_work_without_its_effect_shows_a_lost_step()
    {
        var job = Guid.NewGuid();
        _ledger.Accept("job-1", WorkKind.Job, Start, job);
        _ledger.Done("job-1", WorkKind.Job, "d", job);

        Assert.Equal(1, _ledger.Reconcile([]).LostTotal);
    }

    [Theory]
    [InlineData("pg-kill", 1, "upload the file again", true)]
    [InlineData("pg-restart", 1, "upload the file again", false)]
    [InlineData("pg-kill", -1, "upload the file again", false)]
    [InlineData("pg-kill", 1, "something else", false)]
    public void Only_a_killed_PostgreSQL_may_lose_a_waiting_file_and_the_job_must_say_so(string broken, int minutes, string message, bool allowed)
    {
        _ledger.Accept("upload-1", WorkKind.Upload, Start, Guid.NewGuid());
        _ledger.State("upload-1", "failed", $"failed The file is no longer available. Please {message}.");
        _ledger.Broke(broken, Start.AddMinutes(minutes));

        var accounts = _ledger.Reconcile([]);

        Assert.Equal(allowed ? (1, 0) : (0, 1), (accounts.FilesLostAndSaid, accounts.LostTotal));
    }

    [Fact]
    public void Each_run_of_the_schedule_counts_by_its_job_and_each_change_must_be_reported()
    {
        _ledger.Done("tick", WorkKind.Tick, "a", Guid.NewGuid());
        _ledger.Done("tick", WorkKind.Tick, "b", Guid.NewGuid());
        var first = Guid.NewGuid();
        _ledger.ChangeCreated("change-1", first);
        _ledger.ChangeCreated("change-2", Guid.NewGuid());
        _ledger.ChangesReported(new ChangeReport(["change-1"], []));
        Assert.Equal(first, _ledger.DeletableChange());
        _ledger.ChangeDeleted(first);

        var accounts = _ledger.Reconcile([]);

        // change-2 was never reported, and the deletion of change-1 neither.
        Assert.Equal((2, 0, 2, 2), (accounts.Ticks, accounts.TwiceTotal, accounts.ChangesMissed, accounts.LostTotal));
    }

    [Fact]
    public void A_rising_line_grows_and_noise_around_a_level_does_not()
    {
        var random = new Random(4711);
        var minutes = Enumerable.Range(0, 30).Select(i => i * 60d).ToList();

        var noisy = Trend.Of(minutes.Select(at => (at, 200 + (random.NextDouble() * 40))), 0, 1800, floor: 32)!;
        // Two megabytes a minute, inside the same noise.
        var rising = Trend.Of(minutes.Select(at => (at, 200 + (at / 30) + (random.NextDouble() * 40))), 0, 1800, floor: 32)!;

        Assert.False(noisy.Grows);
        Assert.True(rising.Grows);
        Assert.InRange(rising.PerHour, 100, 140);
        Assert.Null(Trend.Of(minutes.Take(Trend.LeastSamples - 1).Select(at => (at, 1d)), 0, 1800, floor: 0));
    }
}
