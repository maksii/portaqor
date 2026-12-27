using System.Text.Json.Nodes;
using Portaqor.Performance;
using Portaqor.Performance.Lab;

namespace Portaqor.Tests.Performance;

public sealed class OverloadTests
{
    private static IReadOnlyDictionary<string, string> Defaults => CallScenarios.All.Single(scenario => scenario.Name == "overload").Settings;

    [Fact]
    public void A_paired_control_uses_the_product_rates_and_keeps_its_own_settings()
    {
        var options = new Dictionary<string, string> { ["mix"] = "ping:1", ["target"] = "bare" };
        var ordinary = Settings.Create(Defaults, options);
        options["productcapacity"] = "5056";
        var paired = Settings.Create(Defaults, options);

        Assert.DoesNotContain("productcapacity", ordinary.All.Keys);
        Assert.Equal("5056", paired.All["productcapacity"]);
        Assert.Equal(("7000", "30000"), CallScenarios.OverloadRates(ordinary, measured: 10000));
        Assert.Equal(("3539", "15168"), CallScenarios.OverloadRates(paired, measured: 10000));
        options["productcapacity"] = "5056.9";
        Assert.Equal(CallScenarios.OverloadRates(ordinary, measured: 5056.9), CallScenarios.OverloadRates(Settings.Create(Defaults, options), measured: 10000));
    }

    [Theory]
    [InlineData("product", "ping:1", "0", "5056")]
    [InlineData("bare", "read:1", "0", "5056")]
    [InlineData("bare", "ping:1", "5", "5056")]
    [InlineData("bare", "ping:1", "0", "1")]
    [InlineData("bare", "ping:1", "0", "NaN")]
    [InlineData("bare", "ping:1", "0", "1000000000")]
    public void A_paired_rate_requires_an_arrival_rate_control_and_valid_capacity(string target, string mix, string callers, string capacity) =>
        Assert.Throws<ArgumentException>(() => Settings.Create(Defaults, new Dictionary<string, string>
        {
            ["productcapacity"] = capacity, ["target"] = target, ["mix"] = mix, ["callers"] = callers,
        }));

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
              "transport_1050": {"values":{"count":3}},
              "transport_eaddrnotavail": {"values":{"count":2}},
              "transport_1213": {"values":{"count":1}},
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
            Assert.Equal(2, Count("transport.eaddrnotavail"));
            Assert.Equal(1, Count("transport.1213"));
            Assert.Equal(1, Count("transport.1220"));
            Assert.Equal(Count("closed"), Count("transport.1050") + Count("transport.1220") + Count("transport.1213") + Count("transport.eaddrnotavail") + Count("transport.other"));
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
