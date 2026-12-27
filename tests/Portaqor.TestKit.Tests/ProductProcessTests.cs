using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Portaqor.TestKit.Tests;

public sealed class ProductProcessTests
{
    private static string Host
    {
        get
        {
            // …/bin/Debug/net11.0: the sample host is built next to the tests with the same configuration.
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            return Repository.PathOf("tests", "Portaqor.TestKit.Tests", "SampleHost", "bin", output.Parent!.Name, output.Name, "SampleHost.dll");
        }
    }

    private static async Task<int> CountAsync(ProductProcess process, TimeSpan? timeout = null)
    {
        using var client = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(10) };
        return int.Parse(await client.GetStringAsync(new Uri(process.Url, "/count")), null);
    }

    [Fact]
    public async Task Two_hosts_run_side_by_side_and_stop_in_good_order()
    {
        await using var first = await ProductProcess.StartAsync(Host, new Dictionary<string, string?> { ["Sample:Text"] = "one" });
        await using var second = await ProductProcess.StartAsync(Host, new Dictionary<string, string?> { ["Sample__Text"] = "two" });
        using var client = new HttpClient();
        Assert.Equal("one", await client.GetStringAsync(new Uri(first.Url, "/setting")));
        Assert.Equal("two", await client.GetStringAsync(new Uri(second.Url, "/setting")));

        // The host returns 7 after an orderly stop, so nothing else explains this code.
        Assert.Equal(7, await first.StopAsync());
        await first.WaitForLineAsync("The sample stops in good order.");
        Assert.False(second.HasExited);
        Assert.True(await CountAsync(second) > 0);
    }

    [Fact]
    public async Task A_kill_gives_no_time_to_stop()
    {
        await using var process = await ProductProcess.StartAsync(Host);
        await process.KillAsync();
        Assert.True(process.HasExited);
        Assert.NotEqual(7, process.ExitCode);
        Assert.DoesNotContain(process.Output, line => line.Contains("good order", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_frozen_host_does_nothing_until_it_goes_on()
    {
        await using var process = await ProductProcess.StartAsync(Host);
        process.Freeze();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CountAsync(process, TimeSpan.FromSeconds(1)));
        process.Resume();
        Assert.True(await CountAsync(process) > 0);
    }

    /// <summary>The servers of Mirage are children of the script that starts them, and they must stand still with it.</summary>
    [Fact]
    public async Task A_frozen_tree_holds_the_server_that_a_Node_process_started()
    {
        const string server = "require('http').createServer((request, response) => response.end('1'))"
            + ".listen(0, '127.0.0.1', function () { console.log(this.address().port); });";
        const string root = "require('child_process').spawn(process.execPath, ['-e', process.argv[1]], { stdio: 'inherit' });";
        var start = new ProcessStartInfo("node", ["-e", root, server]) { RedirectStandardOutput = true };
        using var node = Process.Start(start)!;
        try
        {
            var port = await node.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken);
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var address = new Uri($"http://127.0.0.1:{port}/");
            var tree = ProcessFreezer.Tree(node.Id);
            try
            {
                foreach (var process in tree) ProcessFreezer.Freeze(process);
                using var frozen = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => frozen.GetStringAsync(address, TestContext.Current.CancellationToken));
                foreach (var process in tree) ProcessFreezer.Resume(process);
                Assert.Equal("1", await client.GetStringAsync(address, TestContext.Current.CancellationToken));
                Assert.Equal(2, tree.Count(process => process.ProcessName.StartsWith("node", StringComparison.OrdinalIgnoreCase)));
            }
            finally
            {
                foreach (var process in tree) process.Dispose();
            }
        }
        finally
        {
            node.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task Another_port_is_tried_when_the_first_one_is_taken()
    {
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var taken = ((IPEndPoint)other.LocalEndpoint).Port;
        var ports = new Queue<int>([taken, FreePort.Next()]);
        await using var process = await ProductProcess.StartAsync(ports.Dequeue, 2, Host, null, [], "/health/ready", "host", null);
        Assert.NotEqual(taken, process.Url.Port);
        await Assert.ThrowsAnyAsync<Exception>(() => ProductProcess.StartAsync(() => taken, 2, Host, null, [], "/health/ready", "host", null));
    }

    [Fact]
    public async Task Cleaning_up_a_killed_host_preserves_the_replacement_startup_error()
    {
        var error = await Assert.ThrowsAsync<Xunit.Sdk.FailException>(async () =>
        {
            await using var original = await ProductProcess.StartAsync(Host);
            await original.KillAsync();
            await original.DisposeAsync();
            await using var replacement = await ProductProcess.StartAsync(Host, new Dictionary<string, string?> { ["Sample:Fail"] = "true" }, name: "replacement");
        });
        Assert.Contains("replacement ended", error.Message, StringComparison.Ordinal);
        Assert.Contains("The sample was told to fail.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_that_answers_but_never_becomes_ready_releases_its_port()
    {
        var port = FreePort.Next();
        var error = await Assert.ThrowsAsync<Xunit.Sdk.FailException>(() =>
            ProductProcess.StartAsync(Host, ready: "/missing", port: port, within: TimeSpan.FromSeconds(5)));
        Assert.Contains("Last answer: 404", error.Message, StringComparison.Ordinal);
        Assert.True(FreePort.IsFree(port));
    }

    [Fact]
    public async Task A_host_that_cannot_start_reports_its_output()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => ProductProcess.StartAsync(Host, new Dictionary<string, string?> { ["Sample:Fail"] = "true" }));
        Assert.Contains("The sample was told to fail.", error.Message, StringComparison.Ordinal);
    }
}
