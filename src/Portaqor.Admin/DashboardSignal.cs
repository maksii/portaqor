using System.Text.Json;

namespace Portaqor.Admin;

/// <summary>Reasons to inspect an existing view. These thresholds never change how the service accepts work.</summary>
internal sealed record DashboardSignal(bool Critical, string Title, string Advice, string Link)
{
    private const int HighWaterPercent = 90;

    public static IReadOnlyList<DashboardSignal> Find(DashboardSnapshot data, int streamLimit, TimeSpan lease)
    {
        var signals = new List<DashboardSignal>();
        if (data.Dependencies.Values.Contains(false))
            signals.Add(new(true, "Connection check failed", "Check the unavailable service on this instance and compare it with other instances.", "#connections"));
        if (data.UnsupportedJobs > 0)
            signals.Add(new(true, "No compatible worker", "Compare queued job versions with the versions deployed on active workers.", "#queue"));
        if (data.PausedReceivers > 0)
            signals.Add(new(true, "Webhook delivery paused", "Check the receiver and its last response before resuming delivery.", "/admin/webhooks#receivers"));

        CheckInstances(data.Instances, signals);
        if (data.Ready > 0 && data.JobSlots > 0 && data.OccupiedSlots >= data.JobSlots)
            signals.Add(new(false, "All worker slots busy", "Check long-running jobs and Dataverse limits before adding workers.", "#instances"));
        else if (data.OldestReady is { } wait && wait >= lease)
            signals.Add(new(false, $"Ready job waiting {Parts.Duration(wait)}", "Check the oldest ready job type, its workers and Dataverse response times.", "#queue"));

        if (data.Delayed is null)
            signals.Add(new(false, "Stream counts unavailable", "Check whether this instance has finished starting and can read events from PostgreSQL.", "#instances"));
        else if (data.Delayed is true)
            signals.Add(new(false, "Live updates delayed", "Check PostgreSQL for long transactions and compare connection health across instances.", "#instances"));
        if (data.TotalStreams is { } streams && NearLimit(streams, streamLimit))
            signals.Add(new(false, "Live streams at 90% or more", "Check this instance’s connection limits and capacity for reconnecting tabs.", "#instances"));
        if (NearLimit(data.Space.Number("file_slots_used")!.Value, data.Space.Number("file_slots")!.Value))
            signals.Add(new(false, "Temporary files at 90% or more", "Inspect old uploads and check that expired files are being removed.", "/admin/temporary"));
        if (data.FailingReceivers > 0)
            signals.Add(new(false, "Webhook retries", "Check recent delivery errors and the next retry time for affected receivers.", "/admin/webhooks#receivers"));
        if (data.Activity.Any(minute => data.At - minute.LastError < TimeSpan.FromMinutes(5)))
            signals.Add(new(false, "Recent server errors", "Find recent 5xx responses in Problems and follow a reference to inspect related logs.", "/admin/problems"));
        return signals;
    }

    private static bool NearLimit(long used, long limit) => limit > 0 && used * 100 >= limit * HighWaterPercent;

    private static void CheckInstances(IReadOnlyList<AdminRow> instances, List<DashboardSignal> signals)
    {
        bool unavailable = false, throttled = false;
        foreach (var row in instances)
        {
            if (!row.Is("alive") || row.Json("health") is not { ValueKind: JsonValueKind.Object } health) continue;
            foreach (var dependency in health.EnumerateObject())
            {
                if (dependency.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var field in dependency.Value.EnumerateObject())
                {
                    if (field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetInt64(out var value)) continue;
                    if (field.Name == "available" && value == 0) unavailable = true;
                    if (dependency.Name == "dataverse" && field.Name.EndsWith(".pause_seconds", StringComparison.Ordinal) && value > 0) throttled = true;
                }
            }
        }

        if (unavailable)
            signals.Add(new(true, "Instance reported a failed check", "Compare the last reported dependency checks and timestamps for active instances.", "#instances"));
        if (throttled)
            signals.Add(new(false, "Dataverse requested a pause", "Inspect the affected environment’s limits and waiting requests before increasing concurrency.", "#instances"));
    }
}
