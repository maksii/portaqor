using System.Globalization;

namespace Portaqor.Performance.Lab;

internal enum Verdict
{
    Pass = 0,

    /// <summary>A value is worse than the last accepted run by more than the margin, or a promise is missed.</summary>
    Fail = 1,

    /// <summary>The runs cannot be compared: another machine, other settings or another scenario.</summary>
    NotComparable = 3,
}

/// <summary>Judges a run against its promises and against the last accepted run.</summary>
internal static class Judgement
{
    public const double DefaultMargin = 0.2;

    public static (Verdict Verdict, IReadOnlyList<string> Findings) Judge(Result current, Result? accepted, double margin = DefaultMargin)
    {
        var findings = current.Metrics.Where(metric => metric.MissesTarget)
            .Select(metric => $"MISSED  {metric.Name} is {Show(metric.Value)} {metric.Unit}, the promise is {(metric.Better == Better.Higher ? "at least" : "at most")} {Show(metric.Target!.Value)}")
            .ToList();
        var verdict = findings.Count == 0 ? Verdict.Pass : Verdict.Fail;
        if (accepted is null) return (verdict, findings);

        var different = Differences(current, accepted).ToList();
        if (different.Count > 0)
            return (Verdict.NotComparable, [.. findings, .. different.Select(difference => $"DIFFERENT  {difference}")]);

        var measured = current.Metrics.ToDictionary(metric => metric.Name, StringComparer.Ordinal);
        foreach (var before in accepted.Metrics.Where(metric => metric.Better != Better.None))
        {
            if (!measured.TryGetValue(before.Name, out var now) || double.IsNaN(now.Value))
            {
                findings.Add($"MISSING  {before.Name} was measured in the accepted run and not in this one");
                verdict = Verdict.Fail;
                continue;
            }

            var limit = before.Better == Better.Lower
                ? (before.Value * (1 + margin)) + before.Slack
                : (before.Value * (1 - margin)) - before.Slack;
            if (before.Better == Better.Lower ? now.Value > limit : now.Value < limit)
            {
                findings.Add($"WORSE  {before.Name} is {Show(now.Value)} {now.Unit}, the accepted run had {Show(before.Value)}, the limit is {Show(limit)}");
                verdict = Verdict.Fail;
            }
        }

        return (verdict, findings);
    }

    private static IEnumerable<string> Differences(Result current, Result accepted)
    {
        if (current.Scenario != accepted.Scenario) yield return $"the scenario is {current.Scenario}, the accepted run is {accepted.Scenario}";
        var (now, before) = (current.Machine, accepted.Machine);
        if ((now.Cpu, now.Cores, now.MemoryGb, now.DockerCpus, now.DockerMemoryGb) != (before.Cpu, before.Cores, before.MemoryGb, before.DockerCpus, before.DockerMemoryGb))
            yield return $"the machine is {now.Cpu}, {now.Cores} cores; the accepted run was on {before.Cpu}, {before.Cores} cores";
        foreach (var name in current.Settings.Keys.Union(accepted.Settings.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            current.Settings.TryGetValue(name, out var a);
            accepted.Settings.TryGetValue(name, out var b);
            if (a != b) yield return $"the setting {name} is {a ?? "not set"}, the accepted run had {b ?? "not set"}";
        }
    }

    private static string Show(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
