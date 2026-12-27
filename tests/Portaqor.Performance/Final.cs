using System.Globalization;
using System.Text;
using Portaqor.Performance.Lab;

namespace Portaqor.Performance;

/// <summary>
/// The runs that count, one after the other, on a quiet machine, and one report of all of them. Every run is that of the command
/// <c>run</c> with the settings below, so one of them can be repeated alone. <c>rehearsal=true</c> runs the same with short times: it shows that
/// the plan works, and its numbers are no evidence.
/// </summary>
internal static class Final
{
    /// <param name="Scenario">As on the command line of <c>run</c>.</param>
    /// <param name="Settings">Of the run that counts. No load is longer than one hour.</param>
    /// <param name="Short">Of a rehearsal.</param>
    internal sealed record Step(string Scenario, string Settings, string Short);

    public static readonly IReadOnlyList<Step> Plan =
    [
        new("calls", "duration=3m", "duration=30s warmup=5s"),
        new("throughput", "duration=3m", "duration=30s warmup=5s"),
        new("save", "duration=3m", "duration=30s warmup=5s"),
        new("platform-save", "duration=1m", "duration=20s"),
        new("flood", "duration=1m", "duration=15s pairs=1 warmup=5s"),
        new("greedy", "duration=1m", "duration=15s pairs=1 warmup=5s"),
        new("slowservice", "duration=1m", "duration=15s pairs=1 warmup=5s"),
        new("overload", "duration=2m", "duration=20s warmup=5s"),
        // Bounded by the processor alone, and the same load on a web server without Portaqor
        new("overload", "duration=2m warmup=60s mix=ping:1 cpus=0.5 delay=20 times=recorded", "duration=15s warmup=5s mix=ping:1 cpus=0.5 delay=20 times=recorded"),
        new("overload", "duration=2m warmup=60s mix=ping:1 cpus=0.5 delay=20 times=recorded target=bare", "duration=15s warmup=5s mix=ping:1 cpus=0.5 delay=20 times=recorded target=bare"),
        new("scale", "duration=1m", "duration=10s"),
        new("stress", "peak=8000 duration=170s", "before=10s up=15s hold=10s after=30s duration=65s warmup=5s"),
        new("streams-5000", "idle=3m duration=3m", "idle=20s duration=20s fanout=10s after=10s"),
        new("streams-15000", "", "idle=20s duration=20s fanout=10s down=10s after=10s"),
        new("streams-contacts", "", "settle=45s idle=60s after=5s"),
        new("streams-stress", "", "step=10s recovery=20s"),
        new("jobstart", "", "duration=20s warmup=5s"),
        new("jobstart-nolisten", "", "duration=20s warmup=5s"),
        new("jobrate", "duration=1h sample=1m", "duration=40s sample=10s"),
        new("bulk", "", "rows=60000 warmrows=5000 pairs=1"),
        new("bulk-pages", "duration=1m pairs=3", "duration=15s pairs=1 warmup=5s"),
        new("fairness", "", "waiting=2000 probes=5"),
        new("jobstress", "", "base=20s ramp=10s hold=15s back=40s"),
        new("endurance", "", "duration=200s drain=100s sample=10s every=20s calm=20s throttled=10s away=15s down=10s frozen=40s sinkdown=4s burstjobs=200 bursthooks=100"),
    ];

    public static async Task<int> RunAsync(string root, Dictionary<string, string> options, double margin, CancellationToken cancellationToken)
    {
        var rehearsal = options.Remove("rehearsal", out var given) && bool.Parse(given);
        var only = options.Remove("only", out var names) ? names.Split(',') : null;
        var name = options.Remove("name", out var prefix) ? prefix : Environment.GetEnvironmentVariable("PORTAQOR_TESTS_NAME") ?? "lab";
        if (options.Count > 0) throw new ArgumentException($"final takes rehearsal=true, only=scenario,..., name and margin, not {string.Join(", ", options.Keys)}.");
        var unknown = only?.Except(Plan.Select(step => step.Scenario), StringComparer.Ordinal).ToList();
        if (unknown is { Count: > 0 }) throw new ArgumentException($"The plan has no scenario {string.Join(", ", unknown)}.");

        // Everything is checked before the first run: a typing error must not show after five hours.
        var steps = Plan.Where(step => only is null || only.Contains(step.Scenario))
            .Select(step =>
            {
                var scenario = Scenarios.All.Single(s => s.Name == step.Scenario);
                var words = rehearsal ? step.Short : step.Settings;
                var settings = Settings.Create(scenario.Settings,
                    words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => word.Split('=', 2)).ToDictionary(part => part[0], part => part[1], StringComparer.Ordinal));
                return (Scenario: scenario, Words: words, Settings: settings);
            }).ToList();

        var started = DateTimeOffset.UtcNow;
        var file = Path.Combine(root, "artifacts", "performance",
            $"{started.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-final{(rehearsal ? "-rehearsal" : "")}.md");
        var done = new List<Entry>();
        foreach (var (scenario, words, settings) in steps)
        {
            if (cancellationToken.IsCancellationRequested) break;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Entry entry;
            try
            {
                var result = await Runner.RunScenarioAsync(root, scenario, settings, name, cancellationToken);
                var accepted = Runner.AcceptedFile(root, scenario.Name);
                // A rehearsal has other settings than an accepted run, so it is judged by the promises only.
                var (verdict, findings) = Judgement.Judge(result, !rehearsal && File.Exists(accepted) ? Result.Read(accepted) : null, margin);
                entry = new Entry(scenario, words, clock.Elapsed, result, verdict, findings, null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await Console.Error.WriteLineAsync($"{scenario.Name} did not run: {exception}".AsMemory(), CancellationToken.None);
                entry = new Entry(scenario, words, clock.Elapsed, null, null, [], exception.Message);
            }

            done.Add(entry);
            foreach (var finding in entry.Findings) Console.WriteLine($"  {finding}");
            // Written again after every run, so that a run that is stopped leaves the report of what ran.
            await File.WriteAllTextAsync(file, Report(done, steps.Count, rehearsal, started), cancellationToken);
        }

        Console.WriteLine($"Report: {file}");
        return done.Count < steps.Count || done.Any(entry => entry.Result is null) ? 2
            : done.Any(entry => entry.Verdict is Verdict.Fail) ? 1
            : done.Any(entry => entry.Verdict is Verdict.NotComparable) ? 3 : 0;
    }

    private sealed record Entry(
        Scenario Scenario, string Words, TimeSpan Took, Result? Result, Verdict? Verdict, IReadOnlyList<string> Findings, string? Error);

    private static string Report(List<Entry> done, int planned, bool rehearsal, DateTimeOffset started)
    {
        var text = new StringBuilder();
        void Line(FormattableString line) => text.Append(line.ToString(CultureInfo.InvariantCulture)).Append('\n');

        Line($"# Performance, {(rehearsal ? "REHEARSAL with short times: the numbers are no evidence" : "final runs")}");
        Line($"");
        if (done.Select(entry => entry.Result).FirstOrDefault(result => result is not null) is { } first)
        {
            var machine = first.Machine;
            Line($"- Started {started:yyyy-MM-dd HH:mm}Z at commit {first.Commit}{(first.Dirty ? " with changes that are not committed" : "")}.");
            Line($"- {machine.Cpu}, {machine.Cores} cores, {machine.MemoryGb} GB; {machine.Os}; Docker {machine.Docker} with {machine.DockerCpus} CPUs and {machine.DockerMemoryGb} GB.");
            foreach (var (key, value) in first.Versions.Where(entry => !entry.Key.Contains('/', StringComparison.Ordinal))) Line($"- {key} {value}");
        }

        Line($"- {done.Count} of {planned} runs so far.");
        Line($"");
        Line($"| Scenario | Result | Missed promises | Others on the machine, mean cores | Disturbed | Flush alone / in the run, ms | Minutes |");
        Line($"| --- | --- | --- | --- | --- | --- | --- |");
        foreach (var entry in done)
        {
            var result = entry.Result;
            var missed = result is null ? "" : string.Join(", ", result.Metrics.Where(metric => metric.MissesTarget).Select(metric => metric.Name));
            Line($"| {entry.Scenario.Name} | {Word(entry.Verdict)} | {missed} | {result?.Load?.OutsideCoresMean} | {(result?.Load?.Disturbed == true ? "yes" : "no")} | {result?.Flush?.FdatasyncMs} / {result?.Flush?.WalFsyncDuringRunMs} | {entry.Took.TotalMinutes:0.0} |");
        }

        foreach (var entry in done)
        {
            Line($"");
            Line($"## {entry.Scenario.Name}");
            Line($"");
            Line($"{entry.Scenario.Summary}. Command: `run {entry.Scenario.Name}{(entry.Words.Length > 0 ? " " : "")}{entry.Words}`");
            Line($"");
            if (entry.Result is not { } result)
            {
                Line($"Did not run: {entry.Error}");
                continue;
            }

            foreach (var finding in entry.Findings) Line($"- {finding}");
            if (entry.Findings.Count > 0) Line($"");
            Line($"| Value | Measured | Unit | Promise |");
            Line($"| --- | --- | --- | --- |");
            foreach (var metric in result.Metrics)
            {
                var promise = metric.Target is { } target
                    ? string.Create(CultureInfo.InvariantCulture, $"{(metric.Better == Better.Higher ? "at least" : "at most")} {target:0.###}{(metric.MissesTarget ? " **missed**" : "")}")
                    : "";
                Line($"| {metric.Name} | {metric.Value:0.###} | {metric.Unit} | {promise} |");
            }

            if (result.LoadByPhase is { Count: > 0 } phases)
            {
                Line($"");
                Line($"| Phase | Samples | Outside cores, mean / peak | Other containers | Disturbed | Containers, mean / peak cores and peak memory |");
                Line($"| --- | --- | --- | --- | --- | --- |");
                foreach (var (phase, load) in phases)
                    Line($"| {phase} | {load.Samples} | {load.OutsideCoresMean} / {load.OutsideCoresMax} | {load.OtherContainers} | {(load.Disturbed ? "yes" : "no")} | {Usage(load)} |");
            }
            else if (result.Load?.Containers.Count > 0)
            {
                Line($"");
                Line($"Containers, mean and most cores, most memory: {Usage(result.Load)}.");
            }
        }

        return text.ToString();

        static string Usage(MachineLoad load) => string.Join("; ", load.Containers.Select(c => string.Create(CultureInfo.InvariantCulture,
            $"{c.Key} {c.Value.CpuMean:0.##}/{c.Value.CpuMax:0.##} cores {c.Value.MemoryMaxMb:0} MB")));

        static string Word(Verdict? verdict) => verdict switch
        {
            Lab.Verdict.Pass => "pass",
            Lab.Verdict.Fail => "**FAIL**",
            Lab.Verdict.NotComparable => "not comparable",
            _ => "**did not run**",
        };
    }
}
