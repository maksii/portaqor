using System.Text.Json.Nodes;
using Portaqor.Performance;
using Portaqor.Performance.Lab;
using Portaqor.TestKit;

namespace Portaqor.Tests.Performance;

/// <summary>How the performance lab judges a run. The measurements are the commands of <c>tests/Portaqor.Performance</c>.</summary>
public sealed class JudgementTests
{
    [Fact]
    public void The_lab_can_read_the_processor_times_of_this_machine()
    {
        var (busy, total) = Machines.Times();
        Assert.True(total > 0);
        Assert.InRange(busy, 0, total);
    }

    private static Result Run(double p95 = 10, double calls = 200, double failed = 0, string rate = "200", string cpu = "A processor", string? slow = null) => new()
    {
        Scenario = "smoke",
        Time = DateTimeOffset.UnixEpoch,
        Commit = "abc",
        Dirty = false,
        Machine = new Machine(cpu, 8, 32, "any", "29", 8, 16),
        Versions = new Dictionary<string, string>(),
        Settings = new Dictionary<string, string> { ["rate"] = rate },
        SlowOnPurpose = slow,
        Metrics =
        [
            new Metric("read.p95", p95, "ms", Better.Lower, Slack: 2),
            new Metric("calls", calls, "1/s", Better.Higher),
            new Metric("failed", failed, "calls", Better.Lower, Target: 0),
            new Metric("events.published", 5, "events", Better.None),
        ],
    };

    [Fact]
    public void A_value_within_the_margin_and_the_slack_passes()
    {
        var (verdict, findings) = Judgement.Judge(Run(p95: 14, calls: 160), Run());

        Assert.Equal(Verdict.Pass, verdict);
        Assert.Empty(findings);
    }

    [Theory]
    [InlineData(14.1, 200, "WORSE  read.p95")]
    [InlineData(10, 159, "WORSE  calls")]
    public void A_value_worse_than_the_margin_fails(double p95, double calls, string finding)
    {
        var (verdict, findings) = Judgement.Judge(Run(p95, calls), Run(), 0.2);

        Assert.Equal(Verdict.Fail, verdict);
        Assert.StartsWith(finding, Assert.Single(findings), StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_made_slow_on_purpose_is_still_compared()
    {
        var (verdict, _) = Judgement.Judge(Run(p95: 60, slow: "50"), Run());

        Assert.Equal(Verdict.Fail, verdict);
    }

    [Fact]
    public void A_missed_promise_fails_also_without_an_accepted_run()
    {
        var (verdict, findings) = Judgement.Judge(Run(failed: 1), accepted: null);

        Assert.Equal(Verdict.Fail, verdict);
        Assert.StartsWith("MISSED  failed", Assert.Single(findings), StringComparison.Ordinal);
    }

    [Fact]
    public void A_value_that_is_no_longer_measured_fails()
    {
        var current = Run();

        var (verdict, findings) = Judgement.Judge(current with { Metrics = [.. current.Metrics.Where(metric => metric.Name != "read.p95")] }, Run());

        Assert.Equal(Verdict.Fail, verdict);
        Assert.StartsWith("MISSING  read.p95", Assert.Single(findings), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("500", "A processor")]
    [InlineData("200", "Another processor")]
    public void Runs_of_other_settings_or_machines_are_not_compared(string rate, string cpu)
    {
        var (verdict, findings) = Judgement.Judge(Run(p95: 500, rate: rate, cpu: cpu), Run());

        Assert.Equal(Verdict.NotComparable, verdict);
        Assert.All(findings, finding => Assert.StartsWith("DIFFERENT", finding, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(4, 0, 20, false)]
    [InlineData(7, 0, 20, true)]
    [InlineData(4, 8, 20, false)]
    [InlineData(5, 8, 20, true)]
    public void Disturbed_is_more_than_a_third_of_the_cores_outside_the_containers(double outside, double lab, int cores, bool disturbed) =>
        Assert.Equal(disturbed, MachineLoad.IsDisturbed(outside, lab, cores));

    [Fact]
    public void A_bare_control_measures_the_busy_server_separately_from_the_idle_product()
    {
        var report = new Report();
        report.RecordLoad("over.", new MachineLoad(1, 2, 0, false, 60, new Dictionary<string, ContainerUse>
        {
            ["host-1"] = new(0.01, 0.02, 80),
            ["bare"] = new(0.49, 0.51, 350),
            ["postgres"] = new(0.03, 0.05, 90),
        }));

        var measured = report.Metrics.ToDictionary(metric => metric.Name, StringComparer.Ordinal);
        Assert.Equal(0.01, measured["over.host.cpu"].Value);
        Assert.Equal(80, measured["over.host.memory.max"].Value);
        Assert.Equal(0.03, measured["over.postgres.cpu"].Value);
        Assert.Equal(0.49, measured["over.bare.cpu"].Value);
        Assert.Equal(350, measured["over.bare.memory.max"].Value);

        var current = Run() with { Metrics = report.Metrics };
        var earlier = current with { Metrics = [.. report.Metrics.Where(metric => !metric.Name.StartsWith("over.bare.", StringComparison.Ordinal))] };
        Assert.Equal(Verdict.Pass, Judgement.Judge(current, earlier).Verdict);
        Assert.Equal(Verdict.Fail, Judgement.Judge(earlier, current).Verdict);
    }

    [Theory]
    [InlineData(0, 5, 10)]
    [InlineData(-1, 5, 10, "open.timeouts")]
    [InlineData(5, -1, 10, "cycle2.open.timeouts")]
    [InlineData(5, 10, -1, "cycle3.open.timeouts")]
    public void Every_stream_opening_must_finish_even_if_all_streams_are_ready_later(double first, double second, double third, string? missed = null)
    {
        var report = new Report();
        StreamScenarios.RecordOpening(report, 1, first);
        StreamScenarios.RecordOpening(report, 2, second);
        StreamScenarios.RecordOpening(report, 3, third);
        var ready = new Metric("streams.ready", 5000, "streams", Better.Higher, Target: 5000);
        report.Add(ready);
        var current = Run() with { Metrics = report.Metrics };
        var earlier = current with { Metrics = [new Metric("open.seconds", 5, "s", Better.None), ready] };
        var (verdict, findings) = Judgement.Judge(current, earlier);

        Assert.Equal(missed is null ? Verdict.Pass : Verdict.Fail, verdict);
        Assert.Equal(verdict, Judgement.Judge(current, null).Verdict);
        if (missed is not null) Assert.StartsWith($"MISSED  {missed}", Assert.Single(findings), StringComparison.Ordinal);
        var measured = report.Metrics.ToDictionary(metric => metric.Name, StringComparer.Ordinal);
        Assert.Equal(first, measured["open.seconds"].Value);
        Assert.Equal(second, measured["cycle2.open.seconds"].Value);
        Assert.Equal(third, measured["cycle3.open.seconds"].Value);
        Assert.Equal(3, measured.Values.Count(metric => metric.Name.EndsWith(".timeouts", StringComparison.Ordinal) && metric.Target == 0));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(85, true)]
    public void A_stream_recovery_timeout_fails_even_against_a_run_that_only_measured_time(double back, bool recovered)
    {
        var report = new Report();
        StreamScenarios.RecordRecovery(report, back, JsonNode.Parse("""{"publishFailed":3,"refused":24,"failures":7}""")!);
        var current = Run() with { Metrics = report.Metrics };
        var earlier = current with { Metrics = [new Metric("lost.back", 85, "s", Better.Lower, Slack: 10)] };
        var (verdict, findings) = Judgement.Judge(current, earlier);

        Assert.Equal(recovered ? Verdict.Pass : Verdict.Fail, verdict);
        Assert.Equal(verdict, Judgement.Judge(current, null).Verdict);
        if (!recovered) Assert.StartsWith("MISSED  lost.timeouts", Assert.Single(findings), StringComparison.Ordinal);
        var measured = report.Metrics.ToDictionary(metric => metric.Name, StringComparer.Ordinal);
        Assert.Equal(earlier.Metrics[0] with { Value = back }, measured["lost.back"]);
        Assert.Equal(new Metric("lost.publishFailed", 3, "calls", Better.None), measured["lost.publishFailed"]);
        Assert.Equal(new Metric("lost.refused", 24, "answers", Better.None), measured["lost.refused"]);
        Assert.Equal(new Metric("lost.failures", 7, "attempts", Better.None), measured["lost.failures"]);
    }

    [Fact]
    public void A_disturbed_phase_with_less_outside_work_survives_the_round_trip()
    {
        var report = new Report();
        var calibration = new MachineLoad(2, 3, 1, false, 10, new Dictionary<string, ContainerUse> { ["k6"] = new(1, 2, 100) });
        var overload = new MachineLoad(1, 4, 0, true, 60, new Dictionary<string, ContainerUse> { ["k6"] = new(18, 19, 6000) });
        report.RecordLoad("capacity.", calibration);
        report.RecordLoad("over.", overload);
        var file = Path.Combine(Directory.CreateTempSubdirectory("portaqor-perf-").FullName, "result.json");
        try
        {
            (Run() with { Load = report.Load, LoadByPhase = report.LoadByPhase }).Write(file);
            var result = Result.Read(file);
            Assert.True(result.Load!.Disturbed);
            Assert.Equal(2, result.Load.OutsideCoresMean);
            Assert.False(result.LoadByPhase!["capacity"].Disturbed);
            Assert.True(result.LoadByPhase["over"].Disturbed);
            Assert.Equal(60, result.LoadByPhase["over"].Samples);
            Assert.Equal(overload.Containers["k6"], result.LoadByPhase["over"].Containers["k6"]);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    [Fact]
    public void A_stored_result_reads_back_as_it_was()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("portaqor-perf-").FullName, "result.json");
        try
        {
            Run(p95: 12.5).Write(file);

            var (verdict, findings) = Judgement.Judge(Result.Read(file), Run(p95: 12.5));

            Assert.Equal(Verdict.Pass, verdict);
            Assert.Empty(findings);
            Assert.Equal(12.5, Result.Read(file).Metrics[0].Value);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    [Theory]
    [InlineData("duration=61m")]
    [InlineData("duraton=10s")]
    public void A_typing_error_and_a_run_of_more_than_an_hour_are_refused(string setting)
    {
        var given = setting.Split('=');

        Assert.Throws<ArgumentException>(() => Settings.Create(new Dictionary<string, string>(), new Dictionary<string, string> { [given[0]] = given[1] }));
    }
}
