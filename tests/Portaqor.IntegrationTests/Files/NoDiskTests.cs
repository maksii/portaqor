using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>Uploads never touch a file on a disk, neither for a note nor for a job. The product runs as a program of its own.</summary>
public sealed class NoDiskTests(PostgresFixture postgres)
{
    internal static readonly string Program = Path.Combine(
        Repository.PathOf("tests", "Portaqor.IntegrationTests", "Files", "FileHost", "bin"), new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, new DirectoryInfo(AppContext.BaseDirectory).Name);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Uploads_work_in_a_container_that_cannot_write()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run.");
        await using var world = await NoteWorld.StartAsync(postgres);
        var settings = Settings(world);
        var key = settings.Single(setting => setting.Key.EndsWith("PublicKeys:0", StringComparison.Ordinal));
        settings[key.Key] = "/keys/portal.pem";
        var port = FreePort.Next();
        settings["ASPNETCORE_URLS"] = $"http://*:{port}";
        // The runtime itself wants to open pipes in the temporary folder.
        settings["DOTNET_EnableDiagnostics"] = "0";
        var builder = new ContainerBuilder("mcr.microsoft.com/dotnet/aspnet:11.0").WithName($"pq-files-host-{Guid.NewGuid():N}"[..26])
            .WithBindMount(Program, "/app", AccessMode.ReadOnly).WithBindMount(key.Value!, "/keys/portal.pem", AccessMode.ReadOnly);
        if (OperatingSystem.IsLinux()) builder = builder.WithCreateParameterModifier(parameters => parameters.HostConfig!.NetworkMode = "host");
        else
        {
            // Docker chooses the port outside, because another test can take a free one before the container starts.
            builder = builder.WithPortBinding(port, assignRandomHostPort: true);
            settings["FileHost:Machine"] = "host.docker.internal";
            settings["FileHost:Ports:0"] = $"{world.Dataverse.Url.Port}";
            settings["FileHost:Ports:1"] = $"{new Npgsql.NpgsqlConnectionStringBuilder(world.Product.Database).Port}";
        }

        await using var container = builder.WithEnvironment(settings.ToDictionary(setting => setting.Key.Replace(":", "__", StringComparison.Ordinal), setting => setting.Value!)).WithCommand("dotnet", "/app/FileHost.dll")
            .WithCreateParameterModifier(parameters =>
            {
                (parameters.HostConfig!.ReadonlyRootfs, parameters.HostConfig.NanoCPUs) = (true, 2_000_000_000);
                // The user of the image without rights.
                parameters.User = "1654";
            }).Build();
        await container.StartAsync(Token);
        var url = new Uri($"http://127.0.0.1:{(OperatingSystem.IsLinux() ? port : container.GetMappedPublicPort(port))}");
        try
        {
            await ReadyAsync(url);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"{await container.GetLogsAsync(ct: Token)}", exception);
        }

        foreach (var folder in (string[])["/tmp", "/app", "/home/app", "/dev/shm/../../var/tmp"])
            Assert.NotEqual(0, (await container.ExecAsync(["touch", $"{folder}/file"], Token)).ExitCode);
        await UploadAsync(world, url);
    }

    [Fact]
    public async Task Uploads_leave_no_trace_in_the_temporary_folder()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        var folder = Directory.CreateTempSubdirectory("pq-files-tmp-");
        try
        {
            var settings = Settings(world);
            foreach (var name in (string[])["TMP", "TEMP", "TMPDIR", "ASPNETCORE_TEMP"]) settings[name] = folder.FullName;
            settings["DOTNET_EnableDiagnostics"] = "0";
            var touched = new ConcurrentQueue<string>();
            using var watcher = new FileSystemWatcher(folder.FullName) { IncludeSubdirectories = true };
            watcher.Created += (_, change) => touched.Enqueue(change.FullPath);
            watcher.Changed += (_, change) => touched.Enqueue(change.FullPath);
            watcher.EnableRaisingEvents = true;
            await using var host = await ProductProcess.StartAsync(Path.Combine(Program, "FileHost.dll"), settings);

            await UploadAsync(world, host.Url);

            Assert.Empty(touched);
            // It really watches.
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "seen"), "seen", Token);
            await Eventually.TrueAsync(() => !touched.IsEmpty, TimeSpan.FromSeconds(5));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>The settings of the product in this process, whose database and Dataverse the other one uses.</summary>
    internal static Dictionary<string, string?> Settings(NoteWorld world)
    {
        var settings = world.Product.Services.GetRequiredService<IConfiguration>().AsEnumerable().Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value);
        settings.Remove("urls");
        settings["ASPNETCORE_ENVIRONMENT"] = "Production";
        settings[$"FileHost:{DataversePurpose.Pages}"] = world.Dataverse.Token("pages");
        settings[$"FileHost:{DataversePurpose.Jobs}"] = world.Dataverse.Token("jobs");
        return settings;
    }

    private static async Task ReadyAsync(Uri url)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        await Eventually.TrueAsync(async () =>
        {
            try
            {
                using var response = await http.GetAsync(new Uri(url, "/health/ready"), Token);
                return response.StatusCode is HttpStatusCode.OK;
            }
            catch (HttpRequestException)
            {
                return false;
            }
        }, TimeSpan.FromSeconds(60));
    }

    /// <summary>A note and a job, both too large for a buffer in memory.</summary>
    private static async Task UploadAsync(NoteWorld world, Uri url)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = url };
        var note = await PostAsync("operations/case.files.upload", new GeneratedBody(3 * 1024 * 1024));
        Assert.True(note.Status == 200, note.Text);
        Assert.Equal(3 * 1024 * 1024, Assert.Single(world.Dataverse.Rows("annotation"))["filesize"]);

        var job = await PostAsync("jobs/case.import", new GeneratedBody(20 * 1024 * 1024));
        Assert.True(job.Status == 202, job.Text);
        await Eventually.PassesAsync(async () => Assert.Equal($"succeeded {20 * 1024 * 1024}", await world.QueryAsync<string>("SELECT concat_ws(' ', state, result) FROM portaqor.job")));

        async Task<PageAnswer> PostAsync(string path, Stream body)
        {
            using var response = await http.SendAsync(world.Request(url, world.Ada, path, NoteWorld.Form(new { recordId = world.Case }, "a.pdf", new StreamedContent(body))), Token);
            return await PageAnswer.ReadAsync(response);
        }
    }
}
