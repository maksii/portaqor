using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Echo;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>A message of the tests.</summary>
public record Comment(string Text, int Number = 0);

/// <summary>A declared message type must not send what a handler adds to it.</summary>
public sealed record CommentWithSecret(string Text, string Secret) : Comment(Text);

/// <summary>A private marker on one scope.</summary>
public sealed record Visit(Guid VisitId);

/// <summary>A message to one contact.</summary>
public sealed record Greeting(string Text);

public sealed record FormEdit(int Viewers);

public sealed record ReviewDue(string Day);

/// <summary>Public notice for site streams.</summary>
public sealed record Maintenance(int Minutes);

/// <summary>Public notice with a variable length.</summary>
public sealed record PublicNotice(string Text);

/// <summary>Shared state of the tests.</summary>
public sealed record Presence(string Status);

/// <summary>Moves an in-flight access decision past its deadline without waiting for wall time.</summary>
internal sealed class PollClock : TimeProvider
{
    private int _seconds;

    public void Advance(int seconds) => Volatile.Write(ref _seconds, seconds);

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddSeconds(Volatile.Read(ref _seconds));

    public override long GetTimestamp() => base.GetTimestamp() + Volatile.Read(ref _seconds) * TimestampFrequency;
}

/// <summary>
/// The product with one database, any number of instances and rules that the test controls. Sites: <c>customers</c> and <c>partners</c> in the
/// environment <c>main</c>, <c>shop</c> in <c>other</c>.
/// </summary>
internal sealed class EchoWorld : IAsyncDisposable
{
    private readonly List<Product> _instances = [];
    private readonly List<IAsyncDisposable> _owned = [];

    public FakeRules Rules { get; } = new();

    /// <summary>The clock of all instances and portals.</summary>
    public TimeProvider Time { get; private init; } = TimeProvider.System;

    public Product First => _instances[0];

    public string Database => First.Database;

    public static async Task<EchoWorld> StartAsync(
        PostgresFixture postgres, Dictionary<string, string?>? settings = null, TimeProvider? time = null, bool oneSite = false, string? database = null,
        Action<IServiceCollection>? services = null, IReadOnlyCollection<Type?>? without = null, Action<PortaqorBuilder>? register = null)
    {
        var world = new EchoWorld { Time = time ?? TimeProvider.System };
        var main = await new FakeDataverse("main").StartAsync();
        world._owned.Add(main);
        List<ProductSite> sites = [await world.SiteAsync("customers", main)];
        if (!oneSite)
        {
            var other = await new FakeDataverse("other").StartAsync();
            world._owned.Add(other);
            sites.AddRange([await world.SiteAsync("partners", main), await world.SiteAsync("shop", other)]);
        }

        // Some tests open the streams of one contact again and again. The product itself allows 60 in a minute.
        var options = new Dictionary<string, string?>(settings ?? []);
        options.TryAdd("Portaqor:Limits:PerMinute", "10000");
        world._instances.Add(await Product.StartAsync(postgres, p =>
        {
            Register(p, oneSite);
            register?.Invoke(p);
        }, new ProductOptions
        {
            Sites = sites,
            Database = database,
            Without = without ?? [],
            Settings = options,
            Services = all =>
            {
                all.AddSingleton<IAccessControl>(world.Rules);
                all.AddSingleton<IJobAccess>(world.Rules);
                if (time is not null) all.AddSingleton(time);
                services?.Invoke(all);
            },
        }));
        await IsReadingAsync(world.First);
        return world;
    }

    /// <summary>Another instance on the same database.</summary>
    public async Task<Product> AddInstanceAsync()
    {
        var instance = await First.StartAnotherAsync();
        _instances.Add(instance);
        await IsReadingAsync(instance);
        return instance;
    }

    public Task<PageStream> OpenAsync(
        Guid contact, object[]? scopes = null, Guid[]? jobs = null, string? after = null, Product? on = null, string site = "customers", HttpClient? client = null,
        bool notices = false) =>
        PageStream.OpenAsync(client ?? Client(contact, site, on), site, Follow(jobs ?? [], scopes ?? [], after, notices));

    private static object Follow(Guid[] jobs, object[] scopes, string? after, bool notices) =>
        notices ? new { jobs, scopes, after, notices } : new { jobs, scopes, after };

    /// <summary>The same question with <c>Accept: application/json</c>.</summary>
    public async Task<(int Status, JsonElement Body)> AskAsync(
        Guid? contact, object[]? scopes = null, Guid[]? jobs = null, string? after = null, Product? on = null, string site = "customers", string? jobKey = null,
        bool polling = false, bool notices = false, bool isHidden = false)
    {
        using var client = Client(contact, site, on);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/{site}/events") { Content = JsonContent.Create(Follow(jobs ?? [], scopes ?? [], after, notices)) };
        request.Headers.Accept.ParseAdd(isHidden ? "application/json; presence=2" : polling ? "application/json; presence=1" : "application/json");
        if (jobKey is not null) request.Headers.Add("Portaqor-Job-Key", jobKey);
        using var response = await client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    public HttpClient Client(Guid? contact, string site = "customers", Product? on = null) => (on ?? First).Client(contact, First.Sites.Single(known => known.Name == site));

    /// <summary>A call as a handler has it.</summary>
    public static CallState Call(Product on, Originator originator, params string[] sites)
    {
        var registry = on.Services.GetRequiredService<SiteRegistry>();
        List<SiteRuntime> found = [.. sites.Select(site => registry.Find(site)!)];
        return on.Services.GetRequiredService<CallFactory>().Create(new CallStart
        {
            Kind = CallKind.Operation, Name = "operation test", Site = found[0], Sites = found, Originator = originator, Reference = "TEST-TEST", Services = on.Services,
        });
    }

    public CallState Call(Guid contact, Product? on = null, string site = "customers") => Call(on ?? First, new Originator(OriginatorKind.Contact, contact), site);

    public CallState System(params string[] sites) => Call(First, new Originator(OriginatorKind.System, Name: "erp"), sites.Length == 0 ? ["customers"] : sites);

    public Task ChangeAsync(string key, Product? on = null) => Call(on ?? First, new Originator(OriginatorKind.System, Name: "erp"), "customers").Live.ChangedAsync("topic", key, Token);

    public async Task ExecuteAsync(string sql, params NpgsqlParameter[] parameters) => await ScalarAsync(sql, parameters);

    public async Task<object?> ScalarAsync(string sql, params NpgsqlParameter[] parameters)
    {
        await using var command = First.Services.GetRequiredService<IDatabase>().Source.CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        return await command.ExecuteScalarAsync(Token);
    }

    /// <summary>Runs the retention tasks of this module once, as Storage does.</summary>
    public async Task SweepAsync()
    {
        foreach (var task in First.Services.GetServices<IRetentionTask>().Where(task => task is EventRetention or StateSweep))
            while (await task.RunBatchAsync(Token)) { }
    }

    public async ValueTask DisposeAsync()
    {
        for (var index = _instances.Count - 1; index >= 0; index--) await _instances[index].DisposeAsync();
        foreach (var owned in _owned) await owned.DisposeAsync();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static void Register(PortaqorBuilder p, bool oneSite)
    {
        p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
        p.Scope("topic").WithoutRecord("Invented for tests.").Allow(Rule.SignedIn());
        p.Scope("page").WithoutRecord("A page with counts only.").Allow(Rule.SignedIn()).TrackPresence();
        p.Scope("form").WithoutRecord("A form with viewers.").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true);
        p.Message<Comment>("comment.added", "case", "topic");
        p.Message<Visit>("visit.started", "topic");
        p.Message<Greeting>("greeting");
        p.Message<FormEdit>("form.edited", "form");
        p.Message<ReviewDue>("review.due", "form");
        p.Broadcast<Maintenance>("maintenance");
        p.Broadcast<PublicNotice>("notice");
        p.State<Presence>("presence", "topic", TimeSpan.FromSeconds(30));
        p.State<Greeting>("brief", "topic", TimeSpan.FromSeconds(1));
        if (oneSite) return;
        p.Scope("local").WithoutRecord("Only on one site.").Allow(Rule.SignedIn()).OnSites("customers");
        p.Scope("shared").WithoutRecord("Reaches both sites.").Allow(Rule.SignedIn()).OnSites("partners").SharedWith("customers");
        p.Message<Presence>("shared.note", "shared");
        p.State<Presence>("lock", "shared", TimeSpan.FromSeconds(30));
        p.State<Greeting>("shared-brief", "shared", TimeSpan.FromSeconds(1));
    }

    private async Task<ProductSite> SiteAsync(string name, FakeDataverse dataverse)
    {
        var portal = await new FakePortal { Time = Time }.StartAsync();
        _owned.Add(portal);
        return new ProductSite(name, dataverse, dataverse.Site(name, DataModel.Standard), portal);
    }

    /// <summary>The reader can have a position while pages still get 503 for an environment awaiting a startup retry.</summary>
    public static Task IsReadingAsync(Product instance)
    {
        var startup = instance.Services.GetRequiredService<Hosting.StartupState>();
        var streams = instance.Services.GetRequiredService<LiveStreams>();
        return Eventually.TrueAsync(() => startup.IsAllChecked && streams.State is not null, TimeSpan.FromSeconds(30), "all environment checks and the first event position");
    }
}
