using Portaqor.Performance.Lab;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Portaqor.Performance.Roles;

/// <summary>
/// The host under load: a small consumer of Portaqor with one registration of each kind that the scenarios call. Its settings come from the
/// environment, which the runner writes. Commands of Portaqor, such as upgrade, work as in any host.
/// </summary>
internal static class HostRole
{
    /// <summary>Time that one request waited for Dataverse, set by the listener of the HTTP client metrics.</summary>
    private static readonly AsyncLocal<StrongBox<double>?> Waited = new();

    public static async Task<int> RunAsync(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var slow = TimeSpan.FromMilliseconds(builder.Configuration.GetValue<double>("Perf:SlowMs"));
        using var identity = new HttpClient();
        await using var starts = JobWork.Recorder(builder.Configuration);
        builder.AddPortaqor(p =>
        {
            p.DataverseToken((request, cancellationToken) => TokenAsync(identity, request, cancellationToken));
            Register(p, slow, builder.Configuration.GetValue<bool>("Perf:Broadcast"));
            if (builder.Configuration.GetValue<bool>("Perf:Endurance")) Endurance.EnduranceHost.Register(p);
            JobWork.Register(p, starts);
        });
        JobWork.Configure(builder);
        var app = builder.Build();
        using var dataverseTime = ListenToDataverse(new Uri(app.Configuration["Portaqor:Environments:main:Url"]!).Host);
        app.Use(MeasureAddedAsync);
        if (Sampler.On) app.Use(SendTimes.MeasureAsync);
        app.MapPortaqor();
        app.MapGet("/perf/memory", (bool collect) => Memory(collect));
        // For the clock check of load generators that run on another machine.
        app.MapGet("/perf/time", () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        // Where nothing outside can kill an instance, as on Azure, it ends its own process at once: no drain, no closing of connections.
        if (builder.Configuration.GetValue<bool>("Perf:Killable")) app.MapPost("/perf/kill", () => Environment.FailFast("The lab kills this instance."));
        return await app.RunPortaqorAsync(args);
    }

    internal static async Task<DataverseToken> TokenAsync(HttpClient identity, DataverseTokenRequest request, CancellationToken cancellationToken)
    {
        var client = request.Purpose is DataversePurpose.Pages ? World.PagesApplication : World.JobsApplication;
        var resource = request.Url.GetLeftPart(UriPartial.Authority);
        using var message = new HttpRequestMessage(HttpMethod.Get, $"{resource}/metadata/identity/oauth2/token?resource={Uri.EscapeDataString(resource)}&client_id={client}");
        message.Headers.Add("Metadata", "true");
        using var response = await identity.SendAsync(message, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var answer = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        return new DataverseToken(answer.RootElement.GetProperty("access_token").GetString()!, DateTimeOffset.UtcNow.AddMinutes(55));
    }

    private static void Register(PortaqorBuilder p, TimeSpan slow, bool broadcast)
    {
        // "slow" makes the product side slower on purpose, to see that the comparison notices it.
        Task SlowAsync(CancellationToken cancellationToken) => slow > TimeSpan.Zero ? Task.Delay(slow, cancellationToken) : Task.CompletedTask;

        // No Dataverse and no database: what a call costs by itself.
        p.Operation<PingInput, PingResult>("ping").WithoutRecord("load").Allow(Rule.SignedIn()).ReadOnly().Handle(async (_, input, cancellationToken) =>
        {
            await SlowAsync(cancellationToken);
            return new PingResult(input.Echo);
        });
        p.Operation<ItemInput, ItemView>("read").OnRecord(World.Table, input => input.ItemId, Privilege.Read).Allow(Rule.Baseline())
            .Reads("perf_name", "perf_payload").ReadOnly().Handle(async (context, _, cancellationToken) =>
            {
                await SlowAsync(cancellationToken);
                var row = await context.Record.ReadAsync<ItemRow>(cancellationToken);
                return new ItemView(row.Name, row.Payload);
            });
        p.Operation<ListInput, ListView>("list").OnList(World.Table).Allow(Rule.Baseline()).Reads("perf_name").ReadOnly()
            .Handle(async (context, _, cancellationToken) =>
            {
                await SlowAsync(cancellationToken);
                var page = await context.List.QueryAsync<NameRow>(FetchQuery.From(World.Table).Select("perf_name"), new PageRequest(Size: 20), cancellationToken);
                return new ListView([.. page.Items.Select(item => item.Name)]);
            });
        p.Operation<SaveInput, None>("save").OnRecord(World.Table, input => input.ItemId, Privilege.Write).Allow(Rule.Baseline()).Writes("perf_payload")
            .Handle(async (context, input, cancellationToken) =>
            {
                await SlowAsync(cancellationToken);
                await context.Record.UpdateAsync(new { perf_payload = input.Payload }, cancellationToken);
                return None.Value;
            });

        p.Scope("item").OnRecord(World.Table).Allow(Rule.Baseline());
        p.Message<Note>("note", "item");
        p.Operation<ItemInput, None>("notify").OnRecord(World.Table, input => input.ItemId, Privilege.Read).Allow(Rule.Baseline())
            .Handle(async (context, input, cancellationToken) =>
            {
                await SlowAsync(cancellationToken);
                await context.Live.SendAsync("item", input.ItemId, new Note(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Guid.NewGuid()), cancellationToken);
                return None.Value;
            });

        // For the streams: a topic that every page follows, and one operation that sends to many pages at once.
        p.Scope("news").WithoutRecord("load").Allow(Rule.SignedIn());
        if (broadcast) p.Broadcast<News>("news");
        else p.Message<News>("news", "news");
        p.Message<Direct>("direct");
        p.Operation<BroadcastInput, None>("broadcast").WithoutRecord("load").Allow(Rule.SignedIn()).Handle(async (context, input, cancellationToken) =>
        {
            foreach (var contact in input.Contacts)
                await context.Live.SendToContactAsync(contact, new Direct(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Guid.NewGuid(), input.Window), cancellationToken);
            if (input.News)
            {
                var news = new News(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Guid.NewGuid(), input.Window);
                if (broadcast) await context.Live.BroadcastAsync(news, cancellationToken);
                else await context.Live.SendAsync("news", "all", news, cancellationToken);
            }

            return None.Value;
        });

        CallRegistrations.Register(p, SlowAsync);

        p.Job<WorkInput, None>("work").WithoutRecord("load").Allow(Rule.SignedIn()).StartableByPages().Handle(async (_, input, cancellationToken) =>
        {
            if (input.Milliseconds > 0) await Task.Delay(input.Milliseconds, cancellationToken);
            return None.Value;
        });
    }

    /// <summary>
    /// The memory of this instance. The cgroup value is what the limit of the container counts, with the memory of the sockets in the kernel and
    /// without files that the kernel can drop at any time. A collection shows what is really in use; the lab asks for one only where it says so.
    /// </summary>
    private static MemoryView Memory(bool collect)
    {
        if (collect)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }

        const string Folder = "/sys/fs/cgroup";
        long cgroup = 0;
        long sockets = 0;
        if (File.Exists($"{Folder}/memory.current"))
        {
            var stat = File.ReadAllLines($"{Folder}/memory.stat").Select(line => line.Split(' '))
                .ToDictionary(part => part[0], part => long.Parse(part[1], CultureInfo.InvariantCulture), StringComparer.Ordinal);
            cgroup = long.Parse(File.ReadAllText($"{Folder}/memory.current"), CultureInfo.InvariantCulture) - stat.GetValueOrDefault("inactive_file");
            sockets = stat.GetValueOrDefault("sock");
        }
        else if (File.Exists($"{Folder}/memory/memory.usage_in_bytes"))
        {
            // The older layout, as Azure Container Apps has it. It does not count the sockets.
            var inactive = File.ReadLines($"{Folder}/memory/memory.stat").FirstOrDefault(line => line.StartsWith("total_inactive_file ", StringComparison.Ordinal));
            cgroup = long.Parse(File.ReadAllText($"{Folder}/memory/memory.usage_in_bytes"), CultureInfo.InvariantCulture)
                - (inactive is null ? 0 : long.Parse(inactive.Split(' ')[1], CultureInfo.InvariantCulture));
        }
        else
        {
            // Neither layout is visible: the working set of the process is what is left.
            cgroup = Environment.WorkingSet;
        }

        return new MemoryView(cgroup, sockets, Environment.WorkingSet, GC.GetTotalMemory(forceFullCollection: false), GC.GetGCMemoryInfo().TotalCommittedBytes);
    }

    /// <summary>Adds up, for each request, the time until Dataverse answered. Requests that others share count for the one that started them.</summary>
    private static MeterListener ListenToDataverse(string address)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, listening) =>
            {
                if (instrument.Meter.Name == "System.Net.Http" && instrument.Name == "http.client.request.duration") listening.EnableMeasurementEvents(instrument);
                // With PERF_SAMPLE also what a request waited for before it was sent: a connection of the pool, and a place in the budget.
                if (Sampler.On && instrument.Name is "http.client.request.time_in_queue" or "portaqor.dataverse.wait.duration") listening.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<double>((instrument, seconds, tags, _) =>
        {
            if (instrument.Name == "portaqor.dataverse.wait.duration")
            {
                foreach (var (name, value) in tags)
                    if (name == "portaqor.purpose") Sampler.Add($"budgetwait-{value}", seconds * 1000);
                return;
            }

            if (instrument.Name == "http.client.request.time_in_queue")
            {
                Sampler.Add("poolwait", seconds * 1000);
                return;
            }

            foreach (var (name, value) in tags)
                if (name == "server.address" && value as string == address) Sampler.Add("dataverse", seconds * 1000);
            if (Waited.Value is not { } waited) return;
            foreach (var (name, value) in tags)
            {
                if (name == "server.address" && value as string == address)
                {
                    lock (waited) waited.Value += seconds;
                    return;
                }
            }
        });
        listener.Start();
        return listener;
    }

    /// <summary>Writes the header Perf-Added-Ms: the time until the answer begins, less the time that Dataverse took.</summary>
    private static Task MeasureAddedAsync(HttpContext context, RequestDelegate next)
    {
        var started = Stopwatch.GetTimestamp();
        var waited = Waited.Value = new StrongBox<double>();
        context.Response.OnStarting(() =>
        {
            var added = Stopwatch.GetElapsedTime(started).TotalMilliseconds - (waited.Value * 1000);
            context.Response.Headers["Perf-Added-Ms"] = added.ToString("0.###", CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        });
        return next(context);
    }
}

internal sealed record PingInput(string Echo);

internal sealed record PingResult(string Echo);

internal sealed record ItemInput(Guid ItemId);

internal sealed record ItemView(string Name, string Payload);

internal sealed record ItemRow([property: JsonPropertyName("perf_name")] string Name, [property: JsonPropertyName("perf_payload")] string Payload);

internal sealed record NameRow([property: JsonPropertyName("perf_name")] string Name);

internal sealed record ListInput;

internal sealed record ListView(IReadOnlyList<string> Names);

internal sealed record SaveInput(Guid ItemId, string Payload);

internal sealed record Note(long At, Guid Id);

internal sealed record WorkInput(int Milliseconds);

internal sealed record BroadcastInput(int Window, IReadOnlyList<Guid> Contacts, bool News);

internal sealed record Direct(long At, Guid Id, int Window);

internal sealed record News(long At, Guid Id, int Window);

internal sealed record MemoryView(long Cgroup, long Sockets, long WorkingSet, long Heap, long Committed);
