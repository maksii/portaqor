using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Traverse;

namespace Portaqor.Storage;

/// <summary>Writes the row of this process every 15 seconds. Also the first to notice that a lost database works again.</summary>
internal sealed partial class InstanceService(
    IDatabase database,
    Instance instance,
    PortaqorSettings settings,
    StartupState startup,
    IServiceProvider services,
    TimeProvider time,
    ILogger<InstanceService> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan WhileLost = TimeSpan.FromSeconds(1);

    private bool _isWritten;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!_isWritten) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await using var connection = await database.OpenAsync(limit.Token);
            await using var command = new NpgsqlCommand("UPDATE portaqor.instance SET stopped_at = now() WHERE id = $1", connection)
            {
                Parameters = { new NpgsqlParameter<Guid> { TypedValue = instance.Id } },
            };
            await command.ExecuteNonQueryAsync(limit.Token);
        }
        catch (Exception exception) when (exception is NpgsqlException or PortaqorException or OperationCanceledException)
        {
            // The others see by the age of the row that this process is gone.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await startup.WaitUntilReadyAsync(stoppingToken);
        // Not in the constructor: these modules use the instance themselves.
        string[] types = settings.Workers.Worker
            ? [.. from source in services.GetServices<IWorkSource>()
                  from type in source.Types
                  from version in Enumerable.Range(type.OldestVersion, type.Version - type.OldestVersion + 1)
                  select $"{type.Name}:{version}"]
            : [];
        var dependencies = services.GetServices<IDependencyHealth>().Where(dependency => dependency.IsUsed).ToList();
        while (true)
        {
            try
            {
                await WriteAsync(types, await HealthAsync(dependencies, stoppingToken), stoppingToken);
            }
            catch (PortaqorException)
            {
                // The database has logged it.
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(logger, exception.GetType().Name, (exception as PostgresException)?.SqlState ?? "-");
            }

            await Task.Delay(database.IsAvailable ? Every : WhileLost, time, stoppingToken);
        }
    }

    /// <summary>For the staff page: <c>{"dataverse": {"available": 1, ...}, "postgresql": {...}}</c>.</summary>
    private static async Task<byte[]> HealthAsync(List<IDependencyHealth> dependencies, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        var health = new SortedDictionary<string, SortedDictionary<string, long>>(StringComparer.Ordinal);
        foreach (var dependency in dependencies)
        {
            if (!health.TryGetValue(dependency.Name, out var numbers)) health[dependency.Name] = numbers = new(StringComparer.Ordinal) { ["available"] = 1 };
            if (!await DependencyStates.AskAsync(dependency, limit.Token)) numbers["available"] = 0;
            foreach (var (name, value) in dependency.Usage) numbers[name] = numbers.TryGetValue(name, out var other) ? Math.Max(other, value) : value;
        }

        return JsonSerializer.SerializeToUtf8Bytes(health);
    }

    private async Task WriteAsync(string[] types, byte[] health, CancellationToken cancellationToken)
    {
        string[] roles = [.. new[] { settings.Workers.Api ? "Api" : null, settings.Workers.Worker ? "Worker" : null }.OfType<string>()];
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand("""
                    INSERT INTO portaqor.instance AS i (id, name, version, roles, job_slots, job_types, health)
                    VALUES ($1, $2, $3, $4, $5, $6, $7)
                    ON CONFLICT (id) DO UPDATE SET seen_at = now(), health = excluded.health
                    """)
                {
                    Parameters =
                    {
                        new NpgsqlParameter<Guid> { TypedValue = instance.Id },
                        new NpgsqlParameter<string> { TypedValue = Environment.MachineName },
                        new NpgsqlParameter<string> { TypedValue = ProductVersion.Text },
                        new NpgsqlParameter<string[]> { TypedValue = roles },
                        new NpgsqlParameter<int> { TypedValue = settings.Workers.Count },
                        new NpgsqlParameter<string[]> { TypedValue = types },
                        new NpgsqlParameter<byte[]> { TypedValue = health, NpgsqlDbType = NpgsqlDbType.Jsonb },
                    },
                },
                new NpgsqlBatchCommand("""
                    SELECT coalesce(sum(job_slots), 0)::int AS slots FROM portaqor.instance
                     WHERE stopped_at IS NULL AND seen_at > now() - interval '1 minute'
                    """),
            },
        };
        instance.LivingSlots = (int)(await batch.ExecuteScalarAsync(cancellationToken))!;
        _isWritten = true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The row of this instance could not be written: {Error} {State}")]
    private static partial void LogFailed(ILogger logger, string error, string? state);
}

/// <summary>Version of Portaqor, for staff and for telemetry.</summary>
internal static class ProductVersion
{
    public static string Text { get; } = typeof(ProductVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
}
