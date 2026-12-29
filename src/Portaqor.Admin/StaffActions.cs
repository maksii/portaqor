using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Pipeline;
using Portaqor.Rift;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Traverse;
using Portaqor.Vestige;

namespace Portaqor.Admin;

/// <summary>A change that staff can make.</summary>
/// <param name="Path">Below <c>/admin</c>, as a route pattern.</param>
/// <param name="Name">For the audit, such as <c>job.cancel</c>.</param>
/// <param name="FindAsync">
/// Reads the request and what it is about, and changes nothing. Null when that does not exist. It throws <see cref="ErrorCode.Invalid"/> for a wrong input.
/// </param>
/// <param name="Conflict">What a person reads when the state does not allow it any more.</param>
/// <param name="IsStop">
/// It only ends or holds something and gives nobody more than before. An outage is when somebody needs that most, so the role that Dataverse confirmed
/// within the last hour is enough while it does not answer. Everything else needs an answer at that moment.
/// </param>
internal sealed record StaffAction(
    string Path, string Name, Func<HttpContext, JsonElement, CancellationToken, Task<StaffChange?>> FindAsync, string Conflict, bool IsStop = false);

/// <summary>What one action would change.</summary>
internal sealed record StaffChange
{
    public required EnvironmentRuntime Environment { get; init; }

    public string? Site { get; init; }

    public Guid? JobId { get; init; }

    /// <summary>That of the job, so that a search for it also finds who cancelled or repeated it. Else a new one.</summary>
    public string Reference { get; init; } = Calls.Reference.New();

    /// <summary>What exactly, for the audit. Never the ID of a contact: the erasure of a contact looks in <see cref="Contact"/> only.</summary>
    public string? Note { get; init; }

    public Guid? Contact { get; init; }

    /// <summary>A record of any table that the action names. It can be a contact, so an erasure looks here too.</summary>
    public Guid? Record { get; init; }

    /// <summary>Adds the statements, for the person in <c>staff:{object ID}</c>.</summary>
    public required Func<UnitOfWork, string, CancellationToken, Task<StaffResult>> RunAsync { get; init; }
}

/// <param name="Message">For the person.</param>
/// <param name="JobId">A job to open after the action.</param>
/// <param name="File">What was exported.</param>
/// <param name="Delivery">A queued resend. Keep the viewer on the webhooks page and link the audit to the new job.</param>
internal sealed record StaffResult(string Message, Guid? JobId = null, (Guid JobId, string Reference)? Delivery = null, StaffFile? File = null);

/// <summary>
/// The changes that staff can make. Every attempt of a signed-in person leaves one audit entry: a change in the same unit of work, a refusal in its
/// own. Only administrators whose role was just confirmed come further than that, and for a <see cref="StaffAction.IsStop"/> those whose role is known.
/// </summary>
internal sealed partial class StaffActions(
    AdminQueries queries, StaffSessions sessions, IJobControl jobs, IDeliveryControl deliveries, ILogSwitches switches, IAuditTrail audit, WorkUnits units, SiteRegistry sites,
    Registrations registrations, PortaqorSettings settings, IEnumerable<IWorkSource> work, TimeProvider time, ILogger<StaffActions> logger)
{
    private const int LargestBody = 4096;
    private static readonly TimeSpan BodyTime = TimeSpan.FromSeconds(10);

    public IReadOnlyList<StaffAction> All =>
    [
        new("/api/jobs/{id:guid}/cancel", "job.cancel", FindCancelAsync, "Nothing was changed. The job changed state, someone already requested cancellation, or it can no longer be cancelled. Refresh to see its status.", IsStop: true),
        new("/api/jobs/{id:guid}/retry", "job.retry", FindRetryAsync, "Nothing was changed. Refresh the job and check whether it can still be retried and has its data. A scheduled job must wait for any active run to finish, and a job that runs one at a time for the other one."),
        new("/api/jobs/{id:guid}/resubmit", "job.resubmit", FindResubmitAsync, "Nothing was started. Refresh the job to check eligibility and whether another administrator already resubmitted it. A job that runs one at a time must wait for the other one."),
        new("/api/jobs/{id:guid}/release", "job.release", FindReleaseAsync, "Nothing was changed. The job is released already or is no longer queued. Refresh to see its status."),
        new("/api/schedules/{name}/run", "schedule.run", FindScheduleAsync, "Nothing was started. A run or another job with the same work is still active, or the schedule has changed. Refresh the schedule before trying again."),
        new("/api/deliveries/{id:guid}/send", "webhook.send_again", FindDeliveryAsync, "Nothing was changed. Delivery is still in progress or the receiver or site is no longer configured."),
        new("/api/endpoints/{site}/{name}/resume", "webhook.resume", FindEndpointAsync, "Nothing was changed. This receiver is already active."),
        new("/api/endpoints/{site}/{name}/pause", "webhook.pause", FindPauseAsync, "Nothing was changed. This receiver is paused already.", IsStop: true),
        new("/api/logging", "log.detail", FindNewSwitchAsync, "Nothing was changed."),
        new("/api/staff/{id:guid}/end", "session.end", FindSessionsAsync, "Nothing was changed. This person has no session any more.", IsStop: true),
        new("/api/audit/export", "audit.export", (http, _, _) => FindExportAsync(http, data => data.Audit), "Nothing was exported."),
        new("/api/problems/export", "problem.export", (http, _, _) => FindExportAsync(http, data => data.Problems), "Nothing was exported."),
        new("/api/logging/{id:guid}/end", "log.end", FindOldSwitchAsync, "Nothing was changed. This logging session has ended.", IsStop: true),
    ];

    public async Task<StaffAnswer> RunAsync(HttpContext http, StaffSession staff, StaffAction action)
    {
        var cancellationToken = http.RequestAborted;
        var (change, reason, wrong) = await PrepareAsync(http, action, cancellationToken);
        // Keep the subject for the audit, but never disclose validation or lookup results to a viewer.
        if (Denial(staff, action) is { } denied) return await RefuseAsync(denied.Status, denied.Message, AuditOutcome.Denied);
        if (wrong is not null) return await RefuseAsync(wrong.Status, wrong.Message, AuditOutcome.Failed, wrong.Field);
        if (change is null) return await RefuseAsync(StatusCodes.Status404NotFound, "Nothing was changed. This item no longer exists.", AuditOutcome.Failed);

        try
        {
            var unit = units.Begin();
            var result = await change.RunAsync(unit, staff.By, cancellationToken);
            var entry = Entry(staff, action, change, result);
            audit.AddComplete(unit, entry, AuditOutcome.Succeeded, Notes());
            unit.VerifyWith((connection, token) => StaffAudit.IsStoredAsync(connection, entry.Id, token));
            await unit.CommitAsync(cancellationToken);
            LogChanged(logger, staff.ObjectId, action.Name, entry.Reference, entry.Environment, entry.Site ?? "-", staff.By);
            return new StaffAnswer(StatusCodes.Status200OK, result.Message, result.JobId is { } started ? $"/admin/jobs/{started:D}" : null, File: result.File);
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Conflict)
        {
            return await RefuseAsync(StatusCodes.Status409Conflict, action.Conflict, AuditOutcome.Failed);
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Invalid)
        {
            return await RefuseAsync(StatusCodes.Status400BadRequest, "Nothing was changed. The request is invalid.", AuditOutcome.Failed);
        }
        catch (PortaqorException exception) when (exception.Code == ErrorCode.Denied)
        {
            return await RefuseAsync(StatusCodes.Status403Forbidden, "Nothing was started. The original contact no longer has access.", AuditOutcome.Denied);
        }
        catch (PortaqorException exception) when (exception.Code == ErrorCode.Limited)
        {
            return await RefuseAsync(StatusCodes.Status429TooManyRequests, "Nothing was started. The contact has too many unfinished jobs. Wait for one to finish.", AuditOutcome.Failed);
        }
        catch (PortaqorException exception) when (exception.Code == ErrorCode.Unavailable)
        {
            return await RefuseAsync(StatusCodes.Status503ServiceUnavailable, "Nothing was changed. A dependency is unavailable. Try again later.", AuditOutcome.Failed);
        }
        catch (CommitUnknownException)
        {
            LogUnknown(logger, staff.ObjectId, action.Name, (change.Environment ?? sites.Primary).Name, change.Site ?? "-", staff.By);
            return new StaffAnswer(StatusCodes.Status503ServiceUnavailable, "The database connection failed before we could confirm the change. Check the current status before trying again.");
        }

        async Task<StaffAnswer> RefuseAsync(int status, string message, string outcome, string? invalidField = null)
        {
            var unit = units.Begin();
            var entry = Entry(staff, action, change, null);
            audit.AddComplete(unit, entry, outcome, Notes(message));
            // An entry too many does no harm, so an unknown commit is simply sent again.
            unit.VerifyWith((connection, token) => StaffAudit.IsStoredAsync(connection, entry.Id, token));
            await unit.CommitAsync(cancellationToken);
            LogRefused(logger, staff.ObjectId, action.Name, status, entry.Reference, entry.Environment, entry.Site ?? "-", staff.By);
            return new StaffAnswer(status, message, Field: invalidField);
        }

        string[] Notes(string? message = null) => [.. new[] { change?.Note, reason is null ? null : $"Reason: {reason}", message, OldRole(staff, action) }.OfType<string>()];
    }

    private async Task<(StaffChange? Change, string? Reason, StaffAnswer? Error)> PrepareAsync(HttpContext http, StaffAction action, CancellationToken cancellationToken)
    {
        StaffChange? change = null;
        string? reason = null;
        try
        {
            var body = await BodyAsync(http.Request, cancellationToken);
            reason = Field(body, "reason");
            if (reason is null && body.TryGetProperty("reason", out var given) && given.ValueKind is JsonValueKind.String && !string.IsNullOrWhiteSpace(given.GetString()))
                throw Wrong("reason", "Use at most 200 characters.");
            change = await action.FindAsync(http, body, cancellationToken);
            if (reason is null && settings.Admin!.RequireReason) throw Wrong("reason", "Enter a reason or a ticket number.");
            return (change, reason, null);
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Invalid)
        {
            var field = exception.Fields?.Keys.FirstOrDefault();
            var wrong = exception.Fields?.Values.First()[0] ?? "The request is not valid.";
            return (change, reason, new StaffAnswer(StatusCodes.Status400BadRequest, wrong, Field: field));
        }
    }

    private StaffAnswer? Denial(StaffSession staff, StaffAction action)
    {
        // The role first: a viewer learns nothing from the other answers.
        if (staff.IsRevoked)
            return new StaffAnswer(StatusCodes.Status403Forbidden, "Your Portaqor role was removed. Nothing was changed.");
        if (staff.Role is not StaffRole.Admin)
            return new StaffAnswer(StatusCodes.Status403Forbidden, "Only a Portaqor administrator can make changes.");
        if (!settings.Admin!.IsEnabled(action.Name) || (action.Name == "log.detail" && settings.Diagnostics.MaxDetailHours == 0))
            return new StaffAnswer(StatusCodes.Status403Forbidden, "This action is disabled. Nothing was changed.");
        if (!staff.IsConfirmed && !action.IsStop)
            return new StaffAnswer(
                StatusCodes.Status503ServiceUnavailable,
                "Dataverse is unavailable. Portaqor could not confirm your role. Nothing was changed."
                + (settings.Admin.DisabledActions.Count == 0 ? " You can still cancel jobs, pause receivers, and end sessions or detailed logging." : ""));
        return null;
    }

    // Whoever reads the audit must see that this was not checked at that moment.
    private static string? OldRole(StaffSession staff, StaffAction action) => staff is { IsConfirmed: false, IsRevoked: false, Role: StaffRole.Admin } && action.IsStop
        ? $"Dataverse was unavailable. It confirmed the role {Parts.Duration(TimeSpan.FromMinutes(Math.Ceiling(staff.RoleAge.TotalMinutes)))} before."
        : null;

    private AuditEntry Entry(StaffSession staff, StaffAction action, StaffChange? change, StaffResult? result) => new()
    {
        Id = Guid.CreateVersion7(),
        Environment = (change?.Environment ?? sites.Primary).Name,
        Site = change?.Site,
        OriginatorKind = "staff",
        OriginatorName = staff.ObjectId.ToString("D"),
        Work = $"staff {action.Name}",
        Roles = staff.IsRevoked ? [] : [StaffAudit.RoleName(staff.Role)],
        Record = change?.Contact is { } contact ? new RowReference("contact", contact) : change?.Record is { } record ? new RowReference("record", record) : null,
        Reference = result?.Delivery?.Reference ?? change?.Reference ?? Reference.New(),
        JobId = result?.Delivery?.JobId ?? result?.JobId ?? change?.JobId,
    };

    /// <summary>The newest rows of a list with the filters of its page. That somebody took them away is in the audit.</summary>
    private Task<StaffChange?> FindExportAsync(HttpContext http, Func<StaffData, DataList> choose)
    {
        // The pages ask this class for the names of all actions, so it cannot have them from the beginning.
        var list = choose(http.RequestServices.GetRequiredService<StaffData>());
        var filters = list.Filters(new PageRequest(http, null!, settings.Admin!));
        if (filters.IsWrong) throw Wrong("filter", "A filter has a value that cannot be used. Correct it and show the results first.");
        var isCsv = http.Request.Query["format"] == "csv";
        if (!isCsv && http.Request.Query["format"] != "json") throw Wrong("format", "Choose CSV or JSON.");
        return Task.FromResult<StaffChange?>(new StaffChange
        {
            Environment = filters.Filter.Environment is { } environment ? sites.FindEnvironment(environment)! : sites.Primary,
            Contact = filters.Filter.Contact,
            Record = filters.Filter.Record,
            Note = $"{list.Name} as {(isCsv ? "CSV" : "JSON")}, filters: {filters.Describe()}",
            RunAsync = async (_, _, token) =>
            {
                var page = await list.ReadAsync(filters.Filter with { Before = null }, settings.Admin!.ExportRows, token);
                var count = FormattableString.Invariant($"{page.Rows.Count:N0} {(page.Rows.Count == 1 ? "row" : "rows")}");
                var file = new StaffFile(
                    $"portaqor-{list.Name}-{time.GetUtcNow():yyyyMMdd-HHmmss}.{(isCsv ? "csv" : "json")}", isCsv ? "text/csv;charset=utf-8" : "application/json",
                    isCsv ? StaffData.ToCsv(page.Rows, list.Fields) : StaffData.JsonFile(page.Rows, list.Fields));
                return new StaffResult(page.HasMore ? $"Exported the newest {count}. Older rows match too: choose an earlier end of the period to export them." : $"Exported {count}.", File: file);
            },
        });
    }

    private Task<StaffChange?> FindCancelAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken) => JobAsync(http, (unit, id, by, _, _) =>
    {
        var attempt = JobNumber(body, "attempt");
        var state = Field(body, "state");
        if (state is not ("queued" or "running" or "waiting")) throw Wrong("state", "Refresh this job before you try again.");
        // Progress changes the revision. Only a new attempt, state or cancellation invalidates the question.
        unit.Add(WorkPhase.JobRow,
            """
            SELECT portaqor.require((SELECT true FROM portaqor.job
                                      WHERE id = $1 AND state = $2 AND attempt = $3 AND cancel_requested_at IS NULL
                                        FOR NO KEY UPDATE), 'PQ004')
            """,
            [DbValue.Of(id), DbValue.Of(state), DbValue.Of(attempt)]);
        jobs.Cancel(unit, id, by);
        return Task.FromResult(new StaffResult(state == "running" ? "Cancellation requested. The running job may still finish." : "The job is cancelled."));
    }, cancellationToken);

    private Task<StaffChange?> FindRetryAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken) => JobAsync(http, (unit, id, by, isReleased, _) =>
    {
        var revision = JobNumber(body, "revision");
        // A second failure is a different decision, even if the state reads "failed" again.
        // Ended jobs lose their file. A webhook must go through the delivery lock and keep its message ID.
        // Check the visitor key after acquiring the lock. It may expire while another transaction holds this row.
        unit.Add(WorkPhase.JobRow,
            """
            WITH locked AS MATERIALIZED (
                SELECT is_public, finished_at FROM portaqor.job
                 WHERE id = $1 AND revision = $2 AND file_id IS NULL AND NOT starts_with(job_type, 'webhook:')
                   FOR NO KEY UPDATE
            )
            SELECT portaqor.require((SELECT NOT is_public OR finished_at >= clock_timestamp() - $3 FROM locked), 'PQ004')
            """,
            [DbValue.Of(id), DbValue.Of(revision), DbValue.Of(settings.Retention.VisitorJobKeys)]);
        jobs.Retry(unit, id, by);
        return Task.FromResult(new StaffResult("The job is queued again with its original input." + (isReleased ? "" : Held)));
    }, cancellationToken);

    private Task<StaffChange?> FindResubmitAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken) => JobAsync(http, async (unit, id, by, _, token) =>
    {
        var child = await jobs.ResubmitAsync(unit, id, JobNumber(body, "revision"), by, token);
        return new StaffResult("A new job was queued from the beginning." + Held, child);
    }, cancellationToken, $"Original job {RouteId(http):D}");

    /// <summary>For one job. Groups are released with the command <c>work release</c>, after a look at what they would do.</summary>
    private Task<StaffChange?> FindReleaseAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken) => JobAsync(http, (unit, id, by, _, _) =>
    {
        unit.Add(WorkPhase.JobRow,
            "SELECT portaqor.require((SELECT true FROM portaqor.job WHERE id = $1 AND revision = $2 AND state = 'queued' AND cancel_requested_at IS NULL FOR NO KEY UPDATE), 'PQ004')",
            [DbValue.Of(id), DbValue.Of(JobNumber(body, "revision"))]);
        jobs.Release(unit, id, by);
        return Task.FromResult(new StaffResult(settings.Paused ? "The job is released. It can run although the service is paused." : "The job is released."));
    }, cancellationToken);

    /// <summary>Added to what is queued while the service is paused. Without it "queued" sounds as if it runs soon.</summary>
    private string Held => settings.Paused ? " " + Parts.HeldText : "";

    // The function gets the change, the job, who asks, and whether the job may run although the service is paused.
    private async Task<StaffChange?> JobAsync(
        HttpContext http, Func<UnitOfWork, Guid, string, bool, CancellationToken, Task<StaffResult>> run, CancellationToken cancellationToken, string? note = null)
    {
        var id = RouteId(http);
        return await queries.FindJobAsync(id, cancellationToken) is { } job && sites.FindEnvironment(job.Text("environment")!) is { } environment
            ? new StaffChange
            {
                Environment = environment, Site = job.Text("site"), JobId = id, Reference = job.Text("reference")!,
                Note = note, RunAsync = (unit, by, token) => run(unit, id, by, job.Is("released"), token),
            }
            : null;
    }

    private Task<StaffChange?> FindScheduleAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken) => Task.FromResult(
        registrations.Schedules.GetValueOrDefault((string)http.Request.RouteValues["name"]!) is { } schedule
            ? new StaffChange
            {
                Environment = schedule.Sites[0].Environment, Site = schedule.Sites[0].Name, Note = $"Schedule {schedule.Name}",
                RunAsync = async (unit, _, token) =>
                {
                    await jobs.PrepareScheduleAsync(schedule.Name, token);
                    // An absent or invalid confirmation must still fail the snapshot check.
                    var id = jobs.RunSchedule(unit, schedule.Name, Field(body, "schedule") ?? "");
                    return new StaffResult($"An extra run of {schedule.Name} is queued." + Held, id);
                },
            }
            : null);

    private async Task<StaffChange?> FindDeliveryAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken)
    {
        var id = RouteId(http);
        return await queries.FindDeliveryAsync(id, cancellationToken) is { } delivery && sites.FindEnvironment(delivery.Text("environment")!) is { } environment
            ? new StaffChange
            {
                Environment = environment, Site = delivery.Text("site"), JobId = delivery.Id("job_id"), Reference = delivery.Text("reference") ?? Reference.New(), Note = $"Delivery {id:D}",
                RunAsync = async (unit, _, token) =>
                {
                    var queued = await deliveries.SendAgainAsync(unit, id, token);
                    return new StaffResult("The message is queued for another delivery with its original ID." + Held, Delivery: queued);
                },
            }
            : null;
    }

    private Task<StaffChange?> FindEndpointAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken) => EndpointAsync(http, body, (unit, site, name, by) =>
    {
        deliveries.Resume(unit, site, name, by);
        return settings.Paused
            ? $"Deliveries to {name} have resumed. The service is paused, so only released messages are sent now."
            : $"Deliveries to {name} have resumed. Queued messages can now be sent.";
    });

    private Task<StaffChange?> FindPauseAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken) =>
        settings.WebhookEndpoints.ContainsKey((string)http.Request.RouteValues["name"]!) ? EndpointAsync(http, body, (unit, site, name, by) =>
        {
            deliveries.Pause(unit, site, name, by);
            return $"Messages to {name} are held until somebody resumes this receiver. One that is being sent right now can still arrive.";
        }) : Task.FromResult<StaffChange?>(null);

    private Task<StaffChange?> EndpointAsync(HttpContext http, JsonElement body, Func<UnitOfWork, SiteRuntime, string, string, string> run)
    {
        var name = (string)http.Request.RouteValues["name"]!;
        // The site name can have moved to another environment since the page was opened.
        return Task.FromResult(sites.Find((string)http.Request.RouteValues["site"]!) is { } site
            && site.Environment.Name == Field(body, "environment") && Names.IsRegistration(name)
            ? new StaffChange
            {
                Environment = site.Environment, Site = site.Name, Note = $"Receiver {name}",
                RunAsync = (unit, by, _) => Task.FromResult(new StaffResult(run(unit, site, name, by))),
            }
            : null);
    }

    private async Task<StaffChange?> FindNewSwitchAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken)
    {
        var (kind, value, id) = await SwitchTargetAsync(body, cancellationToken);
        EnvironmentRuntime? environment = null;
        if (Field(body, "environment") is { } name && (environment = sites.FindEnvironment(name)) is null) throw Wrong("environment", "There is no environment with this name.");
        var maximum = settings.Diagnostics.MaxDetailHours;
        if (!int.TryParse(Field(body, "hours"), out var hours) || hours < 1 || hours > maximum) throw Wrong("hours", $"Choose 1 to {maximum} hours.");
        return new StaffChange
        {
            Environment = environment ?? sites.Primary,
            Contact = kind is LogSwitchKind.Contact ? id : null,
            Note = $"{kind} {(kind is LogSwitchKind.Contact ? "" : value + " ")}in {environment?.Name ?? "all environments"} for {hours} h",
            RunAsync = (unit, by, _) =>
            {
                switches.Add(unit, new LogSwitch(Guid.CreateVersion7(), kind, value, environment, by, TimeSpan.FromHours(hours)));
                return Task.FromResult(new StaffResult($"Detailed logging is on for {hours} {(hours == 1 ? "hour" : "hours")}."));
            },
        };
    }

    private async Task<(LogSwitchKind Kind, string Value, Guid Id)> SwitchTargetAsync(JsonElement body, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<LogSwitchKind>(Field(body, "kind"), ignoreCase: true, out var kind) || !Enum.IsDefined(kind)) throw Wrong("kind", "Choose a contact, an operation or a job.");
        var value = Field(body, "value") ?? "";
        var isId = Guid.TryParse(value, out var id);
        if (isId) value = id.ToString("D");
        var known = kind switch
        {
            LogSwitchKind.Contact => isId,
            LogSwitchKind.Operation => registrations.Operations.ContainsKey(value),
            _ => isId ? await queries.FindJobAsync(id, cancellationToken) is not null : work.SelectMany(source => source.Types).Any(type => type.Name == value),
        };
        if (!known)
        {
            throw Wrong("value", kind switch
            {
                LogSwitchKind.Contact => "Enter the ID of a contact.",
                LogSwitchKind.Operation => "There is no operation with this name.",
                _ => "There is no job with this ID and no job type with this name.",
            });
        }
        return (kind, value, id);
    }

    private async Task<StaffChange?> FindOldSwitchAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken)
    {
        var id = RouteId(http);
        return await queries.FindLogSwitchAsync(id, cancellationToken) is not { } entry ? null : new StaffChange
        {
            Environment = entry.Text("environment") is { } name && sites.FindEnvironment(name) is { } environment ? environment : sites.Primary,
            Contact = entry.Id("contact_id"),
            Note = $"{Parts.Words(entry.Text("kind")!)} {entry.Text("value")}".TrimEnd(),
            RunAsync = (unit, _, _) =>
            {
                switches.End(unit, id);
                return Task.FromResult(new StaffResult("This logging session has stopped."));
            },
        };
    }

    private Task<StaffChange?> FindSessionsAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken)
    {
        var id = RouteId(http);
        return Task.FromResult<StaffChange?>(new StaffChange
        {
            Environment = sites.Primary, Note = $"Staff member {id:D}",
            RunAsync = (unit, _, _) =>
            {
                sessions.EndAll(unit, id);
                return Task.FromResult(new StaffResult("Every session of this person has ended. Remove the Dataverse role to keep the person out."));
            },
        });
    }

    /// <summary>Always a JSON object, also when the action needs nothing from it: a form cannot send one.</summary>
    private async Task<JsonElement> BodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var buffer = new byte[LargestBody + 1];
        using var end = new CancellationTokenSource(BodyTime, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(end.Token, cancellationToken);
        int length;
        try
        {
            length = await StoppableBody.Of(request).ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, limit.Token);
        }
        catch (OperationCanceledException) when (end.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw Wrong("body", "The request did not arrive in time.");
        }

        if (length > LargestBody) throw Wrong("body", "The request is too large.");
        // Half a surrogate pair parses, but reading such a name or value throws, before the role is asked and the attempt is audited.
        if (HalfCharacters.Contain(buffer.AsSpan(0, length))) throw Wrong("body", "The request is not valid.");
        try
        {
            var body = JsonElement.Parse(buffer.AsSpan(0, length));
            return body.ValueKind is JsonValueKind.Object ? body : throw Wrong("body", "The request is not valid.");
        }
        catch (JsonException)
        {
            throw Wrong("body", "The request is not valid.");
        }
    }

    private static string? Field(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String && value.GetString()!.Trim() is { Length: > 0 and <= 200 } text ? text : null;

    private static int JobNumber(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : throw Wrong(name, "Refresh this job before you try again.");

    private static Guid RouteId(HttpContext http) => Guid.Parse((string)http.Request.RouteValues["id"]!);

    private static PortaqorException Wrong(string field, string message) => PortaqorException.InvalidField(field, message);

    [LoggerMessage(Level = LogLevel.Information, Message = "Staff member {ObjectId} did {Action}. Reference {Reference}, {Environment}/{Site}, {Originator}.")]
    private static partial void LogChanged(ILogger logger, Guid objectId, string action, string reference, string environment, string site, string originator);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Staff member {ObjectId} tried {Action} and was answered {Status}. Reference {Reference}, {Environment}/{Site}, {Originator}.")]
    private static partial void LogRefused(
        ILogger logger, Guid objectId, string action, int status, string reference, string environment, string site, string originator);

    [LoggerMessage(Level = LogLevel.Error, Message = "It is not known whether {Action} of staff member {ObjectId} was stored. {Environment}/{Site}, {Originator}.")]
    private static partial void LogUnknown(ILogger logger, Guid objectId, string action, string environment, string site, string originator);
}
