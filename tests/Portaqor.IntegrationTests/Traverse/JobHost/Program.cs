using System.Globalization;
using Portaqor;
using Portaqor.IntegrationTests.EndToEnd;
using Portaqor.Traverse;

// A small product for tests that kill or freeze a whole process. Its job tells an outside service about each point it reaches and waits for the
// answer, so a test decides where the process stands when something happens to it. It can also be the consumer of the end-to-end tests.
// JobHostNext builds this file again with NEXT_VERSION: the same program one version later, whose job has a new version with another input.
var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration.GetSection("JobHost");
if (settings.GetValue<bool>("ShortTimes"))
{
    builder.Services.AddSingleton(new EngineTimes
    {
        Lease = TimeSpan.FromSeconds(3),
        RenewEvery = TimeSpan.FromSeconds(0.5),
        StopAfter = TimeSpan.FromSeconds(2),
        PollEvery = TimeSpan.FromSeconds(0.2),
        SweepEvery = TimeSpan.FromSeconds(0.2),
        SweepAfterConnected = TimeSpan.FromSeconds(1),
        Grace = TimeSpan.FromSeconds(0.5),
        QueryLimit = TimeSpan.FromSeconds(3),
        RegisterSchedulesEvery = TimeSpan.FromSeconds(1),
    });
}

using var service = new HttpClient(new SocketsHttpHandler { UseProxy = false });
if (settings["Service"] is { } address) service.BaseAddress = new Uri(address);
// The test learns from it which process to kill.
service.DefaultRequestHeaders.Add("Process", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
builder.AddPortaqor(p =>
{
    p.DataverseToken((request, _) => Task.FromResult(new DataverseToken(settings[request.Purpose is DataversePurpose.Pages ? "PagesToken" : "JobsToken"]!, DateTimeOffset.UtcNow.AddHours(1))));
    if (settings["Consumer"] is not null)
    {
        ServiceDesk.Register(p, "customers");
        return;
    }

    if (settings["CatchUp"] is { } table)
    {
        // Each page is told to the service with the first title on it, and the answer comes when the test wants it.
        p.CatchUp("copy", table).Reads("smp_title").Every("0 3 1 1 *").Handle(async (context, page, cancellationToken) =>
        {
            var first = page.Changed.Count > 0 ? page.Changed.Select(row => row.Get<string>("smp_title")).Order(StringComparer.Ordinal).First()! : "nothing";
            var titles = string.Join(',', page.Changed.Select(row => row.Get<string>("smp_title")));
            using var answer = await service.GetAsync($"at/{Uri.EscapeDataString(first)}?attempt={context.Attempt}&rows={Uri.EscapeDataString(titles)}", cancellationToken);
            answer.EnsureSuccessStatusCode();
        });
    }

#if NEXT_VERSION
    var script = p.Job<ScriptInput, ScriptResult>("script", 2).WithoutRecord("test").Allow(Rule.SignedIn());
    // Version 1 called the text "text". Stored jobs of it are converted when they run.
    script.FromVersion(1, old => new System.Text.Json.Nodes.JsonObject { ["words"] = $"converted {old["text"]}" });
#else
    var script = p.Job<ScriptInput, ScriptResult>("script").WithoutRecord("test").Allow(Rule.SignedIn());
#endif
    script.StartableByPages().Input<ScriptAnswer>("answer").Handle(ScriptAsync);
    if (settings["Schedule"] is { } cron)
    {
        p.Job<ScriptInput, ScriptResult>("scheduled").WithoutRecord("test").Allow(Rule.Any(Rule.SignedIn(), Rule.Systems())).Handle(ScriptAsync);
        p.Schedule("often", cron, "Etc/UTC").Starts("scheduled", new ScriptInput("x")).OnSites("customers");
    }

    async Task<ScriptResult> ScriptAsync(JobContext c, ScriptInput input, CancellationToken cancellationToken)
    {
#if NEXT_VERSION
        var text = $"version 2: {input.Words}";
#else
        var text = $"version 1: {input.Text}";
#endif
        // Read here, because a context answers nothing after its attempt has ended.
        var attempt = c.Attempt;
        try
        {
            await AtAsync("begin");
            if (text.Contains("once", StringComparison.Ordinal))
            {
                // A system that knows no request keys. The text says whether it can be found there later.
                var delayed = text.Contains("once delayed", StringComparison.Ordinal);
                var probes = 0;
                var id = await c.StartOnceAsync("ship", async (_, token) =>
                {
                    using var answer = await service.PostAsync("effect", null, token);
                    await AtAsync("effect");
                    return $"attempt {attempt}";
                }, async (_, token) =>
                {
                    await AtAsync("confirm");
                    if (delayed) return ++probes == 2 ? "found" : null;
                    return text.Contains("found", StringComparison.Ordinal) ? "found" : null;
                }, TimeSpan.FromSeconds(delayed ? 5 : 1), cancellationToken);
                return new ScriptResult(attempt, id);
            }

            if (text.Contains("wait", StringComparison.Ordinal)) await c.WaitForAsync<ScriptAnswer>("answer", TimeSpan.FromHours(1), cancellationToken);
            await c.StepAsync("effect", async (step, token) =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "effect") { Headers = { { "Idempotency-Key", step.IdempotencyKey } } };
                using var answer = await service.SendAsync(request, token);
                answer.EnsureSuccessStatusCode();
                await AtAsync("effect");
                return attempt;
            }, cancellationToken);
            await AtAsync("saved");
            await c.StepAsync("last", (_, _) => Task.CompletedTask, cancellationToken);
            await AtAsync("end");
            return new ScriptResult(attempt, text);
        }
        catch (Exception exception)
        {
            // Not with the token of the job, which has often ended.
            using var answer = await service.GetAsync($"at/{exception.GetType().Name}?attempt={attempt}", CancellationToken.None);
            throw;
        }

        async Task AtAsync(string point)
        {
            using var answer = await service.GetAsync($"at/{point}?attempt={attempt}", cancellationToken);
            answer.EnsureSuccessStatusCode();
        }
    }
});

var app = builder.Build();
app.MapPortaqor();
return await app.RunPortaqorAsync(args);

#if NEXT_VERSION
internal sealed record ScriptInput(string Words);
#else
internal sealed record ScriptInput(string Text);
#endif

internal sealed record ScriptAnswer(bool Yes);

internal sealed record ScriptResult(int Attempt, string Text);
