using System.Text.Json;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Traverse;

namespace Portaqor.Admin.Pages;

/// <summary>One job with everything that happened to it.</summary>
internal sealed class JobPage(AdminQueries queries, SiteRegistry sites, PortaqorSettings settings, Registrations registrations) : StaffPage
{
    public override string Path => "/jobs/{id:guid}";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var id = request.RouteId("id")!.Value;
        var results = await queries.JobAsync(id, cancellationToken);
        if (results[0] is not [var job]) return null;
        var (timeline, steps, inputs, log) = (results[1], results[2], results[3], results[4]);
        var webhook = job.Text("job_type")!.StartsWith("webhook:", StringComparison.Ordinal);
        var sending = webhook ? (await queries.DeliveriesAsync(new ListFilter { Job = id }, cancellationToken)).Rows : [];
        var items = job.Json("first_failed_items")?.Deserialize<ItemFailure[]>(PortaqorJson.Plain) ?? [];

        return new PageContent($"Job {job.Text("job_type")}", Html.Of(
            $"""
            <div class="lead">{JobsPage.Progress(job)}{Parts.Site(job, sites)} {Parts.Reference(job.Text("reference"))}</div>
            {Controls(job, id, timeline, sending, webhook, request)}
            {Parts.Sections(("about", "Details", true), ("timeline", "Timeline", true), ("steps", "Steps", steps.Count > 0), ("items", "Failed items", items.Length > 0),
                ("inputs", "Inputs", inputs.Count > 0), ("sending", "Webhook", sending.Count > 0), ("log", "Log", true))}
            <section aria-labelledby="about"><h2 id="about">About this job</h2>
            {Details(job, id)}
            </section>
            <section aria-labelledby="timeline"><h2 id="timeline">Timeline</h2>
            <p class="hint">Most recent events first.</p>
            {Parts.Cut(timeline, "entries")}
            {Parts.Table("What happened, the newest first", timeline, "No timeline entries are stored.",
                new("Event", row => Parts.State(row.Text("kind"))),
                new("Time", row => Parts.Time(row.Time("at"))),
                new("Attempt", row => Parts.Number(row.Number("attempt")), "number"),
                new("Duration", row => Parts.Milliseconds(row.Number("duration_ms")), "number"),
                new("Details", row => Parts.Notes(row.Json("detail")), "wide"))}
            </section>
            {Html.If(steps.Count > 0, () => Html.Of($"""
                <section aria-labelledby="steps"><h2 id="steps">Finished steps</h2>
                <p class="hint">Retries skip these steps. A new job repeats them.</p>
                {Parts.Cut(steps, "steps")}
                {Parts.Table("Finished steps. They are not repeated by another attempt.", steps, "",
                    new("Step", row => Parts.Text(row.Text("name"))),
                    new("Finished", row => Parts.Time(row.Time("finished_at"))),
                    new("Attempt", row => Parts.Number(row.Number("attempt")), "number"),
                    new("Duration", row => Parts.Milliseconds(row.Number("duration_ms")), "number"),
                    new("Result", row => Parts.Hidden(row.Number("result_bytes")) ?? Parts.None))}
                </section>
                """))}
            {Html.If(items.Length > 0, () => Html.Of($"""
                <section aria-labelledby="items"><h2 id="items">Failed items</h2>
                {Html.If(items.Length < job.Number("failed_items"), () => Html.Of($"""<p class="note warn">Showing the first {items.Length} of {job.Number("failed_items")!.Value} failed items.</p>"""))}
                <ul class="items">{Html.Join(items, item => Html.Of($"""<li><b>Item {item.Index}</b> {item.Reason}</li>"""))}</ul>
                <p class="hint">Items count from 0. The page of the contact can read the same reasons.</p>
                </section>
                """))}
            {Html.If(inputs.Count > 0, () => Html.Of($"""
                <section aria-labelledby="inputs"><h2 id="inputs">Inputs</h2>
                {Parts.Cut(inputs, "inputs")}
                {Parts.Table("What people and systems sent to this job", inputs, "",
                    new("Input", row => Parts.Text(row.Text("name"))),
                    new("Received", row => Parts.Time(row.Time("received_at"))),
                    new("From", row => row.Text("originator_kind") == "deadline" ? Html.Of($"Nobody before the deadline") : Parts.Originator(row, "/admin/jobs")),
                    new("Used for", row => Parts.Text(row.Text("used_by"))),
                    new("Content", row => Parts.Hidden(row.Number("value_bytes")) ?? Parts.None))}
                </section>
                """))}
            {Html.If(sending.Count > 0, () => Html.Of($"""
                <section aria-labelledby="sending"><h2 id="sending">Webhook</h2>{WebhooksPage.Table(sending, sites, request, settings.Paused)}</section>
                """))}
            <section aria-labelledby="log"><h2 id="log">Log</h2>{Parts.Cut(log, "log entries")}{Parts.LogEntries(log)}</section>
            """));
    }

    private Html Controls(AdminRow job, Guid id, IReadOnlyList<AdminRow> timeline, IReadOnlyList<AdminRow> sending, bool webhook, PageRequest request)
    {
        var isFinished = job.Time("finished_at") is not null;
        var failedJob = job.Text("state") == "failed";
        var observed = job.Time("observed_at")!.Value;
        var expiredVisitor = job.Is("is_public") && job.Time("finished_at") < observed - settings.Retention.VisitorJobKeys;
        var canRestart = !expiredVisitor && job.Id("file_id") is null && !webhook && job.Id("resubmitted_as") is null && job.Time("discarded_at") is null;
        var canRetry = failedJob && canRestart;
        var canResubmit = canRestart && CanResubmit(job);
        var running = job.Text("state") == "running";
        return Html.Of(
            $"""
            {Html.If(failedJob, () => Failure(job, timeline, sending))}
            <div class="buttons job-actions">
            {Actions(job, id, isFinished, canRetry, canResubmit, request, settings.Paused)}
            <a class="button" href="/admin/audit?job={id}">Job audit</a>
            <a class="button" href="/admin/jobs/{id}">Refresh</a>
            </div>
            {Html.If(request.CanChange("job.resubmit") && canResubmit, () => Html.Of($"""<p class="hint">Resubmitting repeats every step, including completed ones. Check for duplicate changes first.</p>"""))}
            {Html.If(failedJob && job.Id("file_id") is not null, () => Html.Of($"""<p class="note warn">The temporary file expired when the job ended. Ask the user to upload the file again to start a new job.</p>"""))}
            {Html.If(failedJob && expiredVisitor, () => Html.Of($"""<p class="note warn">The visitor key expired. Ask the visitor to start a new job.</p>"""))}
            {Html.If(job.Time("discarded_at") is not null, () => Html.Of($"""<p class="hint">This job does not keep what people entered and what it answered, so it cannot be started again.</p>"""))}
            {Html.If(failedJob && webhook, () => WebhookFailure(request, sending.Count))}
            {Html.If(running && job.Time("lease_until") < observed, () => Html.Of($"""<p class="note warn">The worker lease has expired. Check <a href="/admin#instances">Instances</a> and refresh this job to see whether another worker took over.</p>"""))}
            {(Parts.IsHeld(job, settings.Paused) ? Parts.Paused : default)}
            """);
    }

    private static Html WebhookFailure(PageRequest request, int deliveries) =>
        deliveries > 0
        ? Html.Of($"""<p class="note warn"><a href="#sending">Review this delivery</a>. {(request.CanChange("webhook.send_again") ? "Before using Send again, check whether the receiver already processed the message." : "Check with the receiver before asking an administrator to resend the message.")}</p>""")
        : Html.Of($"""<p class="note warn">This job no longer has a linked delivery. Check <a href="/admin/webhooks">Webhooks</a> for a later attempt.</p>""");

    private Html Details(AdminRow job, Guid id)
    {
        var isFinished = job.Time("finished_at") is not null;
        var running = job.Text("state") == "running";
        return Parts.Details(
            ("Telemetry", Parts.Telemetry(settings.Admin!, job.Text("trace_id"), job.Text("reference"))),
            ("Job ID", Html.Of($"""<span class="code id">{id}</span>""")),
            ("Original job", Related(job.Id("resubmitted_from"), job.Is("source_kept"))),
            ("Resubmitted as", Related(job.Id("resubmitted_as"), job.Is("child_kept"))),
            ("Works on the end of", Related(job.Id("ends"), job.Is("ended_kept"))),
            ("Work after the end", Related(job.Id("end_work"), true)),
            ("Started by", Parts.Originator(job, "/admin/jobs")),
            ("Record", job.Text("record_table") is null ? null : Parts.Record(job, "/admin/jobs", settings.Admin!)),
            ("Created", Parts.Time(job.Time("created_at"))),
            ("First started", Parts.Time(job.Time("started_at"))),
            ("Eligible from", job.Text("state") == "queued" ? Parts.Eligible(job, "run_after", settings.Paused) : null),
            ("Ended", isFinished ? Parts.Time(job.Time("finished_at")) : null),
            (isFinished ? "Duration" : "Elapsed time", Duration(job)),
            ("Deferrals", job.Number("deferrals") > 0 ? Parts.Number(job.Number("deferrals")) : null),
            ("Attempts", Html.Of($"{job.Number("attempt")!.Value}")),
            ("Failures", Html.Of($"{job.Number("failures")!.Value} of {job.Number("max_failures")!.Value}")),
            ("Error", job.Text("error_code") is null ? null : Parts.Code(job.Text("error_code"))),
            ("Waits for", Wait(job)),
            ("Cancellation requested by", job.Text("cancel_requested_by") is not { } by ? null : Html.Of($"{Parts.By(by)}, {Parts.Time(job.Time("cancel_requested_at"))}")),
            ("Not cancellable since", job.Time("cancel_closed_at") is { } closed ? Parts.Time(closed) : null),
            ("Exclusive lock", CurrentLock(job, id)),
            ("Runs on", running ? Html.Of($"""{job.Text("worker_name")} <span class="code id">{job.Id("worker_id")!.Value}</span>""") : null),
            ("Worker lease until", running ? Parts.Time(job.Time("lease_until")) : null),
            ("Failed items", FailedItems(job)),
            ("Data removed", job.Time("discarded_at") is null ? null : Parts.Time(job.Time("discarded_at"))),
            ("Input", Parts.Hidden(job.Number("input_bytes"))),
            ("Progress data", Parts.Hidden(job.Number("progress_bytes"))),
            ("Result", Parts.Hidden(job.Number("result_bytes"))),
            ("Temporary file", job.Id("file_id") is { } file ? Html.Of($"""<span class="code id">{file}</span>""") : null),
            ("Version", Html.Of($"{job.Number("job_version")!.Value}")));
    }

    private static Html? Wait(AdminRow job) =>
        job.Text("wait_name") is null ? null : Html.Of($"{job.Text("wait_name")}, until {Parts.Time(job.Time("wait_deadline"))}{(job.Is("wait_continues") ? ", then goes on without it" : "")}");

    private static Html? Duration(AdminRow job)
    {
        var end = job.Time("finished_at");
        if (job.Time("started_at") is not { } start) return null;
        return Html.Of($"{Parts.Duration((end ?? job.Time("observed_at")!.Value) - start)}");
    }

    private static Html? CurrentLock(AdminRow job, Guid id) =>
        job.Time("finished_at") is null && job.Text("lock_name") is { } held ? Lock(job, id, held) : null;

    private static Html? FailedItems(AdminRow job) => job.Number("failed_items") is { } failed ? Parts.Number(failed) : null;

    // Use only the final failure already visible in this timeline. Earlier attempts can fail for different reasons.
    private static Html Failure(AdminRow job, IReadOnlyList<AdminRow> timeline, IReadOnlyList<AdminRow> deliveries)
    {
        var detail = timeline.FirstOrDefault(row => row.Text("kind") == "failed")?.Json("detail");
        string? Read(string key) => detail is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
        var reason = Read("reason") ?? Read("message") ?? Read("error");
        if (reason is null && deliveries is [var delivery, ..] && (delivery.Text("last_error") is not null || delivery.Number("last_status") is not null))
            return Html.Of($"""<p class="note bad"><strong>Last response</strong> {WebhooksPage.Answer(delivery)}</p>""");
        reason ??= Read("code") ?? job.Text("error_code");
        if (reason is null or "failed") return Html.Of($"""<p class="note bad">No failure reason was recorded.</p>""");
        // The stack of an exception is in the timeline.
        var line = reason.Trim().Split('\n', 2)[0].TrimEnd();
        var isCut = line.Length < reason.Trim().Length;
        if (line.Length > 200)
        {
            line = line[..(char.IsHighSurrogate(line[199]) ? 199 : 200)] + "…";
            isCut = true;
        }

        return Html.Of($"""<p class="note bad"><strong>Failure reason</strong> <bdi>{line}</bdi>{Html.If(isCut, () => Html.Of($""" <a href="#timeline">Full details</a>"""))}</p>""");
    }

    private bool CanResubmit(AdminRow job) =>
        job.Text("state") is "succeeded" or "failed" && job.Text("originator_kind") == "contact" && job.Id("contact_id") is not null && !job.Is("is_public")
        && !job.Is("public_start") && job.Number("input_bytes") is not null
        && registrations.Jobs.TryGetValue(job.Text("job_type")!, out var definition) && definition.Resubmittable
        && (job.Text("record_table") is null) == (job.Id("record_id") is null)
        && definition.MatchesTarget(job.Id("record_id") is { } id ? new RowReference(job.Text("record_table")!, id) : null)
        && definition.Version == job.Number("job_version") && definition.File is null && definition.Public is null
        && definition.Sites.Any(site => site.Name == job.Text("site") && site.Environment.Name == job.Text("environment"));

    /// <summary>A job that has the lock already has nothing to wait for, whatever it does now.</summary>
    private static Html Lock(AdminRow job, Guid id, string name) =>
        !job.Is("lock_taken") ? Html.Of($"{name}, free")
        : job.Id("lock_job") is not { } holder ? Html.Of($"{name}, waits for an operation")
        : holder == id ? Html.Of($"{name}, held by this job")
        : Html.Of($"{name}, waits for {Parts.Job(holder, Html.Of($"""<span class="code id">{holder}</span>"""))}");

    private static Html? Related(Guid? job, bool kept) => job is not { } id ? null : kept
        ? Parts.Job(id, Html.Of($"""<span class="code id">{id}</span>"""))
        : Html.Of($"""<span class="code id">{id}</span> (no longer stored)""");

    private Html Actions(AdminRow job, Guid id, bool isFinished, bool canRetry, bool canResubmit, PageRequest request, bool paused) => Html.Of(
        $"""
        {Html.If(request.CanChange("job.release") && Parts.IsHeld(job, paused) && job.Time("cancel_requested_at") is null, () => Parts.Button(
            "Release job", $"/admin/api/jobs/{id:D}/release", $"Let {job.Text("job_type")} ({job.Text("reference")}) run although the service is paused? After a restore, check first that its work was not done before.", "Confirm release", "primary", job: job))}
        {Html.If(request.CanStop("job.cancel") && !isFinished && job.Time("cancel_requested_at") is null && job.Time("cancel_closed_at") is null, () => Parts.Button(
            "Cancel job", $"/admin/api/jobs/{id:D}/cancel", $"Cancel this job? Changes made by {job.Text("job_type")} ({job.Text("reference")}) will remain. A running job may still finish.", "Confirm cancellation", "danger", job: job))}
        {Html.If(request.CanChange("job.retry") && canRetry, () => Parts.Button(
            "Retry failed job", $"/admin/api/jobs/{id:D}/retry", $"Retry {job.Text("job_type")} ({job.Text("reference")}) with its original input? The job keeps its ID and skips finished steps. Check for changes outside those steps before retrying.{(paused && !job.Is("released") ? " " + Parts.HeldText : "")}", "Confirm retry", "primary", job: job))}
        {Html.If(request.CanChange("job.resubmit") && canResubmit, () => Parts.Button(
            "Resubmit as new job", $"/admin/api/jobs/{id:D}/resubmit",
            $"Start a new {job.Text("job_type")} job from {job.Text("reference")} for the original contact? Every step runs again with the original input. This can duplicate changes. Previous responses are not carried over.{(paused ? " " + Parts.HeldText : "")}", "Confirm resubmission", "danger", job: job))}
        {Html.If(settings.Diagnostics.MaxDetailHours > 0 && request.CanChange("log.detail") && (!isFinished || canRetry), () => Html.Of($"""<a class="button" href="{Parts.Link("/admin/logging", ("kind", "job"), ("value", id.ToString("D")))}">Detailed logging</a>"""))}
        """);
}
