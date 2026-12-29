using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.Tests;

public sealed class HostingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, HttpStatusCode.ServiceUnavailable)]
    [InlineData(false, HttpStatusCode.OK)]
    public async Task A_host_can_wait_for_every_environment_after_its_own_grace_period(bool requireAll, HttpStatusCode expected)
    {
        var settings = TestModel.Named();
        settings["Portaqor:Startup:GracePeriod"] = "00:00:15";
        settings["Portaqor:Startup:RequireAllEnvironments"] = requireAll.ToString();
        var time = new FakeTimeProvider();
        await using var app = Create([], services =>
        {
            services.AddSingleton<TimeProvider>(time);
            services.AddSingleton<IEnvironmentCheck>(new EnvironmentCheck(30, (report, environment, _) =>
            {
                if (environment.Name == "other") report.Waiting("Dataverse does not answer.");
                return Task.CompletedTask;
            }));
        }, settings);
        await app.StartAsync(Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(app, "/health/ready"));
        time.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/started"));
        Assert.Equal(expected, await GetAsync(app, "/health/ready"));
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(expected, await GetAsync(app, "/health/ready"));
    }

    [Fact]
    public async Task The_host_is_alive_and_ready_after_its_checks()
    {
        await using var app = Create(new Check(_ => { }));
        await app.StartAsync(Token);

        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/live"));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/ready"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Before_taking_calls_an_instance_with_end_work_must_announce_its_job_types(bool notify)
    {
        await using var app = Create([], _ => { }, register: p =>
        {
            var job = p.Job<None, None>("report").WithoutRecord("Report for one contact.").Allow(Rule.SignedIn());
            if (notify) job.NotifyStarter();
            else job.OnEnded((_, _, _) => Task.CompletedTask);
            job.Handle((_, _, _) => Task.FromResult(None.Value));
        });
        await app.StartAsync(Token);

        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/started"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(app, "/health/ready"));
        app.Services.GetRequiredService<Instance>().SetAnnounced();
        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/ready"));
    }

    [Fact]
    public async Task A_check_that_waits_is_repeated_and_blocks_only_what_it_names()
    {
        var works = false;
        var later = 0;
        await using var app = Create([], services =>
        {
            services.AddSingleton<IEnvironmentCheck>(new EnvironmentCheck(30, (report, environment, _) =>
            {
                if (environment.Name == "other" && !Volatile.Read(ref works)) report.Waiting("Dataverse does not answer.");
                return Task.CompletedTask;
            }));
            services.AddSingleton<IEnvironmentCheck>(new EnvironmentCheck(40, (_, _, _) =>
            {
                Interlocked.Increment(ref later);
                return Task.CompletedTask;
            }));
        }, TestModel.Named());
        await app.StartAsync(Token);
        var (state, notices) = (app.Services.GetRequiredService<StartupState>(), app.Services.GetRequiredService<Notices>());
        var sites = app.Services.GetRequiredService<SiteRegistry>();

        Assert.True(state.IsReady);
        Assert.Equal((true, false), (state.IsChecked(sites.FindEnvironment("main")!), state.IsChecked(sites.FindEnvironment("other")!)));
        // The later check of the silent environment waits as well.
        Assert.Equal(1, later);
        Assert.Equal(("startup/other: EnvironmentCheck", "Dataverse does not answer."), Assert.Single(notices.Current));

        Volatile.Write(ref works, true);
        await WaitAsync(() => state.IsChecked(sites.FindEnvironment("other")!));
        Assert.Equal(2, later);
        Assert.Empty(notices.Current);
    }

    [Fact]
    public async Task An_environment_that_never_answers_does_not_stop_the_others()
    {
        var time = new FakeTimeProvider();
        await using var app = Create([], services =>
        {
            services.AddSingleton<TimeProvider>(time);
            // It ignores its token, like a library that hangs.
            services.AddSingleton<IEnvironmentCheck>(new EnvironmentCheck(30, (_, environment, _) => environment.Name == "other" ? new TaskCompletionSource().Task : Task.CompletedTask));
        }, TestModel.Named());

        var starting = app.StartAsync(Token);
        Assert.False(starting.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(30));
        await starting;

        var (state, sites) = (app.Services.GetRequiredService<StartupState>(), app.Services.GetRequiredService<SiteRegistry>());
        Assert.Equal((true, false), (state.IsChecked(sites.FindEnvironment("main")!), state.IsChecked(sites.FindEnvironment("other")!)));

        // It takes no calls from a balancer while the check may still succeed, and takes them in the end, for the environment that answers.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(app, "/health/ready"));
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(app, "/health/ready"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(app, "/health/started"));
        // It is named from the beginning, but a start that is still going on is no outage.
        Assert.Equal((HttpStatusCode.OK, """{"checks.other":"waiting"}"""), await DependenciesAsync(app));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/ready"));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/started"));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, """{"checks.other":"waiting"}"""), await DependenciesAsync(app));
    }

    [Fact]
    public async Task An_instance_without_a_checked_environment_is_never_ready_and_says_so()
    {
        var (time, logs, works) = (new FakeTimeProvider(), new Lines(), false);
        await using var app = Create([], services =>
        {
            services.AddSingleton<TimeProvider>(time);
            services.AddLogging(logging => logging.AddProvider(logs));
            services.AddSingleton<IDependencyHealth>(new Dependency("dataverse", () => true));
            services.AddSingleton<IEnvironmentCheck>(new EnvironmentCheck(30, (report, _, _) =>
            {
                if (!Volatile.Read(ref works)) report.Waiting("The check did not end in time.");
                return Task.CompletedTask;
            }));
        });
        await app.StartAsync(Token);
        Assert.Equal((HttpStatusCode.OK, """{"checks":"waiting","dataverse":"available"}"""), await DependenciesAsync(app));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(app, "/health/started"));
        for (var i = 0; i < 40; i++)
        {
            time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(5, Token);
        }

        // Every call would get 503, so an instance that took calls would only take the place of one that serves.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(app, "/health/ready"));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, """{"checks":"waiting","dataverse":"available"}"""), await DependenciesAsync(app));
        // A container and the proxy that waits for it do not depend on Dataverse, so pages hear that they should try again.
        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/started"));
        // The notice is logged once, and each further round leaves its own line.
        var rounds = logs.All.Where(line => line.StartsWith("Startup checks are still open", StringComparison.Ordinal)).ToList();
        Assert.True(rounds.Count >= 3, $"{rounds.Count} rounds");
        Assert.All(rounds, round => Assert.Contains("The check did not end in time.", round, StringComparison.Ordinal));

        Volatile.Write(ref works, true);
        await WaitAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(5));
            return app.Services.GetRequiredService<StartupState>().IsAllChecked;
        });
        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/ready"));
        Assert.Equal((HttpStatusCode.OK, """{"dataverse":"available"}"""), await DependenciesAsync(app));
    }

    private static async Task<(HttpStatusCode, string)> DependenciesAsync(WebApplication app)
    {
        using var response = await app.GetTestClient().GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task An_instance_is_ready_as_soon_as_every_environment_is_checked()
    {
        var works = false;
        await using var app = Create([], services => services.AddSingleton<IEnvironmentCheck>(new EnvironmentCheck(30, (report, environment, _) =>
        {
            if (environment.Name == "other" && !Volatile.Read(ref works)) report.Waiting("Dataverse does not answer.");
            return Task.CompletedTask;
        })), TestModel.Named());
        await app.StartAsync(Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(app, "/health/ready"));

        Volatile.Write(ref works, true);
        // The check is repeated every 5 seconds, long before the wait of 90 seconds is over.
        await WaitAsync(() => app.Services.GetRequiredService<StartupState>().IsAllChecked);
        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/ready"));
    }

    [Fact]
    public async Task Background_work_can_wait_until_the_checks_have_succeeded()
    {
        var state = new StartupState();
        var waiting = state.WaitUntilReadyAsync(Token);
        Assert.False(waiting.IsCompleted);

        state.Complete([]);

        await waiting;
    }

    [Fact]
    public void A_notice_disappears_when_it_is_repaired()
    {
        var notices = new Notices(Microsoft.Extensions.Logging.Abstractions.NullLogger<Notices>.Instance);
        notices.Set("permissions/b", ["one", "two"], null);
        notices.Set("keys/a", ["three"], null);
        notices.Set("permissions/b", ["two"], null);

        Assert.Equal([("keys/a", "three"), ("permissions/b", "two")], notices.Current);

        notices.Set("permissions/b", [], null);
        Assert.Equal([("keys/a", "three")], notices.Current);
    }

    [Fact]
    public async Task The_host_gives_running_work_half_a_minute_to_stop()
    {
        await using var app = Create();

        Assert.Equal(TimeSpan.FromSeconds(30), app.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
    }

    [Fact]
    public async Task A_check_that_waits_for_the_database_makes_the_service_not_ready()
    {
        await using var app = Create(new Check(report => report.Waiting("PostgreSQL does not answer.")));
        await app.StartAsync(Token);

        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/live"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(app, "/health/ready"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(app, "/health/started"));
    }

    [Fact]
    public async Task Errors_of_all_checks_stop_the_start_together()
    {
        await using var app = Create(new Check(report => report.Error("first")), new Check(_ => throw new InvalidOperationException("second")));

        var exception = await Assert.ThrowsAsync<PortaqorStartupException>(() => app.StartAsync(Token));

        Assert.Equal(2, exception.Problems.Count);
    }

    [Fact]
    public async Task Mistakes_in_the_configuration_stop_every_command_with_all_of_them()
    {
        var builder = Builder();
        builder.Configuration["Portaqor:Site:ClientId"] = "a b";
        builder.Configuration["Portaqor:Sit"] = "x";
        builder.AddPortaqor(p => p.DataverseToken((_, _) => throw new InvalidOperationException()));
        await using var app = builder.Build();
        app.MapPortaqor();

        Assert.Equal(1, await app.RunPortaqorAsync([]));
        var exception = await Assert.ThrowsAsync<PortaqorStartupException>(() => app.StartAsync(Token));
        Assert.Equal(2, exception.Problems.Count);
    }

    [Fact]
    public async Task The_dependency_check_shows_states_and_nothing_else()
    {
        await using var app = Create([new Check(_ => { })], services =>
        {
            services.AddSingleton<IDependencyHealth>(new Dependency("postgresql", () => true));
            services.AddSingleton<IDependencyHealth>(new Dependency("dataverse", () => true));
            services.AddSingleton<IDependencyHealth>(new Dependency("dataverse", () => throw new InvalidOperationException("host main.example.com")));
        });
        await app.StartAsync(Token);

        using var response = await app.GetTestClient().GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("""{"dataverse":"unavailable","postgresql":"available"}""", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public void Adding_portaqor_twice_is_refused()
    {
        var builder = Builder().AddPortaqor(_ => { });

        Assert.Throws<InvalidOperationException>(() => builder.AddPortaqor(_ => { }));
    }

    [Fact]
    public void The_staff_page_needs_its_settings()
    {
        var builder = Builder().AddPortaqor(p =>
        {
            p.DataverseToken((_, _) => throw new InvalidOperationException());
            Portaqor.Admin.AdminExtensions.AddAdmin(p);
        });
        using var app = builder.Build() as IDisposable;

        Assert.StartsWith("Portaqor:Admin is required", Assert.Single(((WebApplication)app!).Services.GetRequiredService<PortaqorModel>().Problems), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new string[0], null)]
    [InlineData(new[] { "--urls", "http://localhost:1" }, null)]
    [InlineData(new[] { "serve" }, null)]
    [InlineData(new[] { "work", "list" }, "work")]
    [InlineData(new[] { "--urls", "http://localhost:1", "check" }, "check")]
    [InlineData(new[] { "--Portaqor:Proxy:None=true", "upgrade", "--service-role", "app" }, "upgrade")]
    [InlineData(new[] { "/urls", "http://localhost:1", "check" }, "check")]
    [InlineData(new[] { "--urls", "http://localhost:1", "serve" }, null)]
    [InlineData(new[] { "--urls=http://localhost:1" }, null)]
    public void The_first_argument_after_the_settings_is_the_command(string[] arguments, string? name) => Assert.Equal(name, CommandLine.Parse(arguments)?.Name);

    [Theory]
    [InlineData("contact", "export", "0c000000-0000-4000-8000-000000000001")]
    [InlineData("contact", "erase", "0c000000-0000-4000-8000-000000000001")]
    [InlineData("log", "detail", "operation", "greet")]
    public async Task Naming_the_Dataverse_environment_does_not_change_the_environment_of_the_host(params string[] command)
    {
        var usual = WebApplication.CreateBuilder(Array.Empty<string>()).Environment.EnvironmentName;
        string[] arguments = [.. command, CommandArguments.Environment, "main"];
        Assert.Equal(usual, WebApplication.CreateBuilder(arguments).Environment.EnvironmentName);
        Assert.Null(CommandLine.Refusal(CommandLine.Parse(arguments)!.Value.Arguments));

        // The old name: the host takes it as its own environment, so the command must not run.
        foreach (var old in new string[][] { ["--environment", "main"], ["--environment=main"], ["/environment", "main"] })
        {
            Assert.Equal("main", WebApplication.CreateBuilder([.. command, .. old]).Environment.EnvironmentName);
            // Also with settings that are incomplete, as those of a wrong environment can be.
            var builder = Builder([]).AddPortaqor(p => p.DataverseToken((_, _) => throw new InvalidOperationException()));
            await using var app = builder.Build();

            Assert.Equal(CommandLine.UsageError, await app.RunPortaqorAsync([.. command, .. old]));
        }
    }

    [Fact]
    public async Task No_option_of_a_command_is_a_setting_of_the_host()
    {
        var read = new[] { typeof(HostDefaults), typeof(Microsoft.AspNetCore.Hosting.WebHostDefaults) }
            .SelectMany(type => type.GetFields())
            .Select(field => (string)field.GetValue(null)!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("environment", read);
        Assert.Contains("urls", read);
        await using var app = Create();

        var options = app.Services.GetServices<IPortaqorCommand>()
            .SelectMany(command => command.Usage)
            .SelectMany(line => System.Text.RegularExpressions.Regex.Matches(line, "(?<=--)[a-z][a-z-]*").Select(match => match.Value))
            .ToHashSet();

        Assert.Superset(new HashSet<string> { "dataverse-environment", "hours", "service-role", "site", "type", "before" }, options);
        Assert.DoesNotContain(options, read.Contains);
    }

    [Fact]
    public async Task Commands_report_wrong_use()
    {
        IPortaqorCommand[] commands = [new Command("work", _ => throw new CommandUsageException("Name a site.")), new Command("log", _ => 0)];
        using var output = new StringWriter();
        using var errors = new StringWriter();

        Assert.Equal(CommandLine.UsageError, await CommandLine.RunAsync(commands, "wrok", [], output, errors, Token));
        Assert.Equal(CommandLine.UsageError, await CommandLine.RunAsync(commands, "work", [], output, errors, Token));
        Assert.Equal(0, await CommandLine.RunAsync(commands, "log", [], output, errors, Token));
        Assert.Contains("'wrok' is not a command.", errors.ToString(), StringComparison.Ordinal);
        Assert.Contains("Name a site.", errors.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Whatever ends a command early, it says why and exits with the status 1, which the contract names for an error.</summary>
    [Fact]
    public async Task A_command_that_fails_says_why_and_exits_with_1()
    {
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        (Exception Failure, string Said, CancellationToken Token)[] cases =
        [
            (new CommitUnknownException(new IOException()), "it is not known whether it was done", Token),
            (new NpgsqlException("Exception while reading from stream", new IOException()), "The connection to PostgreSQL is lost.", Token),
            (new InvalidOperationException("ConnectionStrings:Portaqor is not a connection string for PostgreSQL."), "ConnectionStrings:Portaqor is not", Token),
            (new IOException("No space left on device"), "No space left on device", Token),
            (new OperationCanceledException(stopped.Token), "was stopped", stopped.Token),
        ];
        foreach (var (failure, said, token) in cases)
        {
            using var output = new StringWriter();
            using var errors = new StringWriter();
            Assert.Equal(1, await CommandLine.RunAsync([new Command("work", _ => throw failure)], "work", [], output, errors, token));
            Assert.Contains(said, errors.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Check_reports_and_does_not_serve()
    {
        await using var app = Create(new Check(report =>
        {
            report.Warning("odd");
            report.Waiting("Dataverse does not answer.");
        }));
        using var output = new StringWriter();

        var code = await CommandLine.RunAsync(app.Services.GetServices<IPortaqorCommand>(), "check", [], output, output, Token);

        Assert.Equal(1, code);
        Assert.Contains("warning: odd", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("error: Dataverse does not answer.", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_contract_needs_only_browser_registrations_even_when_runtime_services_are_missing()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Portaqor:Disabled:0"] = "unused" });
        builder.AddPortaqor(p =>
        {
            p.Service("erp", ServiceSignIn.FromSettings());
            p.Caller("importer", CallerSignIn.ApiKey("X-Key")).Event<None>("changed").EventIdHeader("X-Id").Handle((_, _, _) => Task.CompletedTask);
            p.Operation<None, None>("list").WithoutRecord("test").OnSites("orders").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(None.Value));
            p.Operation<None, None>("unused").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(None.Value));
            p.Files("notes", "account").Can(FileActions.List).Allow(Rule.Baseline()).Notes(Rule.Baseline());
        });
        await using var app = builder.Build();
        app.MapPortaqor();
        var model = app.Services.GetRequiredService<PortaqorModel>();
        Assert.Throws<PortaqorStartupException>(model.Require);
        var file = Path.GetTempFileName();
        try
        {
            Assert.Equal(0, await app.RunPortaqorAsync(["contract", "--site", "orders", "--out", file]));
            var text = await File.ReadAllTextAsync(file, Token);
            Assert.Contains("'list':", text, StringComparison.Ordinal);
            Assert.Contains("'notes.list':", text, StringComparison.Ordinal);
            Assert.DoesNotContain("'unused'", text, StringComparison.Ordinal);
            Assert.Throws<PortaqorStartupException>(model.Require);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task The_offline_contract_does_not_ignore_a_bad_switch_or_browser_registration()
    {
        foreach (var badSwitch in new[] { true, false })
        {
            var builder = WebApplication.CreateBuilder();
            builder.Configuration.Sources.Clear();
            if (badSwitch) builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Portaqor:Disabled:0"] = "lisst" });
            builder.AddPortaqor(p =>
            {
                var operation = p.Operation<None, None>("list").WithoutRecord("test");
                if (badSwitch) operation.Allow(Rule.SignedIn());
                operation.Handle((_, _, _) => Task.FromResult(None.Value));
            });
            await using var app = builder.Build();
            app.MapPortaqor();
            var file = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(file, "previous contract", Token);
                Assert.Equal(1, await app.RunPortaqorAsync(["contract", "--out", file]));
                Assert.Equal("previous contract", await File.ReadAllTextAsync(file, Token));
            }
            finally
            {
                File.Delete(file);
            }
        }
    }

    [Fact]
    public async Task A_host_can_set_the_timeout_of_its_own_check()
    {
        await using var app = Create([], _ => { }, register: p => p.StartCheck<SlowCheck>(TimeSpan.FromSeconds(1)));
        using var output = new StringWriter();
        Assert.Equal(1, await CommandLine.RunAsync(app.Services.GetServices<IPortaqorCommand>(), "check", [], output, output, Token));
        Assert.Contains("SlowCheck did not finish within 1 second.", output.ToString(), StringComparison.Ordinal);
    }

    private sealed class SlowCheck : IStartCheck
    {
        public Task CheckAsync(StartCheckReport report, CancellationToken cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    [Fact]
    public async Task A_check_of_the_host_stops_the_start_and_shows_in_the_command()
    {
        await using var app = CreateWithOwnCheck(report =>
        {
            report.Error("Orders:Folder is required.");
            report.Warning("Orders:Copies is 0.");
        });
        using var output = new StringWriter();

        Assert.Equal(1, await CommandLine.RunAsync(app.Services.GetServices<IPortaqorCommand>(), "check", [], output, output, Token));
        Assert.Contains("error: OwnCheck: Orders:Folder is required.", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("warning: OwnCheck: Orders:Copies is 0.", output.ToString(), StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<PortaqorStartupException>(() => app.StartAsync(Token));
        // Registered twice, it still runs once.
        Assert.Equal("OwnCheck: Orders:Folder is required.", Assert.Single(error.Problems));
    }

    [Fact]
    public async Task While_a_check_of_the_host_waits_the_service_is_not_ready()
    {
        var works = false;
        await using var app = CreateWithOwnCheck(report =>
        {
            if (!Volatile.Read(ref works)) report.Waiting("The archive does not answer.");
        });
        await app.StartAsync(Token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(app, "/health/ready"));
        Assert.Equal(("startup/OwnCheck", "OwnCheck: The archive does not answer."), Assert.Single(app.Services.GetRequiredService<Notices>().Current));
        Volatile.Write(ref works, true);
        await WaitAsync(() => app.Services.GetRequiredService<StartupState>().IsReady);
        Assert.Equal(HttpStatusCode.OK, await GetAsync(app, "/health/ready"));
    }

    private static WebApplication CreateWithOwnCheck(Action<StartCheckReport> run) => Create([], services =>
    {
        services.AddScoped<ScopedPart>();
        services.AddSingleton(run);
    }, register: p => p.StartCheck<OwnCheck>().StartCheck<OwnCheck>());

    /// <summary>Only a scope can make it.</summary>
    private sealed class ScopedPart;

    private sealed class OwnCheck(Action<StartCheckReport> run, ScopedPart part) : IStartCheck
    {
        public Task CheckAsync(StartCheckReport report, CancellationToken cancellationToken)
        {
            Assert.NotNull(part);
            run(report);
            return Task.CompletedTask;
        }
    }

    private static WebApplication Create(params IStartupCheck[] checks) => Create(checks, _ => { });

    private static WebApplication Create(IStartupCheck[] checks, Action<IServiceCollection> add, Dictionary<string, string?>? settings = null, Action<PortaqorBuilder>? register = null)
    {
        var builder = Builder(settings);
        builder.AddPortaqor(p =>
        {
            p.DataverseToken((_, _) => throw new InvalidOperationException());
            register?.Invoke(p);
        });
        foreach (var service in builder.Services.Where(service => IsOfModule(service)).ToList()) builder.Services.Remove(service);
        builder.Services.AddHostedService<Reader>();
        foreach (var check in checks) builder.Services.AddSingleton(check);
        add(builder.Services);
        var app = builder.Build();
        HealthEndpoints.Map(app);
        return app;
    }

    /// <summary>
    /// These tests are about the host, so the checks, routes and background work of the modules stay out.
    /// </summary>
    private static bool IsOfModule(ServiceDescriptor service) =>
        (service.ServiceType == typeof(IStartupCheck) && service.ImplementationFactory is null) || service.ServiceType == typeof(IEnvironmentCheck) || service.ServiceType == typeof(IEndpointModule) || service.ServiceType == typeof(IDependencyHealth)
        || (service.ServiceType == typeof(IHostedService) && service.ImplementationType?.Namespace is { } name
            && name.StartsWith("Portaqor.", StringComparison.Ordinal));

    /// <summary>Give the API a first position without asking PostgreSQL.</summary>
    private sealed class Reader(Portaqor.Echo.LiveStreams streams) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => streams.RestartAsync("test", default, cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static WebApplicationBuilder Builder(Dictionary<string, string?>? settings = null)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseTestServer();
        builder.Services.AddRoutingCore();
        builder.Services.AddLogging(logging => logging.ClearProviders());
        builder.Configuration.AddInMemoryCollection(settings ?? TestModel.Short());
        return builder;
    }

    private static async Task<HttpStatusCode> GetAsync(WebApplication app, string path)
    {
        using var response = await app.GetTestClient().GetAsync(new Uri(path, UriKind.Relative), Token);
        return response.StatusCode;
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (!condition()) await Task.Delay(50, limit.Token);
    }

    private sealed class Check(Action<StartupReport> run) : IStartupCheck
    {
        public int Order => 1;

        public Task CheckAsync(StartupReport report, CancellationToken cancellationToken)
        {
            run(report);
            return Task.CompletedTask;
        }
    }

    private sealed class EnvironmentCheck(int order, Func<StartupReport, EnvironmentRuntime, CancellationToken, Task> run) : IEnvironmentCheck
    {
        public int Order => order;

        public Task CheckAsync(StartupReport report, EnvironmentRuntime environment, CancellationToken cancellationToken) => run(report, environment, cancellationToken);
    }

    /// <summary>Every logged message.</summary>
    private sealed class Lines : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> All { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => All.Enqueue(formatter(state, exception));

        public void Dispose() { }
    }

    private sealed class Dependency(string name, Func<bool> ask) : IDependencyHealth
    {
        public string Name => name;

        public ValueTask<bool> IsAvailableAsync(CancellationToken cancellationToken) => ValueTask.FromResult(ask());

        public IReadOnlyDictionary<string, long> Usage { get; } = new Dictionary<string, long> { ["parallel"] = 3 };
    }

    private sealed class Command(string name, Func<IReadOnlyList<string>, int> run) : IPortaqorCommand
    {
        public string Name => name;

        public IReadOnlyList<string> Usage => [$"{name} …"];

        public Task<int> RunAsync(IReadOnlyList<string> arguments, TextWriter output, CancellationToken cancellationToken) => Task.FromResult(run(arguments));
    }
}
