using System.Text.Json.Nodes;
using Portaqor.Performance;
using Portaqor.Performance.Lab;

namespace Portaqor.Tests.Performance;

public sealed class StreamStressTests
{
    [Fact]
    public void Delayed_resets_and_attempts_in_excluded_windows_are_visible_without_changing_the_old_count()
    {
        var report = new Report();
        var recovery = JsonNode.Parse("""
            {"name":"recovery-news","resetsPosition":0,"resetsDelayed":5000,"refused":0,"failures":0,"unauthorized":0,"publishFailed":0}
            """)!;
        var lost = JsonNode.Parse("""
            {"name":"lost","resetsPosition":2,"resetsDelayed":3,"refused":5,"failures":6,"unauthorized":1,"publishFailed":7}
            """)!;
        StreamScenarios.RecordStreamTotals(report, [recovery, lost]);
        var metrics = report.Metrics.ToDictionary(metric => metric.Name, StringComparer.Ordinal);
        Assert.Equal(new Metric("total.resets", 2, "resets", Better.Lower, Slack: 1), metrics["total.resets"]);
        Assert.Equal(5003, metrics["total.resets.delayed"].Value);
        Assert.Equal(5000, metrics["recovery-news.resets.delayed"].Value);
        Assert.Equal(5005, metrics["all.resets"].Value);
        Assert.Equal(5, metrics["all.refused"].Value);
        Assert.Equal(6, metrics["all.failures"].Value);
        Assert.Equal(1, metrics["all.unauthorized"].Value);
        Assert.Equal(7, metrics["all.publishFailed"].Value);
        Assert.All(report.Metrics.Where(m => m.Name != "total.resets"), m => Assert.Equal(Better.None, m.Better));
    }

    [Fact]
    public void Only_explicit_immediate_recovery_changes_the_settings_of_the_comparison()
    {
        var scenario = StreamScenarios.All.Single(scenario => scenario.Name == "streams-stress");
        var ordinary = Settings.Create(scenario.Settings, new Dictionary<string, string>());
        var immediate = Settings.Create(scenario.Settings, new Dictionary<string, string> { ["immediate"] = "true" });
        Assert.DoesNotContain("immediate", ordinary.All.Keys);
        Assert.Equal("true", immediate["immediate"]);
        Assert.Equal(ordinary["recovery"], immediate["recovery"]);
        Assert.Throws<ArgumentException>(() => Settings.Create(scenario.Settings, new Dictionary<string, string> { ["recovery"] = "0s" }));
        Assert.Throws<ArgumentException>(() => Settings.Create(new Dictionary<string, string>(), new Dictionary<string, string> { ["immediate"] = "true" }));
    }

    [Theory]
    [InlineData("recovery-news", 121700, 121.7, true)]
    [InlineData("recovery-events", 60000, 60, false)]
    [InlineData("recovery-events", 60001, 60.001, true)]
    public void Recovery_includes_the_time_before_the_first_normal_send(string phase, long delay, double seconds, bool missed)
    {
        var report = new Report();
        var slices = new JsonArray(new JsonObject { ["firstSent"] = 1000L + delay, ["p95"] = 10d });
        StreamScenarios.RecordStressRecovery(report, phase, 1000, 5, slices, TimeSpan.FromSeconds(90));
        var metrics = report.Metrics.ToDictionary(metric => metric.Name, StringComparer.Ordinal);

        Assert.Equal(0, metrics[$"{phase}.seconds"].Value);
        Assert.Equal(60, metrics[$"{phase}.seconds"].Target);
        Assert.Equal(seconds, metrics[$"{phase}.elapsed"].Value);
        Assert.Equal(missed, metrics[$"{phase}.elapsed"].MissesTarget);
    }

    [Fact]
    public void A_later_slow_slice_and_a_gap_between_sends_count_toward_recovery()
    {
        var report = new Report();
        var slices = JsonNode.Parse("""
            [{"firstSent":1200,"p95":20},{"firstSent":11000,"p95":56},{"firstSent":72000,"p95":55}]
            """)!.AsArray();
        StreamScenarios.RecordStressRecovery(report, "recovery-news", 1000, 5, slices, TimeSpan.FromSeconds(90));
        var metrics = report.Metrics.ToDictionary(metric => metric.Name, StringComparer.Ordinal);

        Assert.Equal(20, metrics["recovery-news.seconds"].Value);
        Assert.Equal(71, metrics["recovery-news.elapsed"].Value);
        Assert.True(metrics["recovery-news.elapsed"].MissesTarget);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"firstSent":999,"p95":10}]""")]
    [InlineData("""[{"firstSent":1200,"p95":300}]""")]
    public void A_window_without_a_recovered_slice_cannot_pass(string json)
    {
        var report = new Report();
        StreamScenarios.RecordStressRecovery(report, "recovery-news", 1000, 5, JsonNode.Parse(json)!.AsArray(), TimeSpan.FromSeconds(20));
        Assert.Contains(report.Metrics, metric => metric.Name == "recovery-news.unobserved" && metric.MissesTarget);
    }
}
