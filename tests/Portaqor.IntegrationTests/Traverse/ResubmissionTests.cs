using Microsoft.Extensions.DependencyInjection;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

public sealed class ResubmissionTests(PostgresFixture postgres)
{
    private static readonly Guid Contact = Guid.NewGuid();

    private static void Register(PortaqorBuilder p)
    {
        p.Job<Note, Answer>("report").WithoutRecord("test").Allow(Rule.SignedIn()).Resubmittable().Handle(async (context, note, stop) =>
        {
            await context.StepAsync("make", (step, _) => Task.FromResult(step.IdempotencyKey), stop);
            if (note.Text == "fail") throw new PermanentJobException("A reason for the page.");
            return new Answer(note.Text);
        });
        p.Job<Note, Answer>("normal").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, note, _) => Task.FromResult(new Answer(note.Text)));
        p.Job<RowInput, Answer>("read").OnRecord("smp_order", input => input.Id, Privilege.Read).Allow(Rule.Baseline()).Resubmittable()
            .Handle((_, _, _) => Task.FromResult(new Answer("read")));
    }

    [Theory]
    [InlineData("ok", "succeeded")]
    [InlineData("fail", "failed")]
    public async Task A_fresh_job_runs_its_own_steps_once_even_when_two_administrators_submit(string text, string state)
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("report", new Note(text), Contact, "partners");
        await lab.WaitForAsync(id, state);
        var revision = await RevisionAsync(lab, id);
        var other = lab.Add();
        var first = await PrepareAsync(instance, id, revision);
        var second = await PrepareAsync(other, id, revision);
        var answers = await Task.WhenAll(CommitAsync(first.Work), CommitAsync(second.Work));
        Assert.Single(answers, result => result is null);
        Assert.Single(answers, result => result == ErrorCode.Conflict);
        var child = answers[0] is null ? first.Id : second.Id;
        await lab.WaitForAsync(child, state);
        Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(DISTINCT result) FROM portaqor.job_step WHERE name = 'make'"));
        Assert.Equal(1L, await lab.ScalarAsync<long>("""
            SELECT count(*) FROM portaqor.job p JOIN portaqor.job c ON c.id = p.resubmitted_as AND p.id = c.resubmitted_from
             WHERE p.id = $1 AND c.id = $2 AND c.reference <> p.reference AND c.attempt = 1 AND c.input = p.input
               AND c.originator_kind = 'contact' AND c.contact_id = $3 AND c.environment = 'main' AND c.site = 'partners'
            """, id, child, Contact));
        Assert.Equal([$"staff:1 {child}"], await lab.ListAsync(
            "SELECT detail->>'by', detail->>'jobId' FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'resubmitted'", id));
        await RefusedAsync(instance, id, revision, ErrorCode.Conflict);
        if (state == "failed")
        {
            // A previous host knows neither link. Its retry would put the source back on the queue.
            var legacy = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                lab.ExecuteAsync("UPDATE portaqor.job SET state = 'queued', finished_at = NULL WHERE id = $1 AND state = 'failed'", id));
            Assert.Equal("job_resubmitted_finished", legacy.ConstraintName);
            var retry = instance.Units.Begin();
            instance.Services.GetRequiredService<IJobControl>().Retry(retry, id, "staff:2");
            Assert.Equal(ErrorCode.Conflict, await CommitAsync(retry));
            var view = await instance.Services.GetRequiredService<IJobAccess>().FindAsync(instance.Call(Contact, "partners"), id, JobAction.Watch, null, TimeSpan.Zero, JobLab.Token);
            Assert.Equal("A reason for the page.", view.Wire.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task A_replacement_requires_its_own_approval()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
            p.Job<Note, Answer>("review").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval").Resubmittable()
                .Handle(async (context, _, stop) => new Answer((await context.WaitForAsync<Note>("approval", TimeSpan.FromMinutes(5), stop)).Value.Text)));
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("review", new Note("request"), Contact);
        await lab.WaitForAsync(id, "waiting");
        await instance.Call(Contact).Jobs.SendInputAsync(id, "approval", new Note("first"), JobLab.Token);
        await lab.WaitForAsync(id, "succeeded");
        var (work, child) = await PrepareAsync(instance, id, await RevisionAsync(lab, id));
        await work.CommitAsync(JobLab.Token);
        await lab.WaitForAsync(child, "waiting");
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_input WHERE job_id = $1", child));
        await instance.Call(Contact).Jobs.SendInputAsync(child, "approval", new Note("second"), JobLab.Token);
        await lab.WaitForAsync(child, "succeeded");
        Assert.Equal("second", await lab.ScalarAsync<string>("SELECT result->>'text' FROM portaqor.job WHERE id = $1", child));
    }

    [Fact]
    public async Task A_new_submission_rechecks_the_contact_and_record_now_and_again_at_execution()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = await lab.StartAsync();
        var row = Guid.NewGuid();
        var id = await instance.StartJobAsync("read", new RowInput(row), Contact);
        await lab.WaitForAsync(id, "succeeded");
        var revision = await RevisionAsync(lab, id);
        await instance.StopAsync();
        var api = lab.Add();
        lab.Access.Inactive[Contact] = true;
        await RefusedAsync(api, id, revision, ErrorCode.Denied);
        Assert.Equal(TimeSpan.Zero, lab.Access.Asked.Last().MaxAge);
        lab.Access.Inactive.Clear();
        lab.Access.RefusedRows[row] = true;
        await RefusedAsync(api, id, revision, ErrorCode.Denied);
        lab.Access.RefusedRows.Clear();
        lab.Access.IsDown = true;
        await RefusedAsync(api, id, revision, ErrorCode.Unavailable);
        lab.Access.IsDown = false;
        var (work, child) = await PrepareAsync(api, id, revision);
        await work.CommitAsync(JobLab.Token);
        Assert.Equal(row, await lab.ScalarAsync<Guid>("SELECT record_id FROM portaqor.job WHERE id = $1", child));
        lab.Access.Inactive[Contact] = true;
        await api.StartAsync();
        await lab.WaitForAsync(child, "denied");
        Assert.Equal(TimeSpan.Zero, lab.Access.Asked.Last().MaxAge);
    }

    [Fact]
    public async Task Limits_and_a_changed_source_roll_back_the_reservation_and_history()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var worker = await lab.StartAsync();
        var id = await worker.StartJobAsync("report", new Note("ok"), Contact);
        await lab.WaitForAsync(id, "succeeded");
        await worker.StopAsync();
        var api = lab.Add(new JobInstanceOptions { Settings = new Dictionary<string, string?> { ["Portaqor:Workers:UnfinishedPerContact"] = "1" } });
        var revision = await RevisionAsync(lab, id);
        await RefusedAsync(api, id, revision + 1, ErrorCode.Conflict);
        var changed = await PrepareAsync(api, id, revision);
        await lab.ExecuteAsync("UPDATE portaqor.job SET revision = revision + 1 WHERE id = $1", id);
        Assert.Equal(ErrorCode.Conflict, await CommitAsync(changed.Work));
        await api.StartJobAsync("report", new Note("occupied"), Contact);
        var full = await PrepareAsync(api, id, revision + 1);
        Assert.Equal(ErrorCode.Limited, await CommitAsync(full.Work));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE resubmitted_as IS NOT NULL OR resubmitted_from IS NOT NULL"));
        Assert.DoesNotContain("resubmitted", await lab.TimelineAsync(id));
    }

    [Theory]
    [InlineData("job_type = 'normal'")]
    [InlineData("job_version = 2")]
    [InlineData("context = jsonb_set(context, '{publicStart}', 'true')")]
    [InlineData("input = '{}'")]
    [InlineData("file_id = gen_random_uuid()")]
    [InlineData("state = 'cancelled'")]
    [InlineData("state = 'denied'")]
    [InlineData("state = 'partly_succeeded'")]
    [InlineData("originator_kind = 'system', contact_id = NULL, originator_name = 'erp'")]
    [InlineData("originator_kind = 'visitor', contact_id = NULL, is_public = true, public_key_hash = 'x'")]
    [InlineData("environment = 'other'")]
    public async Task Only_an_eligible_stored_contact_job_can_be_resubmitted(string change)
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = lab.Add();
        var id = await instance.StartJobAsync("report", new Note("ok"), Contact);
        await RefusedAsync(instance, id, 1, ErrorCode.Conflict);
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'succeeded', finished_at = now() WHERE id = $1", id);
        await lab.ExecuteAsync($"UPDATE portaqor.job SET {change} WHERE id = $1", id);
        await RefusedAsync(instance, id, 1, ErrorCode.Conflict);
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
    }

    private static Task<int> RevisionAsync(JobLab lab, Guid id) => lab.ScalarAsync<int>("SELECT revision FROM portaqor.job WHERE id = $1", id);

    private static async Task RefusedAsync(JobInstance instance, Guid id, int revision, ErrorCode code) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<PortaqorException>(() => PrepareAsync(instance, id, revision))).Code);

    private static async Task<(UnitOfWork Work, Guid Id)> PrepareAsync(JobInstance instance, Guid id, int revision)
    {
        var work = instance.Units.Begin();
        return (work, await instance.Services.GetRequiredService<IJobControl>().ResubmitAsync(work, id, revision, "staff:1", JobLab.Token));
    }

    private static async Task<ErrorCode?> CommitAsync(UnitOfWork work)
    {
        try
        {
            await work.CommitAsync(JobLab.Token);
            return null;
        }
        catch (PortaqorException exception)
        {
            return exception.Code;
        }
    }
}
