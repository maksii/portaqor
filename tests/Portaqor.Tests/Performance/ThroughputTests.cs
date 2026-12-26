using System.Text.Json.Nodes;
using Portaqor.Performance;
using Portaqor.Performance.Lab;

namespace Portaqor.Tests.Performance;

public sealed class ThroughputTests
{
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
