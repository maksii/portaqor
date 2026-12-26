using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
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
internal sealed record StaffAction(string Path, string Name, Func<HttpContext, JsonElement, CancellationToken, Task<StaffChange?>> FindAsync, string Conflict);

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

    /// <summary>Adds the statements, for the person in <c>staff:{object ID}</c>.</summary>
    public required Func<UnitOfWork, string, CancellationToken, Task<StaffResult>> RunAsync { get; init; }
}

/// <param name="Message">For the person.</param>
/// <param name="JobId">A job to open after the action.</param>
/// <param name="Delivery">A queued resend. Keep the viewer on the webhooks page and link the audit to the new job.</param>
internal sealed record StaffResult(string Message, Guid? JobId = null, (Guid JobId, string Reference)? Delivery = null);

/// <summary>
/// The changes that staff can make. Every attempt of a signed-in person leaves one audit entry: a change in the same unit of work, a refusal in its
/// own. Only administrators whose role was just confirmed come further than that.
/// </summary>
internal sealed partial class StaffActions(
    AdminQueries queries, IJobControl jobs, IDeliveryControl deliveries, ILogSwitches switches, IAuditTrail audit, WorkUnits units, SiteRegistry sites,
    Registrations registrations, PortaqorSettings settings, IEnumerable<IWorkSource> work, TimeProvider time, ILogger<StaffActions> logger)
{
    private const int LargestBody = 4096;
    private static readonly TimeSpan BodyTime = TimeSpan.FromSeconds(10);

    public IReadOnlyList<StaffAction> All =>
    [
        new("/api/jobs/{id:guid}/cancel", "job.cancel", FindCancelAsync, "Nothing was changed. The job changed state or someone already requested cancellation. Refresh to see its status."),
        new("/api/jobs/{id:guid}/retry", "job.retry", FindRetryAsync, "Nothing was changed. Refresh the job and check whether it can still be retried. A scheduled job must wait for any active run to finish."),
        new("/api/jobs/{id:guid}/resubmit", "job.resubmit", FindResubmitAsync, "Nothing was started. Refresh the job to check eligibility and whether another administrator already resubmitted it."),
        new("/api/schedules/{name}/run", "schedule.run", FindScheduleAsync, "Nothing was started. A run is still active or the schedule has changed. Refresh the schedule before trying again."),
        new("/api/deliveries/{id:guid}/send", "webhook.send_again", FindDeliveryAsync, "Nothing was changed. Delivery is still in progress or the receiver or site is no longer configured."),
        new("/api/endpoints/{site}/{name}/resume", "webhook.resume", FindEndpointAsync, "Nothing was changed. This receiver is already active."),
        new("/api/logging", "log.detail", FindNewSwitchAsync, "Nothing was changed."),
        new("/api/logging/{id:guid}/end", "log.end", FindOldSwitchAsync, "Nothing was changed. This logging session has ended."),
    ];

    public async Task<StaffAnswer> RunAsync(HttpContext http, StaffSession staff, StaffAction action)
    {
        var cancellationToken = http.RequestAborted;
        StaffChange? change = null;
        string? wrong = null;
        string? field = null;
        try
        {
            change = await action.FindAsync(http, await BodyAsync(http.Request, cancellationToken), cancellationToken);
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Invalid)
        {
            field = exception.Fields?.Keys.FirstOrDefault();
            wrong = exception.Fields?.Values.First()[0] ?? "The request is not valid.";
        }

        // The role first: a viewer learns nothing from the other answers.
        if (staff.Role is not StaffRole.Admin)
            return await RefuseAsync(StatusCodes.Status403Forbidden, "Only a Portaqor administrator can change something.", AuditOutcome.Denied);
        if (!staff.IsConfirmed)
            return await RefuseAsync(StatusCodes.Status503ServiceUnavailable, "Not now: Dataverse does not answer, so your role cannot be confirmed. Nothing was changed.", AuditOutcome.Denied);
        if (wrong is not null) return await RefuseAsync(StatusCodes.Status400BadRequest, wrong, AuditOutcome.Failed, field);
        if (change is null) return await RefuseAsync(StatusCodes.Status404NotFound, "Nothing was changed. This item no longer exists.", AuditOutcome.Failed);

        try
        {
            var unit = units.Begin();
            var result = await change.RunAsync(unit, staff.By, cancellationToken);
            var entry = Entry(result);
            audit.AddComplete(unit, entry, AuditOutcome.Succeeded, change.Note is { } note ? [note] : []);
            unit.VerifyWith((connection, token) => IsStoredAsync(connection, entry.Id, token));
            await unit.CommitAsync(cancellationToken);
            LogChanged(logger, staff.ObjectId, action.Name, entry.Reference, entry.Environment, entry.Site ?? "-", staff.By);
            return new StaffAnswer(StatusCodes.Status200OK, result.Message, result.JobId is { } started ? $"/admin/jobs/{started:D}" : null);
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
            var entry = Entry(null);
            audit.AddComplete(unit, entry, outcome, [.. new[] { change?.Note, message }.OfType<string>()]);
            // An entry too many does no harm, so an unknown commit is simply sent again.
            unit.VerifyWith((connection, token) => IsStoredAsync(connection, entry.Id, token));
            await unit.CommitAsync(cancellationToken);
            LogRefused(logger, staff.ObjectId, action.Name, status, entry.Reference, entry.Environment, entry.Site ?? "-", staff.By);
            return new StaffAnswer(status, message, Field: invalidField);
        }

        AuditEntry Entry(StaffResult? result) => new()
        {
            Id = Guid.CreateVersion7(),
            Environment = (change?.Environment ?? sites.Primary).Name,
            Site = change?.Site,
            OriginatorKind = "staff",
            OriginatorName = staff.ObjectId.ToString("D"),
            Work = $"staff {action.Name}",
            Roles = [staff.Role is StaffRole.Admin ? "Portaqor Admin" : "Portaqor Viewer"],
            Record = change?.Contact is { } contact ? new RowReference("contact", contact) : null,
            Reference = result?.Delivery?.Reference ?? change?.Reference ?? Reference.New(),
            JobId = result?.Delivery?.JobId ?? result?.JobId ?? change?.JobId,
        };
    }

    private Task<StaffChange?> FindCancelAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken) => JobAsync(http, (unit, id, by, _) =>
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

    private Task<StaffChange?> FindRetryAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken) => JobAsync(http, (unit, id, by, _) =>
    {
        var revision = JobNumber(body, "revision");
        // A second failure is a different decision, even if the state reads "failed" again.
        // Ended jobs lose their file. A webhook must go through the delivery lock and keep its message ID.
        unit.Add(WorkPhase.JobRow,
            """
            SELECT portaqor.require((SELECT true FROM portaqor.job
                                      WHERE id = $1 AND revision = $2 AND file_id IS NULL AND NOT starts_with(job_type, 'webhook:')
                                        AND (NOT is_public OR finished_at >= clock_timestamp() - $3)
                                        FOR NO KEY UPDATE), 'PQ004')
            """,
            [DbValue.Of(id), DbValue.Of(revision), DbValue.Of(settings.Retention.VisitorJobKeys)]);
        jobs.Retry(unit, id, by);
        return Task.FromResult(new StaffResult("The job is queued again with its original input."));
    }, cancellationToken);

    private Task<StaffChange?> FindResubmitAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken) => JobAsync(http, async (unit, id, by, token) =>
    {
        var child = await jobs.ResubmitAsync(unit, id, JobNumber(body, "revision"), by, token);
        return new StaffResult("A new job was queued from the beginning.", child);
    }, cancellationToken, $"Original job {RouteId(http):D}");

    private async Task<StaffChange?> JobAsync(
        HttpContext http, Func<UnitOfWork, Guid, string, CancellationToken, Task<StaffResult>> run, CancellationToken cancellationToken, string? note = null)
    {
        var id = RouteId(http);
        return await queries.FindJobAsync(id, cancellationToken) is { } job && sites.FindEnvironment(job.Text("environment")!) is { } environment
            ? new StaffChange
            {
                Environment = environment, Site = job.Text("site"), JobId = id, Reference = job.Text("reference")!,
                Note = note, RunAsync = (unit, by, token) => run(unit, id, by, token),
            }
            : null;
    }

    private Task<StaffChange?> FindScheduleAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken) => Task.FromResult(
        registrations.Schedules.GetValueOrDefault((string)http.Request.RouteValues["name"]!) is { } schedule
            ? new StaffChange
            {
                Environment = schedule.Sites[0].Environment, Site = schedule.Sites[0].Name, Note = $"Schedule {schedule.Name}",
                RunAsync = (unit, _, _) =>
                {
                    // Even a run that has already ended invalidates the old confirmation.
                    var site = schedule.Sites[0];
                    unit.Add(WorkPhase.Write,
                        $"""
                        SELECT portaqor.require((SELECT true FROM portaqor.schedule s
                                                  WHERE s.environment = $1 AND s.site = $2 AND s.name = $3
                                                    AND {AdminQueries.ScheduleSnapshot} = $4 FOR NO KEY UPDATE), 'PQ004')
                        """,
                        [DbValue.Of(site.Environment.Name), DbValue.Of(site.Name), DbValue.Of(schedule.Name), DbValue.Of(Field(body, "schedule") ?? "")]);
                    return Task.FromResult(new StaffResult($"An extra run of {schedule.Name} is queued.", jobs.RunSchedule(unit, schedule.Name)));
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
                    return new StaffResult("The message is queued for another delivery with its original ID.", Delivery: queued);
                },
            }
            : null;
    }

    private Task<StaffChange?> FindEndpointAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken)
    {
        var name = (string)http.Request.RouteValues["name"]!;
        return Task.FromResult(sites.Find((string)http.Request.RouteValues["site"]!) is { } site && Names.IsRegistration(name)
            ? new StaffChange
            {
                Environment = site.Environment, Site = site.Name, Note = $"Receiver {name}",
                RunAsync = (unit, by, _) =>
                {
                    deliveries.Resume(unit, site, name, by);
                    return Task.FromResult(new StaffResult($"Deliveries to {name} have resumed. Queued messages can now be sent."));
                },
            }
            : null);
    }

    private async Task<StaffChange?> FindNewSwitchAsync(HttpContext http, JsonElement body, CancellationToken cancellationToken)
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

        EnvironmentRuntime? environment = null;
        if (Field(body, "environment") is { } name && (environment = sites.FindEnvironment(name)) is null) throw Wrong("environment", "There is no environment with this name.");
        if (!int.TryParse(Field(body, "hours"), out var hours) || hours is < 1 or > 24) throw Wrong("hours", "Choose 1 to 24 hours.");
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

    private static async Task<bool> IsStoredAsync(NpgsqlConnection connection, Guid entry, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM portaqor.audit_entry WHERE id = $1)", connection)
        {
            Parameters = { new() { Value = entry, NpgsqlDbType = NpgsqlDbType.Uuid } },
        };
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Staff member {ObjectId} did {Action}. Reference {Reference}, {Environment}/{Site}, {Originator}.")]
    private static partial void LogChanged(ILogger logger, Guid objectId, string action, string reference, string environment, string site, string originator);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Staff member {ObjectId} tried {Action} and was answered {Status}. Reference {Reference}, {Environment}/{Site}, {Originator}.")]
    private static partial void LogRefused(
        ILogger logger, Guid objectId, string action, int status, string reference, string environment, string site, string originator);

    [LoggerMessage(Level = LogLevel.Error, Message = "It is not known whether {Action} of staff member {ObjectId} was stored. {Environment}/{Site}, {Originator}.")]
    private static partial void LogUnknown(ILogger logger, Guid objectId, string action, string environment, string site, string originator);
}
