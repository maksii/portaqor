using Microsoft.Extensions.Configuration;
using Portaqor.Configuration;
using Portaqor.TestKit;

namespace Portaqor.Tests;

public sealed class SettingsTests
{
    [Fact]
    public void The_short_configuration_is_enough()
    {
        var model = TestModel.Create();

        Assert.Empty(model.Problems);
        var site = Assert.Single(model.Sites.Sites);
        Assert.Equal(("customers", "main", PermissionModel.Standard), (site.Name, site.Environment.Name, site.Model));
        Assert.True(site.Environment.Primary);
        Assert.Equal("https://dataverse.example.com/", site.Environment.Url.AbsoluteUri);
        Assert.Same(site, model.Sites.Find("customers"));
        Assert.Null(model.Sites.Find("Customers"));
    }

    [Fact]
    public void Child_permission_role_checks_can_be_tightened_per_site()
    {
        const string key = "Portaqor:Site:RequireChildPermissionRoles";
        var shortForm = TestModel.Create(changes: (key, "true"));
        Assert.Empty(shortForm.Problems);
        Assert.True(Assert.Single(shortForm.Settings.Sites).RequireChildPermissionRoles);
        Assert.StartsWith(key, TestModel.OneProblem(changes: (key, "sometimes")), StringComparison.Ordinal);

        var model = TestModel.Create(settings: TestModel.Named(), changes:
        [
            ("Portaqor:Sites:partners:RequireChildPermissionRoles", "true"),
            ("Portaqor:Sites:shop:RequireChildPermissionRoles", "false"),
        ]);
        Assert.Empty(model.Problems);
        Assert.False(model.Sites.Find("customers")!.Settings.RequireChildPermissionRoles);
        Assert.True(model.Sites.Find("partners")!.Settings.RequireChildPermissionRoles);
        Assert.False(model.Sites.Find("shop")!.Settings.RequireChildPermissionRoles);
    }

    [Fact]
    public void Defaults_are_the_documented_ones()
    {
        var settings = TestModel.Create().Settings;

        Assert.Equal(20, settings.Workers.UnfinishedPerContact);
        Assert.Equal(2, settings.Workers.RunningPerContact);
        Assert.Equal(1, settings.Workers.RunningPublicPerSite);
        Assert.Equal(TimeSpan.FromMilliseconds(500), settings.Limits.FailedPublicCall);
        Assert.Equal((10, 20), (settings.Limits.PublicDataversePercent, settings.Limits.PublicCapacityPercent));
        Assert.Equal(TimeSpan.FromDays(180), settings.Retention.Audit);
        Assert.Equal(TimeSpan.FromDays(30), settings.Retention.Jobs);
        Assert.Equal(TimeSpan.FromHours(24), settings.Retention.RequestKeys);
        Assert.Equal(TimeSpan.FromMinutes(10), settings.Retention.StreamEvents);
        Assert.Equal(TimeSpan.FromDays(1), settings.Retention.Notifications);
        Assert.Equal(TimeSpan.FromHours(24), settings.Retention.TemporaryFiles);
        Assert.Equal((25, 10, 5000), (settings.Files.MaxMb, settings.Live.StreamsPerContact, settings.Live.StreamsPerInstance));
        Assert.Equal(TimeSpan.FromSeconds(200), settings.Live.StreamDuration);
        Assert.Equal(TimeSpan.FromSeconds(60), settings.MaxDecisionAge);
        Assert.Equal(TimeSpan.FromHours(1), settings.MaxRecordAge);
        Assert.Null(settings.Live.MaxDecisionAge);
        Assert.Equal(TimeSpan.FromSeconds(28), settings.Live.RecheckEvery);
        Assert.False(settings.Paused);
    }

    [Theory]
    [InlineData("Decisions:MaxRecordAge", "00:00:00", "01:00:01")]
    [InlineData("Live:MaxDecisionAge", "00:30:00", "01:00:01")]
    [InlineData("Live:RecheckEvery", "00:00:01", "00:00:00")]
    [InlineData("Live:RecheckEvery", "00:00:28", "00:00:29")]
    public void Record_and_live_limits_are_bounded(string name, string good, string bad)
    {
        var key = $"Portaqor:{name}";
        Assert.Empty(TestModel.Create(changes: [(key, good)]).Problems);
        Assert.Contains(TestModel.Create(changes: [(key, bad)]).Problems, problem => problem.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public void Notification_retention_is_independent_of_stream_replay()
    {
        const string key = "Portaqor:Retention:Notifications";
        var settings = TestModel.Create(changes: [(key, "3.00:00:00")]).Settings;
        Assert.Equal(TimeSpan.FromDays(3), settings.Retention.Notifications);
        Assert.Equal(TimeSpan.FromMinutes(10), settings.Retention.StreamEvents);
        Assert.Contains(TestModel.Create(changes: [(key, "00:00:00")]).Problems, problem => problem.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_mistake_is_listed_at_once_with_its_full_key()
    {
        var problems = TestModel.Create(settings: [], changes:
        [
            ("Portaqor:Dataverse:Url", "http://dataverse.example.com"),
            ("Portaqor:Site:Name", "Customers"),
            ("Portaqor:Site:WebsiteId", "{10000000-0000-0000-0000-000000000001}"),
            ("Portaqor:Site:PermissionModel", "Classic"),
            ("Portaqor:Site:Issuer", "https://portal.example.com"),
            ("Portaqor:Site:Origin", "https://portal.example.com/"),
            ("Portaqor:Site:ClientId", "a b"),
            ("Portaqor:Limits:BodyKb", "-1"),
            ("Portaqor:Limits:Duration", "30"),
            ("Portaqor:Limit:BodyKb", "1"),
            ("Portaqor:Proxy:KnownNetworks:0", "10.0.0.1/8"),
        ]).Problems;

        Assert.Equal(
            [
                "ConnectionStrings:Portaqor", "Portaqor:Dataverse:Url", "Portaqor:Limit", "Portaqor:Limits:BodyKb", "Portaqor:Limits:Duration",
                "Portaqor:Proxy:KnownNetworks", "Portaqor:Site:ClientId", "Portaqor:Site:Issuer", "Portaqor:Site:Name", "Portaqor:Site:Origin",
                "Portaqor:Site:PermissionModel", "Portaqor:Site:PublicKeys", "Portaqor:Site:WebsiteId",
            ],
            problems.Select(problem => problem.Split(' ')[0]).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("Enhance")]
    public void A_portal_without_a_known_permission_model_stops_startup(string? model) =>
        Assert.StartsWith("Portaqor:Site:PermissionModel ", TestModel.OneProblem(changes: ("Portaqor:Site:PermissionModel", model)), StringComparison.Ordinal);

    [Theory]
    [InlineData("Standard", null, ActAs.Application)]
    [InlineData("Enhanced", null, ActAs.Application)]
    [InlineData("Enhanced", "application", ActAs.Application)]
    [InlineData("Enhanced", "PortalUser", ActAs.PortalUser)]
    internal void A_site_acts_as_the_application_unless_it_says_otherwise(string model, string? actAs, ActAs expected)
    {
        var built = TestModel.Create(changes: [("Portaqor:Site:PermissionModel", model), ("Portaqor:Site:ActAs", actAs)]);

        Assert.Empty(built.Problems);
        Assert.Equal(expected, Assert.Single(built.Sites.Sites).ActAs);
    }

    [Theory]
    [InlineData("Standard", "PortalUser", "only with PermissionModel Enhanced")]
    [InlineData("Enhanced", "Contact", "Application")]
    public void A_site_that_cannot_act_as_the_contact_stops_startup(string model, string actAs, string says)
    {
        var problem = TestModel.OneProblem(changes: [("Portaqor:Site:PermissionModel", model), ("Portaqor:Site:ActAs", actAs)]);

        Assert.StartsWith("Portaqor:Site:ActAs ", problem, StringComparison.Ordinal);
        Assert.Contains(says, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_key_is_found_at_every_level()
    {
        Assert.Equal("Portaqor:Site:Issuers is not a known setting.", TestModel.OneProblem(changes: ("Portaqor:Site:Issuers", "x")));
        Assert.Equal("Portaqor:Files:Max is not a known setting.", TestModel.OneProblem(changes: ("Portaqor:Files:Max", "x")));
    }

    [Fact]
    public void A_public_key_is_a_file_or_a_file_with_its_end_date()
    {
        var keys = TestModel.Create(null, null, ("Portaqor:Site:PublicKeys", null), ("Portaqor:Site:PublicKeys:0", "a.pem"),
            ("Portaqor:Site:PublicKeys:1:File", "b.pem"), ("Portaqor:Site:PublicKeys:1:ExpiresOn", "2027-05-01")).Require().Sites.Sites[0].Settings.PublicKeys;

        Assert.Equal([("a.pem", null), ("b.pem", new DateOnly(2027, 5, 1))], keys.Select(key => (key.File, key.ExpiresOn)));
        var problems = TestModel.Create(null, null, ("Portaqor:Site:PublicKeys:0:Fil", "a.pem")).Problems;
        Assert.Contains("Portaqor:Site:PublicKeys:0:File is required.", problems);
        Assert.Contains("Portaqor:Site:PublicKeys:0:Fil is not a known setting.", problems);
    }

    [Fact]
    public void The_named_form_needs_one_primary_environment()
    {
        Assert.Empty(TestModel.Create(settings: TestModel.Named()).Problems);
        Assert.Contains("Primary", TestModel.OneProblem(null, TestModel.Named(), ("Portaqor:Environments:main:Primary", null)), StringComparison.Ordinal);
        Assert.Contains("Primary", TestModel.OneProblem(null, TestModel.Named(), ("Portaqor:Environments:other:Primary", "true")), StringComparison.Ordinal);
    }

    /// <summary>On the same Dataverse and on another one. Letter case makes no difference in a host name.</summary>
    [Theory]
    [InlineData("partners", "customers.example.com")]
    [InlineData("partners", "CUSTOMERS.example.com")]
    [InlineData("shop", "customers.example.com")]
    [InlineData("shop", "CUSTOMERS.example.com")]
    public void Two_portals_with_one_issuer_stop_startup(string site, string issuer)
    {
        var problem = TestModel.OneProblem(null, TestModel.Named(), ($"Portaqor:Sites:{site}:Issuer", issuer));

        Assert.Contains($"Portaqor:Sites:customers:Issuer and Portaqor:Sites:{site}:Issuer", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Single_and_named_form_cannot_be_mixed()
    {
        var problems = TestModel.Create(null, TestModel.Named(), ("Portaqor:Dataverse:Url", "https://third.example.com")).Problems;

        Assert.Contains(problems, problem => problem.Contains("cannot be used together", StringComparison.Ordinal));
    }

    [Fact]
    public void Origins_are_compared_after_normalization_and_never_by_suffix()
    {
        var site = TestModel.Create(changes: ("Portaqor:Site:Origin", "https://Portal.example.com:443")).Require().Sites.Sites[0];

        Assert.True(site.HasOrigin("https://portal.example.com"));
        Assert.True(site.HasOrigin("https://PORTAL.example.com:443"));
        foreach (var other in new[]
        {
            "null", "", "http://portal.example.com", "https://portal.example.com:444", "https://portal.example.com.evil.test", "https://portal.example.com/",
            "https://evil.test/https://portal.example.com", "https://a@portal.example.com/x", "https://portal.example.com?x",
        })
        {
            Assert.False(site.HasOrigin(other), other);
        }
    }

    [Fact]
    public void Neither_configured_origins_nor_origin_headers_can_contain_another_url_component()
    {
        var site = Assert.Single(TestModel.Create().Require().Sites.Sites);
        foreach (var origin in new[]
        {
            "https://other@portal.example.com", "https://portal.example.com#other", "https://portal.example.com/.",
            "https://portal.example.com/other/..", "https://portal.example.com:", "https://portal.example.com ",
        })
        {
            Assert.False(site.HasOrigin(origin), origin);
            Assert.Contains("Portaqor:Site:Origin", TestModel.OneProblem(changes: ("Portaqor:Site:Origin", origin)), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_plain_key_of_a_caller_is_refused_and_never_repeated()
    {
        var problems = TestModel.Create(
            p => p.Caller("erp", CallerSignIn.ApiKey("x-key")).Event<Body>("changed").EventId(body => body.Id).Handle((_, _, _) => Task.CompletedTask),
            changes: ("Portaqor:Callers:erp:KeyHashes", "the-secret-key-itself")).Problems;

        var problem = Assert.Single(problems);
        Assert.StartsWith("Portaqor:Callers:erp:KeyHashes ", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("the-secret-key-itself", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_replaced_secret_is_read_without_a_restart()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("a:0", "old"), new("a:1", "new")]).Build();
        var secret = new Secret(configuration, "a");
        Assert.Equal(["old", "new"], secret.Values);

        Assert.Same(secret.Values, secret.Values);

        configuration["a:0"] = "";
        configuration.Reload();

        Assert.Equal(["new"], secret.Values);
        Assert.Equal("secret a", secret.ToString());
    }

    [Fact]
    public void Plain_http_is_possible_only_for_this_machine_or_a_named_network()
    {
        static void Register(PortaqorBuilder p) => p.Service("erp", ServiceSignIn.None());

        Assert.Contains("must use https", TestModel.OneProblem(Register, null, ("Portaqor:Services:erp:Url", "http://erp.example.com")), StringComparison.Ordinal);
        var service = TestModel.Create(Register, null, ("Portaqor:Services:erp:Url", "http://erp.example.com/api"), ("Portaqor:Services:erp:AllowedNetworks:0", "10.20.0.0/16")).Require();
        Assert.Equal("http://erp.example.com/api/", service.Settings.Services["erp"].Url.AbsoluteUri);
    }

    internal sealed record Body(string Id);
}
