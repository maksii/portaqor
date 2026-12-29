using System.Diagnostics;
using Npgsql;
using Xunit;

namespace Portaqor.TestKit.Tests;

/// <summary>The server that the package for consumers and the local start run for themselves.</summary>
public sealed class TemporaryPostgresTests(ITestOutputHelper output)
{
    private const string Hint = "Name another one.";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Installed_programs_run_a_cluster_that_leaves_nothing()
    {
        var watch = Stopwatch.StartNew();
        var server = await StartWithProgramsAsync();
        output.WriteLine($"{server.Description} started in {watch.ElapsedMilliseconds} ms.");
        var data = await ReadAsync(server.ConnectionString, "show data_directory");
        Assert.True(Directory.Exists(data));
        Assert.Equal("UTF8", await ReadAsync(server.ConnectionString, "show server_encoding"));
        // Everybody on this computer can reach the port.
        var password = new NpgsqlConnectionStringBuilder(server.ConnectionString) { Password = "wrong" };
        Assert.Equal("28P01", (await Assert.ThrowsAsync<PostgresException>(() => ReadAsync(password.ConnectionString, "select 'in'"))).SqlState);

        watch.Restart();
        await server.DisposeAsync();
        output.WriteLine($"It ended in {watch.ElapsedMilliseconds} ms.");
        Assert.False(Directory.Exists(Path.GetDirectoryName(data)));
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => ReadAsync(server.ConnectionString, "select 'in'"));
    }

    [Fact]
    public async Task A_relative_folder_works_even_when_the_server_runs_in_a_temporary_folder()
    {
        if (OperatingSystem.IsWindows()) return; // A symbolic link can require administrator rights.
        var link = Path.Combine(AppContext.BaseDirectory, $"programs {Guid.NewGuid():N}");
        await using var installed = await StartWithProgramsAsync();
        Directory.CreateSymbolicLink(link, installed.Description.Split(" of ", 2)[1]);
        try
        {
            var relative = Path.GetRelativePath(Environment.CurrentDirectory, link);
            await using var server = await TemporaryPostgres.StartAsync(relative, Hint, Cancel);
            Assert.Equal("UTF8", await ReadAsync(server.ConnectionString, "show server_encoding"));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public async Task A_container_runs_and_is_removed()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run.");
        var server = await TemporaryPostgres.StartAsync("postgres:18-alpine", Hint, Cancel);
        Assert.StartsWith("18", await ReadAsync(server.ConnectionString, "show server_version"), StringComparison.Ordinal);
        await server.DisposeAsync();
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => ReadAsync(server.ConnectionString, "select 'in'"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("postgres:18-alpine")]
    public async Task A_killed_process_leaves_no_server(string source)
    {
        // On Windows the next start removes it.
        if (OperatingSystem.IsWindows()) return;
        if (source.Length > 0 && !await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run.");
        if (source.Length == 0) await (await StartWithProgramsAsync()).DisposeAsync();
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        var host = Repository.PathOf("tests", "Portaqor.TestKit.Tests", "SampleHost", "bin", folder.Parent!.Name, folder.Name, "SampleHost.dll");
        await using var process = await ProductProcess.StartAsync(host, new Dictionary<string, string?> { ["Sample:Postgres"] = source });
        using var client = new HttpClient();
        var connection = await client.GetStringAsync(new Uri(process.Url, "/postgres"), Cancel);
        var data = await ReadAsync(connection, "show data_directory");

        // Only the process itself. Whoever kills the whole tree also kills the shell that removes the folder.
        using (var alone = Process.GetProcessById(process.Id)) alone.Kill();
        await Eventually.PassesAsync(() => Assert.ThrowsAnyAsync<NpgsqlException>(() => ReadAsync(connection, "select 'in'")));
        if (source.Length == 0) await Eventually.PassesAsync(() => Task.FromResult(!Directory.Exists(Path.GetDirectoryName(data)) ? 0 : throw new InvalidOperationException($"{data} is still there.")));
    }

    [Fact]
    public async Task What_a_killed_tree_left_goes_with_the_next_start()
    {
        // No process has the highest number, on any system.
        var left = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"portaqor-postgres-{int.MaxValue}-left"));
        await File.WriteAllTextAsync(Path.Combine(left.CreateSubdirectory("data").FullName, "postmaster.pid"), $"{int.MaxValue}\n", Cancel);
        await using var server = await StartWithProgramsAsync();
        Assert.False(Directory.Exists(left.FullName));
    }

    [Fact]
    public async Task Without_anything_the_message_says_what_is_missing()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => TemporaryPostgres.StartAsync(null, Hint, [AppContext.BaseDirectory], "no-docker-here", Cancel));
        output.WriteLine(error.Message);
        Assert.Contains("PostgreSQL 16 or later is needed", error.Message, StringComparison.Ordinal);
        Assert.Contains("'no-docker-here' is not in PATH", error.Message, StringComparison.Ordinal);
        Assert.Contains("'initdb' and 'postgres'", error.Message, StringComparison.Ordinal);
        Assert.EndsWith(Hint, error.Message, StringComparison.Ordinal);

        error = await Assert.ThrowsAsync<InvalidOperationException>(() => TemporaryPostgres.StartAsync(AppContext.BaseDirectory, Hint, Cancel));
        Assert.Contains(AppContext.BaseDirectory, error.Message, StringComparison.Ordinal);
    }

    private static async Task<TemporaryPostgres> StartWithProgramsAsync()
    {
        try
        {
            return await TemporaryPostgres.StartAsync(null, Hint, TemporaryPostgres.Folders(), "no-docker-here", Cancel);
        }
        catch (InvalidOperationException error) when (error.Message.Contains("is needed", StringComparison.Ordinal))
        {
            Requirement.Missing(error.Message);
            throw;
        }
    }

    private static async Task<string> ReadAsync(string connection, string sql)
    {
        await using var source = NpgsqlDataSource.Create($"{connection};Timeout=5;Pooling=false");
        await using var command = source.CreateCommand(sql);
        return (string)(await command.ExecuteScalarAsync(Cancel))!;
    }
}
