using System.Text.Json.Nodes;
using Portaqor.Performance;
using Portaqor.Performance.Lab;

namespace Portaqor.Tests.Performance;

public sealed class OverloadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Both_phases_keep_their_targets_and_count_each_failure_once(bool fixedCallers)
    {
        var metrics = JsonNode.Parse("""
            {
              "ok": {"values":{"count":80, "p(95)":7}},
              "refused": {"values":{"count":9}},
              "refused_bare": {"values":{"count":2}},
              "errors": {"values":{"count":11}},
              "status_0": {"values":{"count":8}},
              "status_429": {"values":{"count":5}},
              "status_503": {"values":{"count":4}},
              "status_500": {"values":{"count":2}},
              "status_other": {"values":{"count":1}},
              "transport_1050": {"values":{"count":6}},
              "transport_1220": {"values":{"count":1}},
              "transport_other": {"values":{"count":1}},
              "iterations": {"values":{"count":100}},
              "http_reqs": {"values":{"count":101}},
              "dropped_iterations": {"values":{"count":3}},
              "vus": {"values":{"value":2,"max":15}},
              "vus_max": {"values":{"max":20}},
              "http_req_blocked": {"values":{"p(95)":3}},
              "http_req_connecting": {"values":{"p(95)":4}},
              "http_req_waiting": {"values":{"p(95)":5}}
            }
            """)!;
        var report = new Report();
        CallScenarios.OverloadPhase(report, metrics, "normal", fixedCallers: false);
        CallScenarios.OverloadPhase(report, metrics, "over", fixedCallers);
        var measured = report.Metrics.ToDictionary(metric => metric.Name, StringComparer.Ordinal);

        foreach (var phase in new[] { "normal", "over" })
        {
            double Count(string name) => measured[$"{phase}.{name}"].Value;
            Assert.Equal(80, Count("accepted"));
            Assert.Equal(7, Count("accepted.p95"));
            Assert.Equal(3, Count("not.sent"));
            Assert.Equal(9, Count("refused"));
            Assert.Equal(Count("refused"), Count("refused.429") + Count("refused.503"));
            Assert.Equal(2, Count("refused.without.pause"));
            Assert.Equal(11, Count("errors"));
            Assert.Equal(Count("errors"), Count("closed") + Count("errors.500") + Count("errors.other"));
            Assert.Equal(Count("closed"), Count("transport.1050") + Count("transport.1220") + Count("transport.other"));
            Assert.DoesNotContain($"{phase}.errors.0", measured.Keys);
            Assert.Equal(100, Count("iterations"));
            Assert.Equal(101, Count("http.requests"));
            Assert.Equal(15, Count("callers.peak"));
            Assert.Equal(20, Count("callers.max"));
            Assert.Equal(3, Count("blocked.p95"));
            Assert.Equal(4, Count("connecting.p95"));
            Assert.Equal(5, Count("waiting.p95"));
        }

        Assert.True(measured["normal.errors"].MissesTarget);
        Assert.False(measured["normal.refused.without.pause"].MissesTarget);
        Assert.Equal(!fixedCallers, measured["over.errors"].MissesTarget);
        Assert.Equal(fixedCallers, measured["over.refused.without.pause"].MissesTarget);
        Assert.Equal(Better.Lower, measured["over.errors"].Better);
        Assert.Equal(fixedCallers ? Better.Lower : Better.None, measured["over.refused.without.pause"].Better);
        Assert.Equal(Better.None, measured["over.closed"].Better);
    }
}
