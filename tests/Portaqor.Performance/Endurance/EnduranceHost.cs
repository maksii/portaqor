using System.Security.Cryptography;
using Portaqor.Performance.Roles;

namespace Portaqor.Performance.Endurance;

/// <summary>
/// The registrations of the endurance scenario, beside those of the lab's host. Every piece of work ends with a step that sends the outgoing webhook
/// <c>perf.done</c>, so the ledger sees each committed end exactly once, and calls the outside service in a step before it.
/// </summary>
internal static class EnduranceHost
{
    public static void Register(PortaqorBuilder p)
    {
        p.Service("sink", ServiceSignIn.None());
        p.Webhook<PerfDone>("perf.done");

        p.Job<EndureJobInput, None>("endure.job").OnRecord(World.Table, input => input.ItemId, Privilege.Read).Allow(Rule.Baseline())
            .Reads("perf_name").StartableByPages().Handle(async (context, input, cancellationToken) =>
            {
                if (input.WaitSeconds > 0) await Task.Delay(TimeSpan.FromSeconds(input.WaitSeconds), cancellationToken);
                await EffectAsync(context, input.Marker, "job", cancellationToken);
                await context.Record.ReadAsync<NameRow>(cancellationToken);
                await Task.Delay(Random.Shared.Next(200), cancellationToken);
                await DoneAsync(context, input.Marker, "job", cancellationToken);
                return None.Value;
            });

        p.Job<UploadInput, None>("endure.upload").WithoutRecord("load").Allow(Rule.SignedIn()).AcceptsFile(1, ".csv").StartableByPages()
            .Handle(async (context, input, cancellationToken) =>
            {
                await using (var file = await context.File.OpenReadAsync(cancellationToken))
                {
                    var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken));
                    if (hash != input.Sha256) throw new PermanentJobException("The content of the file differs from what was sent.");
                }

                await EffectAsync(context, input.Marker, "upload", cancellationToken);
                await DoneAsync(context, input.Marker, "upload", cancellationToken);
                return None.Value;
            });

        p.Caller("shop", CallerSignIn.StandardWebhooks()).Event<PaidEvent>("order.paid").Handle(async (context, input, cancellationToken) =>
        {
            await EffectAsync(context, input.Marker, "hook", cancellationToken);
            await context.AsApplication("load").ReadAsync<NameRow>(World.Table, World.Item(0, 0), cancellationToken);
            await DoneAsync(context, input.Marker, "hook", cancellationToken);
        });

        p.Job<TickInput, None>("endure.tick").WithoutRecord("load").Allow(Rule.Systems()).Handle(async (context, _, cancellationToken) =>
        {
            await DoneAsync(context, "tick", "tick", cancellationToken);
            return None.Value;
        });
        p.Schedule("endure-tick", "* * * * *", "UTC").Starts("endure.tick", new TickInput()).MissedRuns(Missed.RunOnce);

        p.CatchUp("endure-changes", Protocol.ChangeTable).Reads("perf_marker").Every("* * * * *").Handle(async (context, changes, cancellationToken) =>
            await context.StepAsync("report", async (_, stop) =>
            {
                var report = new ChangeReport([.. changes.Changed.Select(row => row.Get<string>("perf_marker") ?? "")], changes.Deleted);
                using var response = await context.Service("sink").PostAsJsonAsync("changes", report, stop);
                response.EnsureSuccessStatusCode();
            }, cancellationToken));

        p.Operation<CreateInput, CreatedRow>("endure.create").OnCreate(World.Table).Allow(Rule.Baseline()).Writes("perf_name", "perf_payload")
            .Handle(async (context, input, cancellationToken) =>
                new CreatedRow(await context.NewRecords.CreateAsync(new { perf_name = input.Marker, perf_payload = "x" }, cancellationToken)));

        p.Operation<PublicQuestion, PingResult>("endure.public").WithoutRecord("load").Allow(Rule.Custom<AnyVisitor>())
            .Public(new PublicLimits(BodyKb: 4, Seconds: 10, PerAddressPerMinute: 600, PerReferencePerHour: 100), input => input.Reference).ReadOnly()
            .Handle((_, input, _) => Task.FromResult(new PingResult(input.Reference)));

        p.Message<Marked>("marked", "item");
        p.Operation<MarkedNotify, None>("endure.notify").OnRecord(World.Table, input => input.ItemId, Privilege.Read).Allow(Rule.Baseline())
            .Handle(async (context, input, cancellationToken) =>
            {
                await context.Live.SendAsync("item", input.ItemId, new Marked(input.Marker), cancellationToken);
                return None.Value;
            });
    }

    /// <summary>The effect outside: it carries the key of the step, so a repeated step is the same effect.</summary>
    private static Task EffectAsync(WorkContext context, string marker, string kind, CancellationToken cancellationToken) =>
        context.StepAsync("effect", async (step, stop) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "effects") { Content = JsonContent.Create(new EffectCall(marker, kind, context.JobId)) };
            request.Headers.Add("Idempotency-Key", step.IdempotencyKey);
            using var response = await context.Service("sink").SendAsync(request, stop);
            response.EnsureSuccessStatusCode();
        }, cancellationToken);

    /// <summary>The webhook is stored with the step, so there is exactly one for each job.</summary>
    private static Task DoneAsync(WorkContext context, string marker, string kind, CancellationToken cancellationToken) =>
        context.StepAsync("done", (_, stop) => context.Webhooks.SendAsync(new PerfDone(marker, kind, context.JobId), stop), cancellationToken);
}

/// <summary>Every visitor may ask: the public rule only has to exist.</summary>
internal sealed class AnyVisitor : IAccessEvaluator
{
    public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.Allow());
}
