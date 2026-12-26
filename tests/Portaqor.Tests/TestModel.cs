using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;

namespace Portaqor.Tests;

/// <summary>Builds configuration and registrations without a host.</summary>
internal static class TestModel
{
    public const string WebsiteId = "10000000-0000-0000-0000-000000000001";

    /// <summary>The short configuration of contracts.md: one environment and one portal.</summary>
    public static Dictionary<string, string?> Short() => new()
    {
        ["ConnectionStrings:Portaqor"] = "Host=localhost",
        ["Portaqor:Dataverse:Url"] = "https://dataverse.example.com",
        ["Portaqor:Site:Name"] = "customers",
        ["Portaqor:Site:WebsiteId"] = WebsiteId,
        ["Portaqor:Site:PermissionModel"] = "Standard",
        ["Portaqor:Site:Issuer"] = "portal.example.com",
        ["Portaqor:Site:Origin"] = "https://portal.example.com",
        ["Portaqor:Site:ClientId"] = "pages",
        ["Portaqor:Site:PublicKeys"] = "portal.pem",
        ["Portaqor:Proxy:None"] = "true",
    };

    /// <summary>Two environments: <c>main</c> with <c>customers</c> and the Enhanced <c>partners</c>, <c>other</c> with <c>shop</c>.</summary>
    public static Dictionary<string, string?> Named()
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Portaqor"] = "Host=localhost",
            ["Portaqor:Environments:main:Url"] = "https://main.example.com",
            ["Portaqor:Environments:main:Primary"] = "true",
            ["Portaqor:Environments:other:Url"] = "https://other.example.com",
            ["Portaqor:Proxy:KnownNetworks:0"] = "10.0.0.0/8",
        };
        foreach (var (name, environment, model) in new[] { ("customers", "main", "Standard"), ("partners", "main", "Enhanced"), ("shop", "other", "Standard") })
        {
            var path = $"Portaqor:Sites:{name}";
            settings[$"{path}:Environment"] = environment;
            settings[$"{path}:WebsiteId"] = Guid.NewGuid().ToString("D");
            settings[$"{path}:PermissionModel"] = model;
            settings[$"{path}:Issuer"] = $"{name}.example.com";
            settings[$"{path}:Origin"] = $"https://{name}.example.com";
            settings[$"{path}:ClientId"] = "pages";
            settings[$"{path}:PublicKeys:0"] = $"{name}.pem";
        }

        return settings;
    }

    public static PortaqorModel Create(Action<PortaqorBuilder>? register = null, Dictionary<string, string?>? settings = null, params (string Key, string? Value)[] changes)
    {
        settings ??= Short();
        foreach (var (key, value) in changes)
        {
            if (value is null) settings.Remove(key);
            else settings[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        var builder = new PortaqorBuilder(services);
        builder.DataverseToken((_, _) => Task.FromResult(new DataverseToken("token", DateTimeOffset.MaxValue)));
        register?.Invoke(builder);
        return new PortaqorModel(configuration, builder, services.BuildServiceProvider());
    }

    public static Registrations Valid(Action<PortaqorBuilder> register, Dictionary<string, string?>? settings = null, params (string Key, string? Value)[] changes) =>
        Create(register, settings, changes).Require().Registrations;

    /// <summary>The problems, which must be exactly one.</summary>
    public static string OneProblem(Action<PortaqorBuilder>? register = null, Dictionary<string, string?>? settings = null, params (string Key, string? Value)[] changes) =>
        Assert.Single(Create(register, settings, changes).Problems);
}
