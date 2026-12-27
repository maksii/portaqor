using System.Text.Json.Nodes;
using Portaqor.Performance;
using Portaqor.Performance.Lab;

namespace Portaqor.Tests.Performance;

public sealed class ThroughputTests
{
    [Theory]
    [InlineData(120007, 359994, 480001, 0)]
    [InlineData(120000, 359994, 479994, 6)]
    public void The_same_measured_shortfall_can_have_different_k6_drop_counts(int cold, int measured, int iterations, int skipped)
    {
        var metrics = JsonNode.Parse($$"""
            {
              "cold": {"values":{"count": {{cold}} } },
              "measured": {"values":{"count": {{measured}} } },
              "iterations": {"values":{"count": {{iterations}} } },
              "http_reqs": {"values":{"count": {{iterations}} } },
              "dropped_iterations": {"values":{"count": {{skipped}} } }
            }
            """)!;
        var report = new Report();
        CallScenarios.ThroughputWindows(report, metrics, 2000, 60, 180);

        var values = report.Metrics.ToDictionary(metric => metric.Name, StringComparer.Ordinal);
        Assert.Equal(4, values["dropped"].Value);
        Assert.True(values["dropped"].MissesTarget);
        Assert.Equal(0, values["cold.not.sent"].Value);
        Assert.Equal(120000, values["cold.expected"].Value);
        Assert.Equal(cold, values["cold.started"].Value);
        Assert.Equal(360000, values["measured.expected"].Value);
        Assert.Equal(measured, values["measured.started"].Value);
        Assert.Equal(480000, values["total.expected"].Value);
        Assert.Equal(cold + measured, values["total.started"].Value);
        Assert.Equal(iterations, values["k6.iterations"].Value);
        Assert.Equal(iterations, values["k6.http.requests"].Value);
        Assert.Equal(skipped, values["k6.dropped.iterations"].Value);
        Assert.All(report.Metrics.Where(metric => metric.Name is not ("calls" or "failed" or "dropped")), metric => Assert.Equal(Better.None, metric.Better));
    }

    [Fact]
    public void An_absent_k6_counter_does_not_claim_zero_drops()
    {
        var report = new Report();
        CallScenarios.ThroughputWindows(report, new JsonObject(), 2000, 60, 180);
        Assert.DoesNotContain(report.Metrics, metric => metric.Name.StartsWith("k6.", StringComparison.Ordinal));
    }

    [Fact]
    public void Cold_statuses_are_separate_from_measured_errors_and_whole_run_counts()
    {
        var metrics = JsonNode.Parse("""
            {
              "cold_status_0": {"values":{"count":2}},
              "cold_status_503": {"values":{"count":4}},
              "cold_status_other": {"values":{"count":1}},
              "cold_refused_bare": {"values":{"count":1}},
              "status_0": {"values":{"count":9}},
              "refused": {"values":{"count":8}}
            }
            """)!;
        var stats = JsonNode.Parse("""
            {"byRequest":{
              "$batch adx_webrole_contact+contact (one contact)":13,
              "$batch contact+powerpagecomponent (one contact)":5,
              "$batch adx_webrole_contact+contact (several contacts)":2,
              "GET contact":7
            }}
            """)!;
        var report = new Report();
        CallScenarios.ThroughputDetails(report, metrics, stats, "10|3");

        var counts = report.Metrics.ToDictionary(metric => metric.Name, metric => metric.Value, StringComparer.Ordinal);
        Assert.Equal(2, counts["cold.status.0"]);
        Assert.Equal(4, counts["cold.status.503"]);
        Assert.Equal(1, counts["cold.status.other"]);
        Assert.Equal(1, counts["cold.refused.without.pause"]);
        Assert.Equal(10, counts["journal.503"]);
        Assert.Equal(3, counts["journal.503.dataverse.queue.full"]);
        Assert.Equal(18, counts["dataverse.one.contact"]);
        Assert.Equal(2, counts["dataverse.several.contacts"]);
        Assert.All(report.Metrics, metric => Assert.Equal(Better.None, metric.Better));
    }

    [Fact]
    public void A_clean_run_needs_no_failure_samples()
    {
        var report = new Report();
        CallScenarios.ThroughputDetails(report, new JsonObject(), JsonNode.Parse("""{"byRequest":{}}""")!, "0|0");
        Assert.DoesNotContain(report.Metrics, metric => metric.Name.StartsWith("cold.status.", StringComparison.Ordinal));
        Assert.All(report.Metrics, metric => Assert.Equal(0, metric.Value));
    }
}
