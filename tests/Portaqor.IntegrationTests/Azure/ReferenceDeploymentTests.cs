using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.TestKit;
using Sample.Hosting;

namespace Portaqor.IntegrationTests.Azure;

/// <summary>
/// The settings that the Azure templates of <c>deploy/azure</c> give to the service, together with the example parameter file, read by the product and by
/// the sample host. A wrong name is an unknown setting for the product, and an identity that nobody asks for in the sample.
/// </summary>
public sealed class ReferenceDeploymentTests
{
    private static readonly string Folder = Repository.PathOf("deploy", "azure");
    private static readonly string Template = File.ReadAllText(Path.Combine(Folder, "app.bicep"));
    private static readonly string Example = File.ReadAllText(Path.Combine(Folder, "example.bicepparam"));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void The_product_knows_every_setting_of_the_templates()
    {
        var settings = Deployed();

        var problems = new List<string>();
        SettingsLoader.Load(Configuration(settings), problems);
        Assert.Empty(problems);

        // The same check finds a name that is wrong by one letter.
        settings["Portaqor__Site__Origins"] = "https://contoso.example";
        SettingsLoader.Load(Configuration(settings), problems);
        Assert.Contains("Portaqor:Site:Origins is not a known setting.", problems);
    }

    [Fact]
    public void Every_file_of_a_setting_is_mounted_and_every_secret_has_a_name_the_platform_takes()
    {
        var files = Block("keyFiles");
        var named = Deployed().Values.Where(value => value.StartsWith("/keys/", StringComparison.Ordinal)).Select(value => value["/keys/".Length..]).ToList();
        Assert.NotEmpty(named);
        Assert.Equal(named.Order(StringComparer.Ordinal), files.Keys.Order(StringComparer.Ordinal));

        // Secrets of a container app take small letters, digits and hyphens; the templates use the names of the vault for them.
        var secrets = files.Values.Concat(Block("settingsFromVault").Values)
            .Concat(Matches(Template, "'(db-[a-z-]+)'").Select(match => match.Groups[1].Value)).ToList();
        Assert.All(secrets, secret => Assert.Matches("^[a-z][a-z0-9-]{0,62}$", secret));

        // What the app and the job read from the vault is made by infrastructure.bicep or is in the parameter file.
        var made = Matches(File.ReadAllText(Path.Combine(Folder, "infrastructure.bicep")), "name: '(db-[a-z-]+)'").Select(match => match.Groups[1].Value).ToList();
        Assert.All(secrets.Where(secret => secret.StartsWith("db-", StringComparison.Ordinal)), secret => Assert.Contains(secret, made));
    }

    [Fact]
    public async Task The_sample_host_signs_in_with_the_identity_that_the_template_names()
    {
        var asked = new List<string?>();
        await using var identity = await IdentityEndpointAsync(asked);
        var settings = Deployed();
        settings["Sample__SignIn__IdentityEndpoint"] = identity.Urls.First();
        var signIn = new DataverseSignIn(Configuration(settings).GetSection("Sample:SignIn"));

        foreach (var purpose in new[] { DataversePurpose.Pages, DataversePurpose.Jobs })
        {
            var request = new DataverseTokenRequest("main", new Uri("https://contoso.crm4.dynamics.com/"), purpose);
            Assert.NotEmpty((await signIn.TokenAsync(request, Token)).Value);
        }

        Assert.Equal(["pages-client", "jobs-client"], asked.Distinct());
    }

    [Fact]
    public void The_sample_host_reads_the_certificate_of_the_data_protection_keys()
    {
        var settings = Configuration(Deployed()).GetSection("Sample:DataProtection");

        // The file of the example is not on this machine: an error shows that the name is read.
        Assert.ThrowsAny<Exception>(() => new ServiceCollection().ProtectKeys(settings));
    }

    [Fact]
    public void A_live_stream_ends_before_the_ingress_would_cut_it()
    {
        var settings = SettingsLoader.Load(Configuration(Deployed()), []);

        // The ingress of Azure Container Apps ends every request after 240 seconds.
        Assert.InRange(settings.Live.StreamDuration, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(239));
    }

    /// <summary>The environment of the app: what the template always sets, and what the example parameter file adds.</summary>
    private static Dictionary<string, string> Deployed()
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in Matches(Template, @"name: '((?:Portaqor|Sample|ConnectionStrings)__[^']*)', (?:value: ('[^']*'|[^ ,}]+)|secretRef: '([^']*)')"))
        {
            var name = match.Groups[1].Value.Replace("${i}", "0", StringComparison.Ordinal);
            settings[name] = match.Groups[2].Value switch
            {
                ['\'', .. var literal, '\''] => literal,
                var expression => Runtime(expression, match.Groups[3].Value),
            };
        }

        foreach (var (name, value) in Block("settings")) settings.Add(name, value);
        foreach (var (name, _) in Block("settingsFromVault")) settings.Add(name, FromVault(name));
        return settings;

        // Values that the template takes from resources, parameters and the vault.
        static string Runtime(string expression, string secret) => (expression, secret) switch
        {
            ("pagesIdentity.properties.clientId", _) => "pages-client",
            ("jobsIdentity.properties.clientId", _) => "jobs-client",
            ("proxyNetworks[i]", _) => "100.100.0.0/16",
            ("string(streamsPerInstance)", _) => "3000",
            (_, "db-service-connection" or "db-owner-connection") => "Host=database;Database=portaqor;Username=portaqor_service;Password=invented",
            _ => throw new InvalidOperationException($"The test does not know the value of '{expression}{secret}'."),
        };

        static string FromVault(string name) => name.Contains("__KeyHashes__", StringComparison.Ordinal)
            ? $"sha256:{new string('a', 64)}"
            : throw new InvalidOperationException($"The test does not know a value for {name}.");
    }

    private static IConfigurationRoot Configuration(Dictionary<string, string> settings)
    {
        // As the environment variables of a container are read, together with the appsettings.json of the image.
        var variables = settings.Select(setting => KeyValuePair.Create(setting.Key.Replace("__", ":", StringComparison.Ordinal), (string?)setting.Value));
        return new ConfigurationBuilder()
            .AddJsonFile(Repository.PathOf("samples", "Sample.Host", "appsettings.json"), optional: false, reloadOnChange: false)
            .AddInMemoryCollection(variables)
            .Build();
    }

    /// <summary>The entries of one object parameter of the example file.</summary>
    private static Dictionary<string, string> Block(string parameter)
    {
        var block = Regex.Match(Example, $@"^param {parameter} = \{{(.*?)^\}}", RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(block.Success, $"example.bicepparam has no object {parameter}.");
        var entries = Matches(block.Groups[1].Value, @"^\s+'?([\w.-]+)'?: '([^']*)'").ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value);
        Assert.NotEmpty(entries);
        return entries;
    }

    private static MatchCollection Matches(string text, string pattern) => Regex.Matches(text.ReplaceLineEndings("\n"), pattern, RegexOptions.Multiline);

    /// <summary>The identity endpoint of a virtual machine, which records the identity that each request asks for.</summary>
    private static async Task<WebApplication> IdentityEndpointAsync(List<string?> asked)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseSetting("urls", "http://127.0.0.1:0");
        var app = builder.Build();
        app.MapGet("/metadata/identity/oauth2/token", (HttpRequest request) =>
        {
            asked.Add(request.Query["client_id"]);
            return Results.Json(new Dictionary<string, object>
            {
                ["access_token"] = "invented-token",
                ["expires_on"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["resource"] = request.Query["resource"].ToString(),
                ["token_type"] = "Bearer",
            });
        });
        await app.StartAsync(Token);
        return app;
    }
}
