using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Echo;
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
            // Its last requests still count on the overview of the others.
            await using var command = new NpgsqlCommand("UPDATE portaqor.instance SET stopped_at = now(), activity = $2 WHERE id = $1", connection)
            {
                Parameters = { new NpgsqlParameter<Guid> { TypedValue = instance.Id }, new NpgsqlParameter<byte[]> { TypedValue = Activity(), NpgsqlDbType = NpgsqlDbType.Jsonb } },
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
        var registrations = services.GetRequiredService<Registrations>();
        string[] singles = settings.Workers.Worker ? [.. registrations.Jobs.Values.Where(job => job.SingleKey is not null).Select(job => job.Name)] : [];
        string[] locked = settings.Workers.Worker ? [.. registrations.Jobs.Values.Where(job => job.Exclusive is not null).Select(job => job.Name)] : [];
        string[] ended = [.. registrations.StoredJobs.Where(job => job.HasEndWork).Select(job => job.Name)];
        string[] protectedEnds = [.. from job in registrations.StoredJobs
                                    where job.OnEnded is not null
                                    from outcome in Enum.GetValues<JobEnd>()
                                    where job.LocksCleanup(outcome)
                                    select $"{job.Name}:{JsonNamingPolicy.SnakeCaseLower.ConvertName(outcome.ToString())}"];
        var announces = PresenceSweep.Announcing(registrations);
        var dependencies = services.GetServices<IDependencyHealth>().Where(dependency => dependency.IsUsed).ToList();
        while (true)
        {
            try
            {
                await WriteAsync(types, singles, locked, ended, protectedEnds, announces, await HealthAsync(dependencies, stoppingToken), stoppingToken);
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

    /// <summary>For the staff page: <c>{"live": {...}, "requests": {...}, "services": {...}}</c>.</summary>
    private byte[] Activity() => JsonSerializer.SerializeToUtf8Bytes(
        services.GetServices<IInstanceActivity>().ToDictionary(part => part.Name, part => part.Read(), StringComparer.Ordinal), JsonSerializerOptions.Web);

    private async Task WriteAsync(string[] types, string[] singles, string[] locked, string[] ended, string[] protectedEnds, string[] announces, byte[] health, CancellationToken cancellationToken)
    {
        string[] roles = [.. new[] { settings.Workers.Api ? "Api" : null, settings.Workers.Worker ? "Worker" : null }.OfType<string>()];
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand("""
                    INSERT INTO portaqor.instance AS i (id, name, version, roles, job_slots, job_types, health, host_version, activity, single_types, announces, ended_types, lock_types, lock_end_states)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
                    ON CONFLICT (id) DO UPDATE SET seen_at = now(), health = excluded.health, activity = excluded.activity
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
                        new NpgsqlParameter { Value = (object?)ProductVersion.Host ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text },
                        new NpgsqlParameter<byte[]> { TypedValue = Activity(), NpgsqlDbType = NpgsqlDbType.Jsonb },
                        new NpgsqlParameter<string[]> { TypedValue = singles },
                        new NpgsqlParameter<string[]> { TypedValue = announces },
                        new NpgsqlParameter<string[]> { TypedValue = ended },
                        new NpgsqlParameter<string[]> { TypedValue = locked },
                        new NpgsqlParameter<string[]> { TypedValue = protectedEnds },
                    },
                },
                // Only an instance that answers pages holds their presence.
                new NpgsqlBatchCommand("""
                    WITH living AS (
                        SELECT job_slots, roles, announces FROM portaqor.instance WHERE stopped_at IS NULL AND seen_at > now() - interval '1 minute'
                    )
                    SELECT coalesce((SELECT sum(job_slots) FROM living), 0)::int AS slots,
                           ARRAY(SELECT scope FROM unnest($1::text[]) AS a (scope)
                                  WHERE EXISTS (SELECT 1 FROM living WHERE 'Api' = ANY (roles) AND NOT scope = ANY (announces))) AS silent
                    """) { Parameters = { new NpgsqlParameter<string[]> { TypedValue = announces } } },
            },
        };
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        instance.LivingSlots = reader.GetInt32(0);
        instance.SilentScopes = reader.GetFieldValue<string[]>(1);
        // The last row can arrive before PostgreSQL commits the batch. Consume the completion before unblocking jobs and routing.
        await reader.NextResultAsync(cancellationToken);
        _isWritten = true;
        instance.SetAnnounced();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The row of this instance could not be written: {Error} {State}")]
    private static partial void LogFailed(ILogger logger, string error, string? state);
}

/// <summary>Version of Portaqor, for staff and for telemetry.</summary>
internal static class ProductVersion
{
    public static string Text { get; } = typeof(ProductVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    /// <summary>Of the application that uses Portaqor. During a rollout it tells two builds with one version of Portaqor apart.</summary>
    public static string? Host { get; } = Of(Assembly.GetEntryAssembly());

    internal static string? Of(Assembly? host) =>
        (host?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? host?.GetName().Version?.ToString()) is { Length: > 0 } version ? version[..Math.Min(version.Length, 200)] : null;
}
