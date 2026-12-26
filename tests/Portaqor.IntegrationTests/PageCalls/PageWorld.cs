using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Scry;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>The product with fakes for the modules around Pipeline, and pages that call it.</summary>
internal sealed class PageWorld : IAsyncDisposable
{
    public static readonly Guid Ada = Guid.Parse("0c000000-0000-4000-8000-000000000001");
    public static readonly Guid Ben = Guid.Parse("0c000000-0000-4000-8000-000000000002");

    private readonly List<Product> _instances = [];
    private readonly List<IAsyncDisposable> _owned = [];

    public FakeAccess Access { get; } = new();

    public FakeJournal Journal { get; } = new();

    public FakeSwitches Switches { get; } = new();

    public Product First => _instances[0];

    public Product Second => _instances[1];

    public string Logs => string.Join('\n', _instances.Select(instance => instance.Logs.ToString()));

    /// <param name="postgres">The server.</param>
    /// <param name="register">Registrations of the test.</param>
    /// <param name="settings">Added to the defaults.</param>
    /// <param name="time">Null: the real clock.</param>
    /// <param name="instances">Their number.</param>
    /// <param name="database">Null: a new one.</param>
    /// <param name="sites">With more than one, <c>partners</c> is in the same environment and <c>shop</c> in another.</param>
    /// <param name="services">Replaces more services.</param>
    public static async Task<PageWorld> StartAsync(
        PostgresFixture postgres, Action<PortaqorBuilder> register, Dictionary<string, string?>? settings = null, TimeProvider? time = null, int instances = 1,
        string? database = null, int sites = 1, Action<IServiceCollection>? services = null)
    {
        var world = new PageWorld();
        var main = await new FakeDataverse("main").StartAsync();
        world._owned.Add(main);
        List<ProductSite> all = [await world.SiteAsync("customers", main)];
        if (sites > 1) all.Add(await world.SiteAsync("partners", main));
        if (sites > 2)
        {
            var other = await new FakeDataverse("other").StartAsync();
            world._owned.Add(other);
            all.Add(await world.SiteAsync("shop", other));
        }

        var options = new ProductOptions
        {
            Sites = all,
            Database = database,
            Settings = settings ?? [],
            Services = added =>
            {
                added.AddSingleton<IAccessControl>(world.Access);
                added.AddSingleton<IRequestJournal>(world.Journal);
                added.AddSingleton<ILogSwitches>(world.Switches);
                if (time is not null) added.AddSingleton(time);
                services?.Invoke(added);
            },
        };
        world._instances.Add(await Product.StartAsync(postgres, register, options));
        while (world._instances.Count < instances) world._instances.Add(await world.First.StartAnotherAsync());
        return world;
    }

    public ProductSite Site(string name = "customers") => First.Sites.Single(site => site.Name == name);

    public HttpClient Client(Guid? contact, string site = "customers", Product? on = null) => (on ?? First).Client(contact, Site(site));

    /// <summary>Calls an operation as the browser client does, with a new key if there is none.</summary>
    public Task<PageAnswer> RunAsync(
        Guid? contact, string operation, object input, string? key = null, Action<HttpRequestMessage>? change = null, string site = "customers", Product? on = null,
        (string Name, byte[] Content)? file = null, CancellationToken? aborted = null) =>
        SendAsync(contact, $"operations/{operation}", input, key ?? NewKey(), change, site, on, file, aborted);

    public Task<PageAnswer> StartJobAsync(
        Guid? contact, string job, object input, string? key = null, Action<HttpRequestMessage>? change = null, Product? on = null, (string Name, byte[] Content)? file = null) =>
        SendAsync(contact, $"jobs/{job}", input, key ?? NewKey(), change, "customers", on, file, null);

    /// <summary>A contact's or visitor's key as the client makes it.</summary>
    public static string NewKey() => PageCall.NewKey();

    public async Task<T> QueryAsync<T>(string sql)
    {
        await using var source = NpgsqlDataSource.Create(First.Database);
        await using var command = source.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var instance in Enumerable.Reverse(_instances)) await instance.DisposeAsync();
        foreach (var owned in _owned) await owned.DisposeAsync();
    }

    private async Task<PageAnswer> SendAsync(
        Guid? contact, string path, object input, string key, Action<HttpRequestMessage>? change, string site, Product? on, (string Name, byte[] Content)? file,
        CancellationToken? aborted)
    {
        var portal = Site(site).Portal;
        return await new PageCall((on ?? First).Url, site, portal.Url, contact is { } id ? portal.Token(id) : null, path, input) { Key = key, File = file, Change = change }.SendAsync(aborted);
    }

    private async Task<ProductSite> SiteAsync(string name, FakeDataverse dataverse)
    {
        var portal = await new FakePortal(clientId: $"client-{name}", issuer: $"{name}.example.test").StartAsync();
        _owned.Add(portal);
        return new ProductSite(name, dataverse, dataverse.Site(name, DataModel.Standard), portal);
    }
}

/// <summary>An answer that was read completely.</summary>
internal sealed record PageAnswer(int Status, HttpResponseHeaders Headers, HttpContentHeaders ContentHeaders, byte[] Content)
{
    public string Text => Encoding.UTF8.GetString(Content);

    public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Content);

    public string? Code => Json.TryGetProperty("code", out var code) ? code.GetString() : null;

    public string Reference => Json.GetProperty("reference").GetString()!;

    /// <summary>Such as <c>409 in_progress</c>.</summary>
    public string Outcome => Status is 200 && Code is null ? "200" : $"{Status} {Code}";

    public int? RetryAfter => (int?)Headers.RetryAfter?.Delta?.TotalSeconds;

    public static async Task<PageAnswer> ReadAsync(HttpResponseMessage response)
    {
        using (response) return new((int)response.StatusCode, response.Headers, response.Content.Headers, await response.Content.ReadAsByteArrayAsync());
    }
}
