using Microsoft.Extensions.DependencyInjection;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>Jobs that do not keep what people entered and what they answered.</summary>
public sealed class DiscardedDataTests(PostgresFixture postgres)
{
    private const string Secret = "Ada Lovelace";
    private static readonly Guid Contact = Guid.NewGuid();

    private static void Register(PortaqorBuilder p)
    {
        Add("personal").DiscardData().Handle(RunAsync);
        Add("usual").Handle(RunAsync);
        p.Job<Note, Answer>("asks").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval").DiscardData(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2))
            .Handle(async (context, _, stop) => new Answer((await context.WaitForAsync<Note>("approval", TimeSpan.FromMinutes(5), stop)).Value.Text));

        JobBuilder<JobContext, Note, Answer> Add(string name) => p.Job<Note, Answer>(name).WithoutRecord("test").Allow(Rule.SignedIn()).Resubmittable();

        static async Task<Answer> RunAsync(JobContext context, Note note, CancellationToken stop)
        {
            await context.StepAsync("read", (_, _) => Task.FromResult(note.Text), stop);
            await context.ReportAsync(new JobProgress(50, note.Text, new Note(note.Text)), stop);
            if (note.Text.StartsWith("denied", StringComparison.Ordinal)) throw new PortaqorException(ErrorCode.Denied, note.Text + " may not read this.");
            if (note.Text.StartsWith("fail", StringComparison.Ordinal)) throw new PermanentJobException("No letter for " + note.Text) { Reason = "no_letter", Details = note };
            return new Answer(note.Text);
        }
    }

    [Fact]
    public async Task What_people_entered_and_the_job_answered_goes_soon_after_the_end_and_later_after_a_failure()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = await lab.StartAsync();
        var done = await instance.StartJobAsync("personal", new Note(Secret), Contact);
        var failed = await instance.StartJobAsync("personal", new Note("fail " + Secret), Contact);
        var usual = await instance.StartJobAsync("usual", new Note(Secret), Contact);
        await lab.WaitForAsync(done, "succeeded");
        await lab.WaitForAsync(failed, "failed");
        await lab.WaitForAsync(usual, "succeeded");

        // A page that was away for less than ten minutes still gets the result.
        await AgeAsync("9 minutes");
        await SweepAsync();
        Assert.Equal(3, await TracesAsync());
        Assert.Equal(Secret, (await WireAsync(done)).GetProperty("result").GetProperty("text").GetString());

        await AgeAsync("11 minutes");
        await SweepAsync();
        var wire = await WireAsync(done);
        Assert.True(wire.GetProperty("discarded").GetBoolean());
        Assert.Equal("succeeded", wire.GetProperty("state").GetString());
        Assert.DoesNotContain("Lovelace", wire.GetRawText(), StringComparison.Ordinal);
        Assert.False((await WireAsync(failed)).TryGetProperty("discarded", out _));
        Assert.Equal("No letter for fail " + Secret, (await WireAsync(failed)).GetProperty("message").GetString());
        Assert.Equal(2, await TracesAsync());

        await AgeAsync("25 hours");
        await SweepAsync();
        Assert.Equal([usual.ToString()], await lab.ListAsync(Traces));
        Assert.Equal("failed", (await WireAsync(failed)).GetProperty("state").GetString());
        Assert.False((await WireAsync(failed)).TryGetProperty("message", out _));
        Assert.False((await WireAsync(usual)).TryGetProperty("discarded", out _));
        // The history stays, without the texts.
        Assert.Equal(["started", "failed"], await lab.TimelineAsync(failed));

        // Nothing is left to start either of them with.
        var control = instance.Services.GetRequiredService<IJobControl>();
        var retry = instance.Units.Begin();
        control.Retry(retry, failed, "staff:1");
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => retry.CommitAsync(JobLab.Token))).Code);
        var revision = await lab.ScalarAsync<int>("SELECT revision FROM portaqor.job WHERE id = $1", done);
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(
            () => control.ResubmitAsync(instance.Units.Begin(), done, revision, "staff:1", JobLab.Token))).Code);

        Task<int> AgeAsync(string age) => lab.ExecuteAsync($"UPDATE portaqor.job SET finished_at = now() - interval '{age}' WHERE finished_at IS NOT NULL");
        async Task SweepAsync() => Assert.False(await SweepOf(instance).RunBatchAsync(JobLab.Token));
        async Task<int> TracesAsync() => (await lab.ListAsync(Traces)).Count;
        async Task<System.Text.Json.JsonElement> WireAsync(Guid id) =>
            (await instance.Services.GetRequiredService<IJobAccess>().FindAsync(instance.Call(Contact), id, JobAction.Watch, null, TimeSpan.Zero, JobLab.Token)).Wire;
    }

    [Fact]
    public async Task The_log_of_the_job_and_the_reason_of_a_refusal_go_too()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = await lab.StartAsync();
        var denied = await instance.StartJobAsync("personal", new Note("denied " + Secret), Contact);
        var usual = await instance.StartJobAsync("usual", new Note("denied " + Secret), Contact);
        await lab.WaitForAsync(denied, "denied");
        await lab.WaitForAsync(usual, "denied");
        // As the log of the staff page keeps the lines of a job.
        await lab.ExecuteAsync("INSERT INTO portaqor.log_entry (at, job_id, level, category, event_id, message) SELECT now(), id, 3, 'test', 0, 'Letter for Ada Lovelace' FROM portaqor.job");
        await lab.ExecuteAsync("UPDATE portaqor.job SET finished_at = now() - interval '11 minutes'");

        await SweepOf(instance).RunBatchAsync(JobLab.Token);

        Assert.Equal([usual.ToString()], await lab.ListAsync(Traces));
        Assert.Equal(["started", "denied"], await lab.TimelineAsync(denied));
    }

    /// <summary>An instance of 1.1.1 does not know that there is nothing left to start with.</summary>
    [Fact]
    public async Task The_staff_page_of_an_older_instance_cannot_start_such_a_job_again()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = await lab.StartAsync();
        var failed = await instance.StartJobAsync("personal", new Note("fail"), Contact);
        await lab.WaitForAsync(failed, "failed");
        const string Retry = "UPDATE portaqor.job SET state = 'queued', finished_at = NULL WHERE id = $1 AND discarded_at IS NOT NULL";
        await lab.ExecuteAsync("UPDATE portaqor.job SET finished_at = now() - interval '25 hours'");
        await SweepOf(instance).RunBatchAsync(JobLab.Token);

        Assert.Equal("job_discarded", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => lab.ExecuteAsync(Retry, failed))).ConstraintName);
    }

    [Fact]
    public async Task Answers_that_the_job_waited_for_go_too_and_an_unfinished_job_keeps_everything()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = await lab.StartAsync();
        var ended = await instance.StartJobAsync("asks", new Note("request"), Contact);
        var open = await instance.StartJobAsync("asks", new Note(Secret), Contact);
        await lab.WaitForAsync(ended, "waiting");
        await lab.WaitForAsync(open, "waiting");
        await instance.Call(Contact).Jobs.SendInputAsync(ended, "approval", new Note(Secret), JobLab.Token);
        await lab.WaitForAsync(ended, "succeeded");
        await lab.ExecuteAsync("UPDATE portaqor.job SET created_at = now() - interval '1 year', finished_at = finished_at - interval '61 seconds'");

        await SweepOf(instance).RunBatchAsync(JobLab.Token);

        Assert.Equal([open.ToString()], await lab.ListAsync(Traces));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_input"));
        await instance.Call(Contact).Jobs.SendInputAsync(open, "approval", new Note("yes"), JobLab.Token);
        await lab.WaitForAsync(open, "succeeded");
    }

    /// <summary>Jobs with the name anywhere in what the database holds of them.</summary>
    private const string Traces = """
        SELECT j.id::text FROM portaqor.job j
         WHERE concat(j::text, (SELECT string_agg(s::text, '') FROM portaqor.job_step s WHERE s.job_id = j.id),
                      (SELECT string_agg(i::text, '') FROM portaqor.job_input i WHERE i.job_id = j.id),
                      (SELECT string_agg(t::text, '') FROM portaqor.job_timeline t WHERE t.job_id = j.id),
                      (SELECT string_agg(l::text, '') FROM portaqor.log_entry l WHERE l.job_id = j.id)) LIKE '%Lovelace%'
        """;

    private static JobDataSweep SweepOf(JobInstance instance) => instance.Services.GetServices<IRetentionTask>().OfType<JobDataSweep>().Single();
}
