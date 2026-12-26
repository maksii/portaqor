using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portaqor.Performance.Lab;

namespace Portaqor.Performance;

/// <summary>Values that a scenario measured.</summary>
internal sealed class Report
{
    private readonly List<Metric> _metrics = [];

    public IReadOnlyList<Metric> Metrics => _metrics;

    public void Add(Metric metric) => _metrics.Add(metric);
}

/// <param name="Name">As on the command line.</param>
/// <param name="Summary">One line: what it measures.</param>
/// <param name="Settings">Those that differ from the lab's, and its own.</param>
/// <param name="Run">Warms up, then measures inside <see cref="Containers.MeasureAsync"/>.</param>
internal sealed record Scenario(
    string Name, string Summary, IReadOnlyDictionary<string, string> Settings, Func<Containers, Settings, Report, Task> Run);

internal static class Scenarios
{
    public static readonly IReadOnlyList<Scenario> All =
    [
        new("smoke", "Calls without and with Dataverse at a fixed rate",
            new Dictionary<string, string> { ["rate"] = "200", ["mix"] = "ping:1,read:1" }, CallsAsync),
        .. StreamScenarios.All,
        Endurance.EnduranceScenario.Definition,
        .. CallScenarios.All,
        .. JobScenarios.All,
    ];

    /// <summary>Calls at a fixed arrival rate with k6, after a warm-up of the settings' length that is not measured.</summary>
    public static async Task CallsAsync(Containers containers, Settings settings, Report report)
    {
        var mix = settings["mix"].Split(',').Select(part => part.Split(':'))
            .Select(part => new { op = part[0], weight = double.Parse(part[1], CultureInfo.InvariantCulture) }).ToList();
        Dictionary<string, string> Load(string duration) => new()
        {
            ["BASES"] = string.Join(',', containers.Instances),
            ["MIX"] = JsonSerializer.Serialize(mix),
            ["PAYLOAD"] = settings["payload"],
            ["RATE"] = settings["rate"],
            ["DURATION"] = duration,
        };

        if (settings.Time("warmup") > TimeSpan.Zero) await containers.K6Async("calls.js", Load(settings["warmup"]), settings.Time("warmup") + TimeSpan.FromMinutes(3));
        JsonNode metrics = null!;
        await containers.MeasureAsync(report, async () =>
            metrics = await containers.K6Async("calls.js", Load(settings["duration"]), settings.Time("duration") + TimeSpan.FromMinutes(3)));

        double Value(string metric, string value) => metrics[metric]?["values"]?[value]?.GetValue<double>() ?? 0;
        foreach (var entry in mix)
        {
            var name = $"op_{entry.op}";
            report.Add(new Metric($"{entry.op}.p50", Round(Value(name, "p(50)")), "ms", Better.Lower, Slack: 2));
            report.Add(new Metric($"{entry.op}.p95", Round(Value(name, "p(95)")), "ms", Better.Lower, Slack: 3));
            report.Add(new Metric($"{entry.op}.p99", Round(Value(name, "p(99)")), "ms", Better.Lower, Slack: 10));
        }

        // Time of the product itself, without Dataverse (the header Perf-Added-Ms of the host).
        report.Add(new Metric("added.p95", Round(Value("added", "p(95)")), "ms", Better.Lower, Slack: 2));
        report.Add(new Metric("added.p99", Round(Value("added", "p(99)")), "ms", Better.Lower, Slack: 5));
        report.Add(new Metric("calls", Round(Value("http_reqs", "rate")), "1/s", Better.Higher));
        report.Add(new Metric("failed", Value("failed_calls", "passes"), "calls", Better.Lower, Target: 0));
        // Calls that k6 could not send at the fixed rate: the system or the generator was too slow.
        report.Add(new Metric("dropped", Value("dropped_iterations", "count"), "calls", Better.Lower, Target: 0));
    }

    private static double Round(double value) => Math.Round(value, 3);
}
