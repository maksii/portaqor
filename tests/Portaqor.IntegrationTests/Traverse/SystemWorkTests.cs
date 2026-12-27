using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Portaqor.Calls;
using Portaqor.Rift;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>Work of calling systems and of outgoing webhooks, which no person waits for, leaves workers for contacts.</summary>
public sealed class SystemWorkTests(PostgresFixture postgres)
{
    private static readonly string[] Events = ["order.paid", "order.shipped", "stock.counted"];

    private readonly ConcurrentQueue<string> _order = new();
    private volatile bool _systemsHang = true;

    private sealed record Order(string Number);

    private sealed record Closed(string Text);

    [Theory]
    [InlineData(false, "denied")]
    [InlineData(true, "succeeded")]
    public async Task A_queued_child_needs_its_caller_and_cannot_reach_new_sites(bool keepCaller, string expected)
    {
        var seen = new ConcurrentQueue<string>();
        Action<PortaqorBuilder> Register(params string[] sites) => p =>
        {
            if (sites.Length > 0) JobCaller.Register(p, "billing", sites);
            p.Job<Note, None>("report").WithoutRecord("Report for billing.").Allow(Rule.Systems()).Handle((context, _, _) =>
            {
                seen.Enqueue($"{context.Originator.Name} {string.Join(' ', context.Sites.Select(site => site.Name))}");
                return Task.FromResult(None.Value);
            });
        };

        await using var lab = await JobLab.CreateAsync(postgres, Register("customers"));
        var options = new JobInstanceOptions { Settings = JobCaller.Settings("billing") };
        var old = lab.Add(options);
        var call = old.Call(originator: new Originator(OriginatorKind.System, Name: "billing"));
        var child = await call.Jobs.StartAsync("report", new Note("invoice"), JobLab.Token);

        await lab.StartAsync(keepCaller ? options with { Register = Register("customers", "partners") } : new JobInstanceOptions { Register = Register() });
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE id = $1 AND finished_at IS NOT NULL", child)));
        Assert.Equal(expected, await lab.StateAsync(child));
        if (keepCaller) Assert.Equal(["billing customers"], seen);
        else Assert.Empty(seen);
    }

    [Fact]
    public async Task A_system_job_and_its_children_only_reach_sites_allowed_to_the_parent()
    {
        var seen = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            JobCaller.Register(p, "billing", "customers", "partners");
            p.Job<Note, None>("parent").WithoutRecord("Customers only.").Allow(Rule.Systems()).OnSites("customers").Handle(async (context, input, stop) =>
            {
                seen.Enqueue(string.Join(' ', context.Sites.Select(site => site.Name)));
                await context.StepAsync("child", (_, token) => context.Jobs.StartAsync("child", input, token), stop);
                return None.Value;
            });
            p.Job<Note, None>("child").WithoutRecord("Send the notice.").Allow(Rule.Systems()).Handle((context, _, _) =>
            {
                seen.Enqueue(string.Join(' ', context.Sites.Select(site => site.Name)));
                return Task.FromResult(None.Value);
            });
        });
        var instance = lab.Add(new JobInstanceOptions { Settings = JobCaller.Settings("billing") });
        var call = instance.Call(originator: new Originator(OriginatorKind.System, Name: "billing"));
        await instance.StartJobAsync("parent", new Note("invoice"), call, start => start with { Sites = instance.Registrations.Callers["billing"].Sites });
        await instance.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'")));
        Assert.Equal(["customers", "customers"], seen);
    }

    [Theory]
    // One system with two events, on one site.
    [InlineData(8, 1, 2, 1, 4)]
    // Two systems with three events each, on two sites; then on one of them.
    [InlineData(8, 2, 3, 2, 6)]
    [InlineData(8, 2, 3, 1, 4)]
    // Small deployments.
    [InlineData(4, 2, 2, 2, 3)]
    [InlineData(2, 2, 2, 2, 1)]
    public async Task Events_leave_workers_for_contacts(int workers, int callers, int events, int sites, long most)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => Register(p, callers));
        var instance = lab.Add(new JobInstanceOptions { Workers = workers, Settings = Keys(callers) });
        for (var site = 0; site < sites; site++)
            for (var caller = 0; caller < callers; caller++)
                foreach (var name in Events.Take(events))
                    await AddEventsAsync(instance, 10, $"system{caller}", name, site == 0 ? "customers" : "partners");
        await instance.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(most, await RunningAsync(lab)));

        // With two workers one site has one of them, whoever asks, so the contact is of a third site.
        var portal = workers == 2 ? "staff" : "customers";
        await lab.WaitForAsync(await instance.StartJobAsync("report", new Note("contact"), Guid.NewGuid(), portal), "succeeded", TimeSpan.FromSeconds(3));
        Assert.Equal(most, await RunningAsync(lab));
    }

    [Theory]
    // One receiver that hangs, with deliveries of two sites; then two of them, for two sites and for one.
    [InlineData(1, 2, 4)]
    [InlineData(2, 2, 6)]
    // The lab has three sites, so one of them has 6 of the 8 workers, and systems have 4 of those.
    [InlineData(2, 1, 4)]
    public async Task Receivers_that_hang_leave_workers_for_contacts(int endpoints, int sites, long most)
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var settings = new Dictionary<string, string?>();
        for (var number = 0; number < endpoints; number++)
        {
            var endpoint = $"Portaqor:WebhookEndpoints:slow{number}:";
            settings[endpoint + "Url"] = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/";
            settings[endpoint + "AllowedNetworks:0"] = "127.0.0.0/8";
            settings[endpoint + "Types:0"] = "case.closed";
            settings[endpoint + "Secrets"] = "whsec_" + Convert.ToBase64String(new byte[32]);
        }

        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Register(p, 0);
            p.Webhook<Closed>("case.closed");
        });
        var instance = lab.Add(new JobInstanceOptions { Workers = 8, Settings = settings });
        string[] both = ["customers", "partners"];
        foreach (var site in both[..sites])
        {
            for (var number = 0; number < 10; number++)
                await instance.Call(site: site, originator: new Originator(OriginatorKind.System, Name: "test")).Webhooks.SendAsync(new Closed("x"), JobLab.Token);
        }

        await instance.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(most, await RunningAsync(lab)));

        await lab.WaitForAsync(await instance.StartJobAsync("report", new Note("contact"), Guid.NewGuid()), "succeeded", TimeSpan.FromSeconds(3));
        Assert.Equal(most, await RunningAsync(lab));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task With_few_workers_contacts_and_systems_take_turns(int workers)
    {
        _systemsHang = false;
        await using var lab = await JobLab.CreateAsync(postgres, p => Register(p, 1));
        var instance = lab.Add(new JobInstanceOptions { Workers = workers, Settings = Keys(1) });
        // The events came first, and each contact has one job, so that no limit of a contact is in play.
        await AddEventsAsync(instance, 8, "system0", "order.paid", "customers");
        for (var number = 0; number < 4; number++) await instance.StartJobAsync("report", new Note("contact"), Guid.NewGuid());
        await instance.StartAsync();
        await Eventually.TrueAsync(() => _order.Count == 12);

        // The contacts do not wait behind the events, and the events do not wait behind the contacts.
        var first = _order.Take(8).ToList();
        Assert.Equal(4, first.Count(kind => kind == "contact"));
        Assert.Equal(4, first.Count(kind => kind == "system"));
    }

    private static Dictionary<string, string?> Keys(int callers) => Enumerable.Range(0, callers).ToDictionary(
        number => $"Portaqor:Callers:system{number}:KeyHashes", number => (string?)$"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"key-of-system-{number}-0123456789-0123456789")))}");

    private static Task<long> RunningAsync(JobLab lab) => lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'running'");

    private void Register(PortaqorBuilder p, int callers)
    {
        p.Job<Note, Answer>("report").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) =>
        {
            _order.Enqueue("contact");
            return Task.FromResult(new Answer(""));
        });
        for (var number = 0; number < callers; number++)
        {
            var caller = p.Caller($"system{number}", CallerSignIn.ApiKey("X-Key")).OnSites("customers", "partners");
            foreach (var name in Events)
            {
                caller.Event<Order>(name).EventId(order => order.Number).Handle(async (_, _, cancellationToken) =>
                {
                    _order.Enqueue("system");
                    if (_systemsHang) await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
                });
            }
        }
    }

    /// <summary>Jobs of accepted events, as the address for events stores them.</summary>
    private static async Task AddEventsAsync(JobInstance instance, int count, string caller, string name, string site)
    {
        var starter = (IJobStarter)instance.Services.GetService(typeof(IJobStarter))!;
        var definition = instance.Registrations.Callers[caller].Events[name];
        var work = instance.Units.Begin();
        for (var number = 0; number < count; number++)
        {
            var id = Guid.CreateVersion7();
            starter.Add(work, new JobStart
            {
                Id = id, Type = definition.JobType, Version = 1, MaxFailures = definition.MaxFailures, Sites = [instance.Sites.Find(site)!],
                Originator = new Originator(OriginatorKind.System, Name: caller), Reference = Calls.Reference.New(),
                Input = Encoding.UTF8.GetBytes($$"""{"number":"{{id:N}}"}"""), EventId = id.ToString("N"),
            });
        }

        await work.CommitAsync(JobLab.Token);
    }
}
