using System.Text.Json;

namespace Portaqor.Admin;

/// <summary>Reasons to inspect an existing view. These thresholds never change how the service accepts work.</summary>
internal sealed record DashboardSignal(bool Critical, string Title, string Advice, string Link)
{
    private const int HighWaterPercent = 90;

    public static IReadOnlyList<DashboardSignal> Find(DashboardSnapshot data, TimeSpan lease)
    {
        var signals = new List<DashboardSignal>();
        if (data.Dependencies.Values.Contains(false))
            signals.Add(new(true, "Connection check failed", "Check the unavailable service on this instance and compare it with other instances.", "#connections"));
        if (data.UnsupportedJobs > 0)
            signals.Add(new(true, "No compatible worker", "Compare queued job versions with the versions deployed on active workers.", "#queue"));
        if (data.PausedReceivers > 0)
            signals.Add(new(true, "Webhook delivery paused", "Check the receiver and its last response before resuming delivery.", "/admin/webhooks#receivers"));

        foreach (var service in data.Services.Where(service => service.IsFailing))
            signals.Add(new(true, $"Service {service.Name} fails", "Check whether the service answers and whether its credentials are still valid. Problems and job errors name it.", "#connections"));

        CheckInstances(data.Instances, signals);
        CheckQueue(data, lease, signals);
        if (data.Delayed is null)
            signals.Add(new(false, "Stream counts unavailable", "Check whether every instance has finished starting and can read events from PostgreSQL.", "#instances"));
        else if (data.Delayed is true)
            signals.Add(new(false, "Live updates delayed", "Check PostgreSQL for long transactions and compare connection health across instances.", "#instances"));
        if (data.Fullest is { } fullest && NearLimit(fullest.Total, fullest.Limit))
            signals.Add(new(false, "Live streams at 90% or more", "Compare the instances. Check connection limits and capacity for reconnecting tabs.", "#instances"));
        if (NearLimit(data.Space.Number("file_slots_used")!.Value, data.Space.Number("file_slots")!.Value))
            signals.Add(new(false, "Temporary files at 90% or more", "Inspect old uploads and check that expired files are being removed.", "/admin/temporary"));
        if (data.FailingReceivers > 0)
            signals.Add(new(false, "Webhook retries", "Check recent delivery errors and the next retry time for affected receivers.", "/admin/webhooks#receivers"));
        if (data.Activity.Any(minute => data.At - minute.LastError < TimeSpan.FromMinutes(5)))
            signals.Add(new(false, "Recent server errors", "Find recent 5xx responses in Problems and follow a reference to inspect related logs.", "/admin/problems"));
        return signals;
    }

    /// <summary>Tells instances with the same host name apart. IDs begin with the time, so the end is what differs.</summary>
    public static string ShortId(AdminRow row) => row.Id("id")!.Value.ToString("N")[^8..];

    private static bool NearLimit(long used, long limit) => limit > 0 && used * 100 >= limit * HighWaterPercent;

    private static void CheckQueue(DashboardSnapshot data, TimeSpan lease, List<DashboardSignal> signals)
    {
        if (data.ExpiredLeases > 0)
            signals.Add(new(false, data.ExpiredLeases == 1 ? "Running job without a worker" : $"{data.ExpiredLeases} running jobs without a worker",
                "Their lease has expired and no worker took over. Check that a worker runs which supports these jobs.", "/admin/jobs?state=running"));
        if (data.Ready > 0 && data.JobSlots > 0 && data.OccupiedSlots >= data.JobSlots)
            signals.Add(new(false, "All worker slots busy", "Check long-running jobs and Dataverse limits before adding workers.", "#instances"));
        else if (data.OldestReady is { } wait && wait >= lease)
            signals.Add(new(false, $"Ready job waiting {Parts.Duration(wait)}", "Check the oldest ready job type, its workers and Dataverse response times.", "#queue"));
    }

    private static void CheckInstances(IReadOnlyList<AdminRow> instances, List<DashboardSignal> signals)
    {
        if (instances.Where(row => row.Is("lost")).ToList() is { Count: > 0 } lost)
        {
            signals.Add(new(false, LostTitle(lost),
                "It ended without a clean stop in the last hour. Check why the process ended, for example its memory limit, and whether another one replaced it.", "#instances"));
        }

        bool unavailable = false, throttled = false;
        foreach (var row in instances)
        {
            if (!row.Is("alive") || row.Json("health") is not { ValueKind: JsonValueKind.Object } health) continue;
            foreach (var dependency in health.EnumerateObject())
            {
                if (dependency.Value.ValueKind != JsonValueKind.Object) continue;
                var (failed, paused) = Health(dependency);
                unavailable |= failed;
                throttled |= paused;
            }
        }

        if (unavailable)
            signals.Add(new(true, "Instance reported a failed check", "Compare the last reported dependency checks and timestamps for active instances.", "#instances"));
        if (throttled)
            signals.Add(new(false, "Dataverse requested a pause", "Inspect the affected environment’s limits and waiting requests before increasing concurrency.", "#instances"));
    }

    private static string LostTitle(List<AdminRow> lost) =>
        lost.Count == 1 ? $"Instance lost: {lost[0].Text("name")} {ShortId(lost[0])}"
        : $"{lost.Count} instances lost: {string.Join(", ", lost.Take(3).Select(row => $"{row.Text("name")} {ShortId(row)}"))}{(lost.Count > 3 ? " and more" : "")}";

    private static (bool Failed, bool Paused) Health(JsonProperty dependency)
    {
        bool unavailable = false, throttled = false;
        foreach (var field in dependency.Value.EnumerateObject())
        {
            if (field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetInt64(out var value)) continue;
            if (field.Name == "available" && value == 0) unavailable = true;
            if (dependency.Name == "dataverse" && field.Name.EndsWith(".pause_seconds", StringComparison.Ordinal) && value > 0) throttled = true;
        }
        return (unavailable, throttled);
    }
}
