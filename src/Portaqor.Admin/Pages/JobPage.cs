using Portaqor.Configuration;

namespace Portaqor.Admin.Pages;

/// <summary>One job with everything that happened to it.</summary>
internal sealed class JobPage(AdminQueries queries, SiteRegistry sites, PortaqorSettings settings) : StaffPage
{
    public override string Path => "/jobs/{id:guid}";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var id = request.RouteId("id")!.Value;
        var results = await queries.JobAsync(id, cancellationToken);
        if (results[0] is not [var job]) return null;
        var (timeline, steps, inputs, log) = (results[1], results[2], results[3], results[4]);
        var sending = job.Text("job_type")!.StartsWith("webhook:", StringComparison.Ordinal)
            ? (await queries.DeliveriesAsync(new ListFilter { Job = id }, cancellationToken)).Rows : [];
        var isFinished = job.Time("finished_at") is not null;

        return new PageContent($"Job {job.Text("job_type")}", Html.Of(
            $"""
            <p class="lead">{JobsPage.Progress(job)}</p>
            {Html.If(request.CanChange, () => Html.Of($"""<div class="buttons">{Actions(job, id, isFinished)}</div>"""))}
            {Html.If(settings.Paused && job.Text("state") == "queued" && !job.Is("released"), () => Html.Of($"""<p class="note warn">Portaqor was started paused after a restore. This job waits until somebody releases it with the command <span class="code">work release</span>.</p>"""))}
            <section aria-labelledby="about"><h2 id="about">About this job</h2>
            {Parts.Details(
                ("Reference", Parts.Reference(job.Text("reference"))),
                ("Telemetry", Parts.Telemetry(settings.Admin!, job.Text("trace_id"), job.Text("reference"))),
                ("Job ID", Html.Of($"""<span class="code id">{id}</span>""")),
                ("Site", Parts.Site(job, sites)),
                ("Started by", Parts.Originator(job, "/admin/jobs")),
                ("Record", job.Text("record_table") is null ? null : Parts.Record(job)),
                ("Created", Parts.Time(job.Time("created_at"))),
                ("First started", Parts.Time(job.Time("started_at"))),
                ("Next attempt from", job.Text("state") == "queued" ? Parts.Time(job.Time("run_after")) : null),
                ("Ended", isFinished ? Parts.Time(job.Time("finished_at")) : null),
                ("Duration", job.Time("started_at") is { } start && job.Time("finished_at") is { } end ? Html.Of($"{Parts.Duration(end - start)}") : null),
                ("Attempts", Html.Of($"{job.Number("attempt")!.Value}")),
                ("Failures", Html.Of($"{job.Number("failures")!.Value} of {job.Number("max_failures")!.Value}")),
                ("Error", job.Text("error_code") is null ? null : Parts.Code(job.Text("error_code"))),
                ("Waits for", job.Text("wait_name") is null ? null : Html.Of($"{job.Text("wait_name")}, until {Parts.Time(job.Time("wait_deadline"))}")),
                ("Cancelled by", job.Text("cancel_requested_by") is not { } by ? null : Html.Of($"{Parts.Words(by)}, {Parts.Time(job.Time("cancel_requested_at"))}")),
                ("Runs on", job.Text("state") == "running" ? Html.Of($"""<span class="code id">{job.Id("worker_id")!.Value}</span>""") : null),
                ("Failed items", job.Number("failed_items") is { } failed ? Parts.Number(failed) : null),
                ("Input", Parts.Hidden(job.Number("input_bytes"))),
                ("Progress data", Parts.Hidden(job.Number("progress_bytes"))),
                ("Result", Parts.Hidden(job.Number("result_bytes"))),
                ("Temporary file", job.Id("file_id") is { } file ? Html.Of($"""<span class="code id">{file}</span>""") : null),
                ("Version", Html.Of($"{job.Number("job_version")!.Value}")))}
            </section>
            <section aria-labelledby="timeline"><h2 id="timeline">Timeline</h2>
            {Parts.Table("What happened, the newest first", timeline, "Nothing has happened yet. The job waits for a free worker.",
                new("Event", row => Parts.State(row.Text("kind"))),
                new("Time", row => Parts.Time(row.Time("at"))),
                new("Attempt", row => Parts.Number(row.Number("attempt")), "number"),
                new("Duration", row => Parts.Milliseconds(row.Number("duration_ms")), "number"),
                new("Details", row => Parts.Notes(row.Json("detail")), "wide"))}
            </section>
            {Html.If(steps.Count > 0, () => Html.Of($"""
                <section aria-labelledby="steps"><h2 id="steps">Steps</h2>
                {Parts.Table("Finished steps. They are not repeated by another attempt.", steps, "",
                    new("Step", row => Parts.Text(row.Text("name"))),
                    new("Finished", row => Parts.Time(row.Time("finished_at"))),
                    new("Attempt", row => Parts.Number(row.Number("attempt")), "number"),
                    new("Duration", row => Parts.Milliseconds(row.Number("duration_ms")), "number"),
                    new("Result", row => Parts.Hidden(row.Number("result_bytes")) ?? Parts.None))}
                </section>
                """))}
            {Html.If(inputs.Count > 0, () => Html.Of($"""
                <section aria-labelledby="inputs"><h2 id="inputs">Inputs</h2>
                {Parts.Table("What people and systems sent to this job", inputs, "",
                    new("Input", row => Parts.Text(row.Text("name"))),
                    new("Received", row => Parts.Time(row.Time("received_at"))),
                    new("From", row => Parts.Originator(row, "/admin/jobs")),
                    new("Used for", row => Parts.Text(row.Text("used_by"))),
                    new("Content", row => Parts.Hidden(row.Number("value_bytes")) ?? Parts.None))}
                </section>
                """))}
            {Html.If(sending.Count > 0, () => Html.Of($"""
                <section aria-labelledby="sending"><h2 id="sending">Webhook</h2>{WebhooksPage.Table(sending, sites, request)}</section>
                """))}
            <section aria-labelledby="log"><h2 id="log">Log</h2>{Parts.LogEntries(log)}</section>
            """));
    }

    private static Html Actions(AdminRow job, Guid id, bool isFinished) => Html.Of(
        $"""
        {Html.If(!isFinished && job.Time("cancel_requested_at") is null, () => Parts.Button(
            "Cancel job", $"/admin/api/jobs/{id:D}/cancel", "Cancel this job? What it has already done stays done.", "danger"))}
        {Html.If(job.Text("state") == "failed", () => Parts.Button(
            "Start again", $"/admin/api/jobs/{id:D}/retry", "Start this job again? It uses its original input, and finished steps are not repeated.", "primary"))}
        {Html.If(!isFinished, () => Html.Of($"""<a class="button" href="{Parts.Link("/admin/logging", ("kind", "job"), ("value", id.ToString("D")))}">Detailed logging</a>"""))}
        """);
}
