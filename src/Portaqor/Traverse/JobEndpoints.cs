using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Pipeline;
using Portaqor.Storage;
using Portaqor.Vestige;

namespace Portaqor.Traverse;

/// <summary>The routes with which pages follow, cancel and answer jobs. Starting one is a route of the pipeline.</summary>
internal sealed class JobEndpoints(
    IPageEdge edge, IRequestKeys keys, JobAccess access, WorkUnits units, IAuditTrail audit, EndedJobLog endedJobs, Registrations registrations, PortaqorSettings settings,
    TimeProvider time)
    : IEndpointModule
{
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);
    private static readonly InputContract CancelBody = new(typeof(None));
    private static readonly InputContract InputBody = new(typeof(JobInputBody));
    private static readonly StoredAnswer Accepted = new(StatusCodes.Status202Accepted, "{}"u8.ToArray());

    private static readonly FrozenSet<string> ListQuery = FrozenSet.Create(StringComparer.Ordinal, "type", "record", "unfinished");

    public void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/{site}/jobs", ListJobsAsync);
        endpoints.MapGet("/v1/{site}/jobs/{id}", (HttpContext http) => edge.RunAsync(http, Route("job.read"), Bounded(ReadAsync)));
        endpoints.MapPost("/v1/{site}/job-starts/{type}", (HttpContext http) => edge.RunAsync(http, Route("job.recover"), Bounded(RecoverAsync)));
        endpoints.MapPost("/v1/{site}/jobs/{id}/cancel", (HttpContext http) => edge.RunAsync(http, Route("job.cancel"), Bounded(CancelAsync)));
        endpoints.MapPost("/v1/{site}/jobs/{id}/input", (HttpContext http) => edge.RunAsync(
            http, Route("job.input") with { BodyLimit = settings.Limits.BodyKb * 1024, VisitorBodyLimit = settings.Limits.BodyKb * 1024 }, Bounded(AnswerAsync)));
    }

    // The page edge resolves the site from the route before dispatching the call.
    private Task ListJobsAsync(HttpContext http) =>
        edge.RunAsync(http, new PageRoute(CallKind.JobRequest, "jobs", Query: ListQuery), Bounded(ListAsync));

    /// <summary>
    /// The time limit of an operation holds for these calls too. Without it a page would wait for a Dataverse that says nothing, far longer
    /// than any proxy does.
    /// </summary>
    private Func<PageCaller, CancellationToken, Task> Bounded(Func<PageCaller, CancellationToken, Task> run) => async (caller, aborted) =>
    {
        var left = settings.Limits.Duration - caller.Call.Timings.Elapsed;
        using var limit = new CancellationTokenSource(left > TimeSpan.Zero ? left : TimeSpan.Zero, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(aborted, limit.Token);
        try
        {
            await run(caller, either.Token);
        }
        catch (OperationCanceledException exception) when (limit.IsCancellationRequested && !aborted.IsCancellationRequested)
        {
            throw new PortaqorException(ErrorCode.Unavailable, "The time limit of the call was reached.", exception);
        }
    };

    private static PageRoute Route(string name) => new(CallKind.JobRequest, name, AllowVisitors: true);

    /// <summary>A reload can lose the answer to an accepted job. Recovery never replays input, uploads, or the start itself.</summary>
    private async Task RecoverAsync(PageCaller caller, CancellationToken cancellationToken)
    {
        await caller.ReadAsync(CancelBody, cancellationToken);
        var call = caller.Call;
        if (caller.Http.GetRouteValue("type") is not string type || !registrations.Jobs.TryGetValue(type, out var definition)
            || !definition.StartableByPages || !definition.Sites.Contains(call.Site)
            || await keys.FindStartedJobAsync(caller, definition.Label, settings.Retention.RequestKeys, cancellationToken) is not { } id)
        {
            caller.Http.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var job = await access.FindAsync(call, id, JobAction.Watch, null, settings.MaxDecisionAge, cancellationToken);
        if (job.Type != type || job.Site != call.Site)
            throw new PortaqorException(ErrorCode.Denied, "This job cannot be recovered here.");
        await WriteAsync(caller, StatusCodes.Status200OK, JsonSerializer.SerializeToUtf8Bytes(new { id }), cancellationToken);
    }

    private async Task ListAsync(PageCaller caller, CancellationToken cancellationToken)
    {
        var jobs = await access.ListAsync(caller.Call, ReadFilter(caller.Http.Request.Query), settings.MaxDecisionAge, cancellationToken);
        using var body = new MemoryStream();
        await using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("items");
            foreach (var job in jobs) Write(writer, job);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        await WriteAsync(caller, StatusCodes.Status200OK, body.ToArray(), cancellationToken);
    }

    /// <summary>
    /// <c>?type=export&amp;record=smp_order:{id}&amp;unfinished=true</c>. A name that nobody registered finds nothing, like one that the contact never used. None of
    /// the values is a secret.
    /// </summary>
    private static JobFilter ReadFilter(IQueryCollection query)
    {
        string? type = query["type"], record = query["record"], unfinished = query["unfinished"];
        if (type is not null && !Names.IsRegistration(type)) throw PortaqorException.InvalidField("type", "This is no name of a job.");
        if (unfinished is not (null or "true" or "false")) throw PortaqorException.InvalidField("unfinished", "Use true or false.");
        if (record is null) return new JobFilter(type, null, unfinished == "true");
        return record.Split(':') is [var table, var text] && Names.IsColumn(table) && Guid.TryParseExact(text, "D", out var id)
            ? new JobFilter(type, new RowReference(table, id), unfinished == "true")
            : throw PortaqorException.InvalidField("record", "Use the form table:id.");
    }

    private async Task ReadAsync(PageCaller caller, CancellationToken cancellationToken)
    {
        var job = await access.FindAsync(caller.Call, ReadId(caller), JobAction.Watch, null, settings.MaxDecisionAge, cancellationToken);
        using var body = new MemoryStream();
        await using (var writer = new Utf8JsonWriter(body)) Write(writer, job);
        await WriteAsync(caller, StatusCodes.Status200OK, body.ToArray(), cancellationToken);
    }

    /// <summary>What is stored, and what the caller may do with it.</summary>
    private static void Write(Utf8JsonWriter writer, JobView job)
    {
        writer.WriteStartObject();
        foreach (var member in job.Wire.EnumerateObject()) member.WriteTo(writer);
        if (job.CanCancel is { } canCancel)
        {
            writer.WriteStartObject("can");
            writer.WriteBoolean("cancel", canCancel);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private async Task CancelAsync(PageCaller caller, CancellationToken cancellationToken)
    {
        var id = ReadId(caller);
        await caller.ReadAsync(CancelBody, cancellationToken);
        var key = keys.Read(caller, KeyHash.Of("job.cancel", id.ToString("D")));
        var job = await access.FindAsync(caller.Call, id, JobAction.Cancel, null, settings.MaxDecisionAge, cancellationToken);
        var ended = new List<EndedJob>();
        // A job that has ended meanwhile is no error: the page gets what it wanted.
        await RunOnceAsync(caller, key, job, work => JobControl.AddCancel(work, id, OriginatorText.WithoutPerson(caller.Call.Originator), ended), cancellationToken);
        endedJobs.Write(ended);
    }

    private async Task AnswerAsync(PageCaller caller, CancellationToken cancellationToken)
    {
        var id = ReadId(caller);
        // The body can be large, and anybody can invent a job key.
        if (caller.Call.IsPublic) await access.RequireKeyAsync(caller.Call, id, cancellationToken);
        var body = (JobInputBody)await caller.ReadAsync(InputBody, cancellationToken);
        // The permission comes first: what is wrong with a value tells how the job looks inside.
        var job = await access.FindAsync(caller.Call, id, JobAction.Input, body.Name, settings.MaxDecisionAge, cancellationToken);
        var contract = registrations.Jobs[job.Type].Inputs[body.Name].Input;
        var value = contract.Read(body.Value.Utf8, caller.Call.Services);
        var key = keys.Read(caller, KeyHash.Of(Encoding.UTF8.GetBytes("job.input"), id.ToByteArray(), Encoding.UTF8.GetBytes(body.Name), contract.Hash(value)));
        if (await keys.FindAsync(caller.Call, key, cancellationToken) is { } stored)
        {
            await WriteAsync(caller, stored, cancellationToken);
            return;
        }

        if (job.IsFinished) throw new PortaqorException(ErrorCode.Conflict, $"Job {id} has ended.");
        var json = contract.Write(value);
        await RunOnceAsync(caller, key, job, work => JobControl.AddInput(work, id, body.Name, json, caller.Call.Originator), cancellationToken);
    }

    /// <summary>Stores the change, its audit entry and the request key together, and answers. A repeated request gets the first answer.</summary>
    private async Task RunOnceAsync(PageCaller caller, RequestKey key, JobView job, Action<UnitOfWork> add, CancellationToken cancellationToken)
    {
        var call = caller.Call;
        var entry = AuditEntry.For(call) with { Record = job.Record, Rule = job.Rule, JobId = job.Id };
        while (true)
        {
            var work = units.Begin();
            add(work);
            keys.ClaimAndFinish(work, call, key, Accepted);
            audit.AddComplete(work, entry, AuditOutcome.Succeeded, []);
            try
            {
                await call.CommitAsync(work, cancellationToken);
                await WriteAsync(caller, Accepted, cancellationToken);
                return;
            }
            catch (KeyTakenException)
            {
                if (await keys.ClaimAsync(call, key, TimeLimit, null, cancellationToken) is { } stored)
                {
                    await WriteAsync(caller, stored, cancellationToken);
                    return;
                }

                // The other call has failed and freed the key. It is ours now, and must be free again for the next round.
                await keys.FailedAsync(call, key);
            }
        }
    }

    /// <summary>An ID of another form is as unknown as a job that does not exist.</summary>
    private static Guid ReadId(PageCaller caller) =>
        Guid.TryParseExact(caller.Http.GetRouteValue("id") as string, "D", out var id) ? id : throw new PortaqorException(ErrorCode.Denied, "This is no job ID.");

    private static Task WriteAsync(PageCaller caller, StoredAnswer answer, CancellationToken cancellationToken) =>
        WriteAsync(caller, answer.Status, answer.Result ?? "{}"u8.ToArray(), cancellationToken);

    private static async Task WriteAsync(PageCaller caller, int status, byte[] json, CancellationToken cancellationToken)
    {
        var response = caller.Http.Response;
        response.StatusCode = status;
        response.ContentType = "application/json";
        response.ContentLength = json.Length;
        await response.Body.WriteAsync(json, cancellationToken);
    }
}

/// <summary>Body of an input. Only the name says which type the value has, so it is bound in a second step.</summary>
internal sealed record JobInputBody(string Name, RawJson Value);

/// <summary>A value that is read later with the contract of its type, as strictly as a body.</summary>
[JsonConverter(typeof(Converter))]
internal sealed record RawJson(byte[] Utf8)
{
    internal sealed class Converter : JsonConverter<RawJson>
    {
        public override RawJson Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            // The original text, so that repeated names are still there and refused.
            return new RawJson(Encoding.UTF8.GetBytes(document.RootElement.GetRawText()));
        }

        public override void Write(Utf8JsonWriter writer, RawJson value, JsonSerializerOptions options) => writer.WriteRawValue(value.Utf8);
    }
}
