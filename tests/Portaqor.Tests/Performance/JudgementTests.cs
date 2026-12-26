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
