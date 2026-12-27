using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Calls;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;
using static Portaqor.IntegrationTests.Tether.ClientTests;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>Repetitions, pauses, outages and cancellation.</summary>
public sealed class WaitingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(429, false)]
    [InlineData(429, true)]
    [InlineData(503, false)]
    [InlineData(503, true)]
    public async Task Nobody_sends_before_the_time_that_Dataverse_named(int status, bool asDate)
    {
        await using var world = await WarmAsync();
        var wait = TimeSpan.FromSeconds(2);
        world.Dataverse.Faults.Next(status == 429 ? Fault.Throttled(wait, asDate) : Fault.Unavailable(wait, asDate));

        var first = ReadAsync(world);
        await Eventually.TrueAsync(() => world.Get<DataverseClient>().Budget(world.Environment, DataversePurpose.Pages).State.Pause > TimeSpan.Zero);
        // Others of the same application user wait as well.
        await Task.WhenAll(first, ReadAsync(world), ReadAsync(world));

        var requests = world.Dataverse.Requests.All;
        Assert.Equal(4, requests.Count);
        // A date has no fractions of a second, so it can be up to one second earlier.
        Assert.All(requests.Skip(1), request => Assert.True(Stopwatch.GetElapsedTime(requests[0].ArrivedAt, request.ArrivedAt) > wait - TimeSpan.FromSeconds(asDate ? 1.1 : 0.05)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task A_throttle_reaches_the_queue_before_the_next_request_is_sent(int recommendation)
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var world = await WarmAsync(time);
        var client = world.Get<DataverseClient>();
        var budget = client.Budget(world.Environment, DataversePurpose.Pages);
        world.Dataverse.Limits.RecommendedRequests = recommendation;
        world.Dataverse.Limits.ConcurrentRequests = 0;
        var wait = TimeSpan.FromSeconds(1);
        budget.Recommend(1);
        var place = await budget.EnterAsync(new DataverseLane("customers", false, false), wait, Token);
        var first = client.WhoAmIAsync(DataverseSender.For(world.Call()) with { Patience = TimeSpan.Zero }, Token);
        var queued = client.WhoAmIAsync(DataverseSender.For(world.Call(site: "partners")) with { Patience = TimeSpan.Zero }, Token);
        await Eventually.TrueAsync(() => budget.State.Waiting == 2);
        place.Dispose();

        foreach (var read in new[] { first, queued })
            Assert.Equal(wait, (await Assert.ThrowsAsync<PortaqorException>(() => read.WaitAsync(TimeSpan.FromSeconds(5), Token))).RetryAfter);
        Assert.Equal(1, world.Dataverse.Requests.Count);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(502)]
    [InlineData(504)]
    public async Task Without_a_named_time_the_waits_grow_and_end(int status)
    {
        await using var world = await WarmAsync();
        world.Dataverse.Faults.Add(status switch { 429 => Fault.Throttled(), 503 => Fault.Unavailable(), _ => Fault.Raw(status, "<html/>") }, _ => true);

        var refused = await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(world));

        Assert.Equal(ErrorCode.Unavailable, refused.Code);
        Assert.True(refused.RetryAfter > TimeSpan.Zero);
        var times = world.Dataverse.Requests.All.Select(request => request.ArrivedAt).ToList();
        Assert.Equal(3, times.Count);
        var waits = times.Zip(times.Skip(1), (a, b) => Stopwatch.GetElapsedTime(a, b)).ToList();
        Assert.True(waits[0] > TimeSpan.FromSeconds(status == 429 ? 0.75 : 0.18), $"{waits[0]}");
        Assert.True(waits[1] > TimeSpan.FromSeconds(0.75), $"{waits[1]}");
    }

    [Theory]
    [InlineData("60")]
    [InlineData("Wed, 01 Jan 2025 00:01:00 GMT")]
    public async Task A_throttled_part_of_a_completed_batch_pauses_the_user_without_repeating_the_batch(string after)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var world = await WarmAsync(time);
        var client = world.Get<DataverseClient>();
        var call = world.Call();
        var body = "--items\r\nContent-Type: application/http\r\n\r\nHTTP/1.1 204 No Content\r\n\r\n\r\n"
            + $"--items\r\nContent-Type: application/http\r\n\r\nHTTP/1.1 429 Too Many Requests\r\nRetry-After: {after}\r\n\r\n\r\n"
            + "--items\r\nContent-Type: application/http\r\n\r\nHTTP/1.1 503 Service Unavailable\r\nRetry-After: 30\r\n\r\n\r\n--items--\r\n";
        world.Dataverse.Faults.Next(Fault.Raw(200, body, "multipart/mixed; boundary=items"));
        var write = Portaqor.Tether.DataverseRequest.Post("accounts", "account", "{}"u8.ToArray()) with { Effect = "creation of a row" };
        var batch = Portaqor.Tether.DataverseRequest.Batch([write, write, write], continueOnError: true);
        using var answer = await client.SendAsync(DataverseSender.For(call), batch, Token);
        Assert.Null(answer.Parts[0].Problem);
        Assert.Equal(HttpStatusCode.TooManyRequests, answer.Parts[1].Status);
        var refused = await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(world));
        Assert.Equal(TimeSpan.FromMinutes(1), refused.RetryAfter);
        Assert.Equal(1, world.Dataverse.Requests.Count);
        Assert.Single(world.Logs.Entries, entry => entry.Contains("asked the application user", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_page_hears_of_a_long_pause_at_once_and_a_job_waits_for_its_end()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var world = await WarmAsync(time);
        world.Dataverse.Faults.Next(Fault.Throttled(TimeSpan.FromSeconds(120)));
        var refused = await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(world).WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal((ErrorCode.Unavailable, TimeSpan.FromSeconds(120)), (refused.Code, refused.RetryAfter));
        // The next page does not even ask.
        time.Advance(TimeSpan.FromSeconds(20));
        refused = await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(world).WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal(TimeSpan.FromSeconds(100), refused.RetryAfter);
        Assert.Equal(1, world.Dataverse.Requests.Count);

        world.Dataverse.Requests.Clear();
        world.Dataverse.Faults.Next(Fault.Throttled(TimeSpan.FromSeconds(120)));
        var job = ReadAsync(world, world.Call(kind: CallKind.Job));
        await Eventually.TrueAsync(() => world.Get<DataverseClient>().Budget(world.Environment, DataversePurpose.Jobs).State is { Pause.Ticks: > 0, Waiting: 1 });
        time.Advance(TimeSpan.FromSeconds(119));
        await Task.Delay(100, Token);
        Assert.Equal(1, world.Dataverse.Requests.Count);
        time.Advance(TimeSpan.FromSeconds(2));
        await job.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(2, world.Dataverse.Requests.Count);

        // Longer than a job waits: it is given back with the time.
        world.Dataverse.Faults.Next(Fault.Throttled(TimeSpan.FromMinutes(10)));
        refused = await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(world, world.Call(kind: CallKind.Job)).WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal((ErrorCode.Unavailable, TimeSpan.FromMinutes(10)), (refused.Code, refused.RetryAfter));
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("dropped")]
    [InlineData("broken")]
    [InlineData("slow")]
    public async Task An_outage_is_unavailable_with_a_time_and_over_when_Dataverse_is_back(string outage)
    {
        var time = new Echo.FastTime(outage == "slow" ? 100 : 1);
        await using var world = await WarmAsync(time);
        switch (outage)
        {
            case "refused": world.Dataverse.Available = false; break;
            case "dropped": world.Dataverse.Faults.Add(Fault.DropBefore(), _ => true); break;
            case "broken": world.Dataverse.Faults.Add(Fault.BrokenJson(), _ => true); break;
            default: world.Dataverse.Faults.Add(Fault.Delay(TimeSpan.FromSeconds(30)), _ => true); break;
        }

        var failed = await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(world).WaitAsync(TimeSpan.FromSeconds(20), Token));
        Assert.Equal(ErrorCode.Unavailable, failed.Code);
        Assert.True(failed.RetryAfter > TimeSpan.Zero);

        world.Dataverse.Available = true;
        world.Dataverse.Faults.Clear();
        await ReadAsync(world);
    }

    [Fact]
    public async Task An_error_in_the_query_is_not_repeated_although_its_status_is_500()
    {
        await using var world = await WarmAsync();
        world.Dataverse.Faults.Add(Fault.Error(500, "0x80044150", "secret words of Dataverse"), _ => true);
        Assert.Equal(ErrorCode.Failed, (await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(world))).Code);
        Assert.Equal(1, world.Dataverse.Requests.Count);

        // The second form of an error, seen for an unknown caller.
        world.Dataverse.Faults.Clear();
        world.Dataverse.Faults.Add(Fault.Raw(404, "{\"_error\":{\"Code\":\"0x80040217\",\"Description\":\"x\"}}", "application/json"), _ => true);
        var unknown = await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(world));
        Assert.Equal((ErrorCode.Denied, "0x80040217"), (unknown.Code, ((DataverseException)unknown.InnerException!).Code));
    }

    [Fact]
    public async Task Text_and_values_of_Dataverse_are_in_no_exception_and_only_in_detailed_logs()
    {
        const string Marked = "MARKED TEXT OF DATAVERSE";
        await using var world = await WarmAsync();
        world.Dataverse.Faults.Add(Fault.Error(400, "0x80040216", Marked), _ => true);
        var call = world.Call();
        Task<CheckedRow?> Read() => world.Connection.FindAsync(call, new RowAccess.Application(RowPredicate.Equal("name", "SECRET-VALUE")), "account", Guid.NewGuid(), ["name"], Token);

        var error = await Assert.ThrowsAsync<PortaqorException>(Read);
        Assert.DoesNotContain(Marked, error.ToString(), StringComparison.Ordinal);
        Assert.Contains("0x80040216", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Marked, world.Logs.ToString(), StringComparison.Ordinal);

        // Staff switched it on. The query is there without its values.
        world.Access.IsDetailedOn = true;
        await Assert.ThrowsAsync<PortaqorException>(Read);
        Assert.Contains(Marked, world.Logs.ToString(), StringComparison.Ordinal);
        Assert.Contains("operator=\"eq\" value=\"?\"", world.Logs.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET-VALUE", world.Logs.ToString(), StringComparison.Ordinal);
    }

    // Cancellation -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_cancelled_call_ends_in_every_phase_and_the_server_sees_it()
    {
        await using var world = await WarmAsync();

        // While Dataverse works.
        var forever = new TaskCompletionSource();
        world.Dataverse.Faults.Next(Fault.Until(forever.Task));
        await CancelAsync(() => world.Dataverse.Requests.Count == 1);
        await Eventually.TrueAsync(() => world.Dataverse.Requests.All[0].Aborted);

        // While it waits for the end of a pause.
        world.Dataverse.Faults.Next(Fault.Throttled(TimeSpan.FromSeconds(4)));
        await CancelAsync(() => world.Get<DataverseClient>().Budget(world.Environment, DataversePurpose.Pages).State.Waiting == 1);
        Assert.Equal(2, world.Dataverse.Requests.Count);
        Assert.Equal(0, world.Get<DataverseClient>().Budget(world.Environment, DataversePurpose.Pages).State.Waiting);

        // While it waits for the next attempt.
        world.Dataverse.Requests.Clear();
        world.Dataverse.Faults.Add(Fault.Raw(502, ""), _ => true);
        await CancelAsync(() => world.Dataverse.Requests.Count == 3, CallKind.Job);
        Assert.Equal(3, world.Dataverse.Requests.Count);
        forever.SetResult();

        async Task CancelAsync(Func<bool> when, CallKind kind = CallKind.Operation)
        {
            using var cancel = new CancellationTokenSource();
            var read = ReadAsync(world, world.Call(kind: kind), cancel.Token);
            await Eventually.TrueAsync(when);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(3), Token));
        }
    }

    [Fact]
    public async Task A_cancelled_call_stops_reading_an_answer_and_closes_the_connection()
    {
        // A server that sends the beginning of an answer and then nothing.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var world = await TetherWorld.StartAsync(settings: new() { ["Portaqor:Environments:main:Url"] = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}" });
        using var cancel = new CancellationTokenSource();
        var read = world.Get<DataverseClient>().SendAsync(DataverseSender.For(world.Call()), Portaqor.Tether.DataverseRequest.Get("accounts", "account"), cancel.Token);
        using var connection = await listener.AcceptTcpClientAsync(Token);
        var stream = connection.GetStream();
        var buffer = new byte[8192];
        Assert.True(await stream.ReadAsync(buffer, Token) > 0);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 100\r\n\r\n{\"value\":["u8.ToArray(), Token);
        await Task.Delay(100, Token);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(3), Token));
        // Closed means zero bytes, or a reset connection.
        try
        {
            Assert.Equal(0, await stream.ReadAsync(buffer, Token).AsTask().WaitAsync(TimeSpan.FromSeconds(3), Token));
        }
        catch (IOException)
        {
        }
    }
}
