using System.Diagnostics;
using System.Globalization;
using Docker.DotNet;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Portaqor.TestKit;

/// <summary>
/// One PostgreSQL server in a container: version 18, or the image tag in <c>PORTAQOR_TEST_POSTGRES</c>, for example <c>16-alpine</c>. Use <see cref="PostgresFixture"/> for ordinary tests; start an own server only to kill, pause or restart it, or to try another version.
/// </summary>
public sealed class PostgresServer : IAsyncDisposable
{
    /// <summary>The tag of the image that runs unless a test asks for another one: <c>PORTAQOR_TEST_POSTGRES</c>, or the newest major version.</summary>
    public static string DefaultTag { get; } = Environment.GetEnvironmentVariable("PORTAQOR_TEST_POSTGRES") is { Length: > 0 } tag ? tag : "18-alpine";
    private const string User = "postgres";
    private readonly PostgreSqlContainer _container;
    private readonly string _password;
    private readonly Dictionary<string, Lazy<Task<string>>> _templates = [];
    private readonly bool _shared;
    private int _databases;
    private bool _isReady;

    private PostgresServer(PostgreSqlContainer container, string name, string password, int port, bool shared)
    {
        _container = container;
        Name = name;
        _shared = shared;
        _password = password;
        Port = port;
    }

    /// <summary>Name of the container.</summary>
    public string Name { get; }

    /// <summary>Port on 127.0.0.1. It stays the same after a restart.</summary>
    public int Port { get; }

    /// <summary>Address in Docker's default network, where another container reaches the server on port 5432.</summary>
    public string Address => _container.IpAddress;

    /// <summary>Starts a server.</summary>
    /// <param name="name">Part of the container name, which becomes <c>pq-{name}-…</c>.</param>
    /// <param name="durable">
    /// True for crash tests: data on disk and written safely. False switches safe writing off and uses memory for storage except on macOS.
    /// </param>
    /// <param name="settings">More settings of the server, such as <c>max_connections=50</c>.</param>
    public static Task<PostgresServer> StartAsync(string name = "tests", bool durable = false, params string[] settings) =>
        StartAsync(DefaultTag, name, durable, settings);

    // A shared server can retain hundreds of database copies. Some tests reopen one after disposing a host.
    internal static Task<PostgresServer> StartSharedAsync(string name) =>
        StartAsync(DefaultTag, name, durable: false, [], shared: true);

    /// <summary>Starts a server of another version, whatever <c>PORTAQOR_TEST_POSTGRES</c> says.</summary>
    /// <param name="tag">Tag of the official image, such as <c>15-alpine</c>.</param>
    /// <param name="name">As for <see cref="StartAsync(string, bool, string[])"/>.</param>
    public static Task<PostgresServer> StartVersionAsync(string tag, string name = "tests") => StartAsync(tag, name, durable: false, []);

    /// <summary>
    /// Starts a server whose data and log share a disk of this size in memory, so that a test can fill it with <see cref="FillDiskAsync"/>. A new
    /// server with its databases needs about 100 MB.
    /// </summary>
    /// <param name="megabytes">Size of the disk.</param>
    /// <param name="name">As for <see cref="StartAsync(string, bool, string[])"/>.</param>
    public static Task<PostgresServer> StartOnDiskAsync(int megabytes, string name = "tests") =>
        StartAsync(DefaultTag, name, durable: false, ["max_wal_size=64MB", "min_wal_size=32MB"], megabytes);

    private static async Task<PostgresServer> StartAsync(string tag, string name, bool durable, string[] settings, int? diskMegabytes = null, bool shared = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await StartOnceAsync(tag, name, durable, settings, diskMegabytes, shared);
            }
            catch (DockerApiException) when (attempt < 5)
            {
                // Another program took the port between the choice and the start.
            }
        }
    }

    private static async Task<PostgresServer> StartOnceAsync(string tag, string name, bool durable, string[] settings, int? diskMegabytes, bool shared)
    {
        var container = $"pq-{name}-{Guid.NewGuid():N}"[..Math.Min(40, name.Length + 16)];
        var password = Guid.NewGuid().ToString("N");
        // A fixed port, because a port that Docker chooses changes with a restart.
        var port = FreePort.Next();
        // Testcontainers switches these three off by itself. With that a killed server forgets commits that it has confirmed.
        var safe = durable ? "on" : "off";
        List<string> command = ["-c", "max_connections=300", "-c", "timezone=UTC", "-c", $"fsync={safe}", "-c", $"synchronous_commit={safe}", "-c", $"full_page_writes={safe}"];
        foreach (var setting in settings) command.AddRange(["-c", setting]);
        var builder = new PostgreSqlBuilder("postgres:" + tag).WithName(container).WithUsername(User).WithPassword(password).WithPortBinding(port, 5432).WithCommand([.. command]);
        // The images up to version 17 keep the data one folder deeper, and a volume there would cover a mount above it.
        var data = int.Parse(tag.Split('.', '-')[0], CultureInfo.InvariantCulture) >= 18 ? "/var/lib/postgresql" : "/var/lib/postgresql/data";
        if (diskMegabytes is { } size) builder = builder.WithCreateParameterModifier(parameters => (parameters.HostConfig!.Tmpfs ??= new Dictionary<string, string>())[data] = $"size={size}m");
        // Use the image's disposable volume for a shared suite, also on Linux. A default tmpfs can fill half the runner's RAM.
        else if (!shared && !durable && !OperatingSystem.IsMacOS()) builder = builder.WithTmpfsMount(data);
        var server = new PostgresServer(builder.Build(), container, password, port, shared);
        try
        {
            await server._container.StartAsync();
            await server.WaitUntilReadyAsync();
            server._isReady = true;
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    /// <summary>Whether Docker answers.</summary>
    public static async Task<bool> IsDockerAvailableAsync()
    {
        try
        {
            using var client = new DockerClientBuilder().Build();
            // Docker Desktop sleeps when no container has run for some minutes, and took 10 seconds to wake up. Without Docker this fails at once.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await client.System.PingAsync(limit.Token);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Connection string of a database.</summary>
    public string ConnectionString(string database = User) => new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1", Port = Port, Username = User, Password = _password, Database = database, IncludeErrorDetail = true,
    }.ConnectionString;

    /// <summary>
    /// Creates a new database. With a key, the first call for the key builds a template with <paramref name="prepare"/>, and every database is a quick
    /// copy of it.
    /// </summary>
    /// <param name="template">Names the content of the template, for example the version of the schema. Null gives an empty database.</param>
    /// <param name="prepare">Runs the migrations with the connection string of the template.</param>
    /// <returns>The connection string.</returns>
    public async Task<string> CreateDatabaseAsync(string? template = null, Func<string, Task>? prepare = null)
    {
        var source = "template1";
        if (template is not null)
        {
            Lazy<Task<string>> building;
            lock (_templates)
            {
                if (!_templates.TryGetValue(template, out building!))
                {
                    // Fixed here, because several templates can be built at the same time.
                    var number = _templates.Count;
                    _templates[template] = building = new Lazy<Task<string>>(() => BuildAsync($"template_{number}", prepare
                        ?? throw new ArgumentNullException(nameof(prepare), $"There is no template '{template}' yet.")));
                }
            }

            source = await building.Value;
        }
        var name = $"test_{Interlocked.Increment(ref _databases)}";
        // Data in memory is copied file by file quicker than through the log.
        await ExecuteAsync($"create database {name} template {source} strategy file_copy");
        return ConnectionString(name);
    }

    private async Task<string> BuildAsync(string name, Func<string, Task> prepare)
    {
        await ExecuteAsync($"create database {name}");
        await prepare(ConnectionString(name));
        // A template with an open connection cannot be copied.
        await using (var pool = new NpgsqlConnection(ConnectionString(name))) NpgsqlConnection.ClearPool(pool);
        await TerminateConnectionsAsync(name);
        return name;
    }

    /// <summary>Deletes a database and ends its connections.</summary>
    public async Task DropDatabaseAsync(string connectionString)
    {
        await using (var pool = new NpgsqlConnection(connectionString)) NpgsqlConnection.ClearPool(pool);
        await ExecuteAsync($"drop database if exists {new NpgsqlConnectionStringBuilder(connectionString).Database} with (force)");
    }

    /// <summary>Ends connections from the side of the server, as an administrator or a failover does. Returns how many there were.</summary>
    /// <param name="database">Only this database, or null for all.</param>
    /// <param name="application">Only connections with this application name, or null for all.</param>
    public async Task<int> TerminateConnectionsAsync(string? database = null, string? application = null)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("""
            select count(pg_terminate_backend(pid)) from pg_stat_activity
            where pid <> pg_backend_pid() and backend_type = 'client backend' and ($1::text is null or datname = $1) and ($2::text is null or application_name = $2)
            """, connection)
        { Parameters = { Text(database), Text(application) } };
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);

        static NpgsqlParameter Text(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text };
    }

    /// <summary>Kills the server with SIGKILL. Nothing is written any more.</summary>
    public Task KillAsync() => DockerAsync("kill", "--signal", "KILL", Name);

    /// <summary>Starts the server after <see cref="KillAsync"/> or <see cref="StopAsync"/> and waits until it answers. Only a durable server still has its data.</summary>
    public async Task StartAgainAsync()
    {
        await DockerAsync("start", Name);
        await WaitUntilReadyAsync();
    }

    /// <summary>Stops the server in the ordinary way.</summary>
    public Task StopAsync() => DockerAsync("stop", "--time", "10", Name);

    /// <summary>Freezes the server. Connections stay open, but nothing answers.</summary>
    public Task PauseAsync() => _container.PauseAsync();

    /// <summary>Lets a frozen server go on.</summary>
    public Task UnpauseAsync() => _container.UnpauseAsync();

    /// <summary>Fills all that is left of the disk of <see cref="StartOnDiskAsync"/> with one file.</summary>
    public Task FillDiskAsync() => RunAsync("sh", "-c", "dd if=/dev/zero of=/var/lib/postgresql/filler bs=1M 2>/dev/null; true");

    /// <summary>Removes the file of <see cref="FillDiskAsync"/>.</summary>
    public Task FreeDiskAsync() => RunAsync("rm", "-f", "/var/lib/postgresql/filler");

    /// <summary>Runs a program in the container, for example <c>pg_dump</c>, and returns its output. Fails when it fails.</summary>
    public async Task<string> RunAsync(params string[] command)
    {
        // Testcontainers logs every argument before execution.
        if (command.Any(value => value.Contains("password", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Pass passwords through RunWithEnvironmentAsync.", nameof(command));
        var result = await _container.ExecAsync(command);
        return result.ExitCode == 0 ? result.Stdout : throw new InvalidOperationException($"{command[0]} ended with {result.ExitCode}: {result.Stderr}");
    }

    /// <summary>Passes sensitive values directly in the Docker exec environment. A failed program may echo them, so keep its output private.</summary>
    public async Task<string> RunWithEnvironmentAsync(IReadOnlyDictionary<string, string> environment, params string[] command)
    {
        using var client = DockerClient().Build();
        var process = await client.Exec.CreateContainerExecAsync(_container.Id, new ContainerExecCreateParameters
        {
            Cmd = command, Env = [.. environment.Select(pair => $"{pair.Key}={pair.Value}")], AttachStdout = true, AttachStderr = true,
        });
        using var stream = await client.Exec.StartContainerExecAsync(process.ID, new ContainerExecStartParameters());
        var (output, _) = await stream.ReadOutputToEndAsync(CancellationToken.None);
        var status = await client.Exec.InspectContainerExecAsync(process.ID);
        return status.ExitCode == 0 ? output : throw new InvalidOperationException($"Container command ended with {status.ExitCode}.");
    }

    /// <summary>Creates a login with a password that psql hashes locally before sending it to the server.</summary>
    public Task CreateLoginAsync(string role, string password) =>
        RunWithEnvironmentAsync(new Dictionary<string, string> { ["LOGIN_ROLE"] = role, ["LOGIN_PASSWORD"] = password }, "sh", "-ec", """
            psql -U postgres -v ON_ERROR_STOP=1 <<'SQL'
            \getenv role LOGIN_ROLE
            CREATE ROLE :"role" LOGIN;
            SQL
            printf '%s\n%s\n' "$LOGIN_PASSWORD" "$LOGIN_PASSWORD" | psql -U postgres -v ON_ERROR_STOP=1 -c "\\password \"$LOGIN_ROLE\""
            """);

    /// <summary>Everything the server logged.</summary>
    public async Task<string> LogsAsync()
    {
        var (output, errors) = await _container.GetLogsAsync();
        return output + errors;
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(ConnectionString() + ";Pooling=false");
        await connection.OpenAsync();
        return connection;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await OpenAsync();
        // A durable server copies a database to the real disk, and that takes long on a busy machine.
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    // After a crash it first writes again what was lost, which takes a while on a busy disk.
    private Task WaitUntilReadyAsync() => Eventually.PassesAsync(() => ExecuteAsync("select 1"), TimeSpan.FromMinutes(3));

    private static DockerClientBuilder DockerClient() =>
        TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.Empty);

    // Docker deletes the anonymous volume in the same request as the container. Hundreds of database copies can take
    // longer than the shared Testcontainers client's 100 seconds. Keep the extra time local to this one request.
    internal static DockerClientBuilder SharedCleanupClient() => DockerClient().WithTimeout(TimeSpan.FromMinutes(5));

    private static async Task DockerAsync(params string[] arguments)
    {
        var result = await Process.RunAndCaptureTextAsync("docker", arguments);
        if (result.ExitStatus.ExitCode != 0) throw new InvalidOperationException($"docker {arguments[0]}: {result.StandardError}");
    }

    /// <summary>
    /// Removes the container. After that it fails when the log of the server holds a token or an invented secret. For the shared server this
    /// is the end of the whole test run.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await using var container = _container;
        if (!_isReady) return;
        _isReady = false;
        try
        {
            Leaks.AssertNone("PostgreSQL log", await LogsAsync(), Leaks.Secrets);
        }
        finally
        {
            if (_shared)
            {
                using var client = SharedCleanupClient().Build();
                await client.Containers.RemoveContainerAsync(container.Id, new ContainerRemoveParameters { Force = true, RemoveVolumes = true });
            }
        }
    }
}
