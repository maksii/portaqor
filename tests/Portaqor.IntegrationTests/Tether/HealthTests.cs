using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Configuration;
using Portaqor.TestKit;
using Portaqor.Tether;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>What <c>/health/dependencies</c> says about Dataverse.</summary>
public sealed class HealthTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The question of the check itself counts as no answer, so the next check asks again and does not take it for one.</summary>
    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task A_check_that_failed_is_not_followed_by_one_that_says_available(int status)
    {
        await using var product = await Product.StartAsync(postgres, _ => { });
        using var client = product.Client();
        var environment = product.Services.GetRequiredService<SiteRegistry>().Environments[0];
        product.Dataverse.Faults.Add(Fault.Error(status, "0x80040217", "Refused."), _ => true);
        await Assert.ThrowsAsync<PortaqorException>(() =>
            product.Services.GetRequiredService<DataverseClient>().WhoAmIAsync(environment, DataversePurpose.Pages, Token));

        for (var check = 0; check < 2; check++)
        {
            using var health = await client.GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
        }
    }

    /// <summary>Pages that work say nothing about the second application user, whose requests the jobs send.</summary>
    [Fact]
    public async Task A_refused_application_user_of_the_jobs_is_not_available_either()
    {
        await using var product = await Product.StartAsync(postgres, _ => { });
        using var client = product.Client();
        var environment = product.Services.GetRequiredService<SiteRegistry>().Environments[0];
        var dataverse = product.Services.GetRequiredService<DataverseClient>();
        product.Dataverse.Faults.Add(Fault.Error(403, "0x80040217", "Refused."), request => request.Caller == "jobs");
        await Assert.ThrowsAsync<PortaqorException>(() => dataverse.WhoAmIAsync(environment, DataversePurpose.Jobs, Token));
        await dataverse.WhoAmIAsync(environment, DataversePurpose.Pages, Token);

        using var health = await client.GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token);

        Assert.Contains("\"dataverse\":\"unavailable\"", await health.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
    }

    /// <summary>Who asks for a pause is there, also when only the application user of the jobs has to pause.</summary>
    [Theory]
    [InlineData(DataversePurpose.Jobs)]
    [InlineData(DataversePurpose.Pages)]
    public async Task Dataverse_that_asks_for_a_pause_is_available(DataversePurpose user)
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var product = await Product.StartAsync(postgres, _ => { }, new ProductOptions { Services = services => services.AddSingleton<TimeProvider>(time) });
        using var client = product.Client();
        var environment = product.Services.GetRequiredService<SiteRegistry>().Environments[0];
        product.Dataverse.Faults.Add(Fault.Throttled(TimeSpan.FromHours(1)), _ => true);
        await Assert.ThrowsAsync<PortaqorException>(() => product.Services.GetRequiredService<DataverseClient>().WhoAmIAsync(environment, user, Token));
        // Long after the answer that asked for it, the pause still runs and nobody is asked.
        time.Advance(TimeSpan.FromMinutes(1));

        using var health = await client.GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token);

        Assert.Contains("\"dataverse\":\"available\"", await health.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    /// <summary>The page has 5 seconds, which a pause of 5 seconds would use up.</summary>
    [Fact]
    public async Task The_question_of_the_health_page_does_not_wait_for_the_end_of_a_pause()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var product = await Product.StartAsync(postgres, _ => { }, new ProductOptions { Services = services => services.AddSingleton<TimeProvider>(time) });
        using var client = product.Client();
        var environment = product.Services.GetRequiredService<SiteRegistry>().Environments[0];
        var dataverse = product.Services.GetRequiredService<DataverseClient>();
        // Both users were refused last, so the page asks itself.
        product.Dataverse.Faults.Add(Fault.Error(403, "0x80040217", "Refused."), _ => true);
        foreach (var user in new[] { DataversePurpose.Pages, DataversePurpose.Jobs })
            await Assert.ThrowsAsync<PortaqorException>(() => dataverse.WhoAmIAsync(environment, user, Token));
        product.Dataverse.Faults.Clear();
        product.Dataverse.Faults.Add(Fault.Throttled(TimeSpan.FromSeconds(5)), _ => true);

        using var health = await client.GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token).WaitAsync(TimeSpan.FromSeconds(20), Token);

        Assert.Contains("\"dataverse\":\"available\"", await health.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
    }

    /// <summary>A request that was on its way when the pause began, and fails during it, does not end it.</summary>
    [Fact]
    public async Task A_request_that_fails_while_a_pause_runs_does_not_make_Dataverse_unavailable()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var product = await Product.StartAsync(postgres, _ => { }, new ProductOptions { Services = services => services.AddSingleton<TimeProvider>(time) });
        using var client = product.Client();
        var environment = product.Services.GetRequiredService<SiteRegistry>().Environments[0];
        var dataverse = product.Services.GetRequiredService<DataverseClient>();
        var other = new TaskCompletionSource();
        product.Dataverse.Faults.On("contact", Fault.Until(other.Task));
        product.Dataverse.Faults.Add(Fault.Throttled(TimeSpan.FromHours(1)), _ => true);
        product.Dataverse.Requests.Clear();
        var sent = dataverse.SendAsync(
            DataverseSender.For(environment, DataversePurpose.Pages), Portaqor.Tether.DataverseRequest.Get("contact", "contacts?$select=fullname&$top=1"), Token);
        await Eventually.TrueAsync(() => product.Dataverse.Requests.Count == 1);
        await Assert.ThrowsAsync<PortaqorException>(() => dataverse.WhoAmIAsync(environment, DataversePurpose.Pages, Token));
        other.SetException(new InvalidOperationException("The server failed."));
        await Assert.ThrowsAsync<PortaqorException>(async () => (await sent).Dispose());

        using var health = await client.GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token);

        Assert.Contains("\"dataverse\":\"available\"", await health.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
    }

    /// <summary>Without a named time the waits grow to half a minute, and nothing is sent during them either.</summary>
    [Fact]
    public async Task A_long_pause_without_a_named_time_is_available_too()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var product = await Product.StartAsync(postgres, _ => { }, new ProductOptions { Services = services => services.AddSingleton<TimeProvider>(time) });
        using var client = product.Client();
        var environment = product.Services.GetRequiredService<SiteRegistry>().Environments[0];
        var dataverse = product.Services.GetRequiredService<DataverseClient>();
        product.Dataverse.Faults.Add(Fault.Throttled(), _ => true);
        product.Dataverse.Requests.Clear();
        var job = dataverse.WhoAmIAsync(environment, DataversePurpose.Jobs, Token);
        // The waits grow with each attempt, and the fifth is followed by a pause of 26 to 38 seconds.
        await Eventually.TrueAsync(async () =>
        {
            var (_, _, waiting, pause) = dataverse.Budget(environment, DataversePurpose.Jobs).State;
            if (pause > TimeSpan.FromSeconds(20)) return true;
            if (waiting > 0) time.Advance(pause + TimeSpan.FromMilliseconds(1));
            await Task.Delay(20, Token);
            return false;
        });
        time.Advance(TimeSpan.FromSeconds(16));

        using var health = await client.GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token);

        Assert.Contains("\"dataverse\":\"available\"", await health.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        Assert.False(job.IsCompleted);
    }

    [Theory]
    // Every request: the tokens are no longer taken, the application user is disabled, Dataverse fails.
    [InlineData(401, false, "unavailable")]
    [InlineData(403, false, "unavailable")]
    [InlineData(500, false, "unavailable")]
    // One table only, such as a plug-in that fails: the rest of Dataverse works.
    [InlineData(500, true, "available")]
    [InlineData(403, true, "available")]
    public async Task Dataverse_that_refuses_or_fails_everything_is_not_available(int status, bool oneTableOnly, string expected)
    {
        await using var product = await Product.StartAsync(postgres, _ => { });
        using var client = product.Client();
        var environment = product.Services.GetRequiredService<SiteRegistry>().Environments[0];
        await Echo.EchoWorld.IsReadingAsync(product);
        var fault = Fault.Error(status, "0x80040217", "Refused.");
        if (oneTableOnly) product.Dataverse.Faults.On("contact", fault);
        else product.Dataverse.Faults.Add(fault, _ => true);

        // Work of the service meets it. Before that, Dataverse had just answered.
        await Assert.ThrowsAsync<PortaqorException>(async () =>
            (await product.Services.GetRequiredService<DataverseClient>().SendAsync(
                DataverseSender.For(environment, DataversePurpose.Pages), Portaqor.Tether.DataverseRequest.Get("contact", "contacts?$select=fullname&$top=1"), Token)).Dispose());

        using var health = await client.GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token);
        Assert.Contains($"\"dataverse\":\"{expected}\"", await health.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        Assert.Equal(expected == "available" ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, health.StatusCode);
        // Ready means that the service can start, which a restart would not mend.
        using var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Token);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
    }
}
