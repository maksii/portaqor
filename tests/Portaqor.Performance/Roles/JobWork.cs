using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Portaqor.Performance.Roles;

/// <summary>The jobs that the job scenarios start, and two switches of the instance that only they use.</summary>
internal static class JobWork
{
    /// <summary>Rows that one call of the bulk job writes: four bulk messages of 100 rows, which Portaqor sends at once.</summary>
    public const int RowsOfCall = 400;

    /// <summary>
    /// With <c>Perf:RecordStarts</c>, the job <c>tick</c> notes by the clock of the database when its handler started. The note does not wait for
    /// the disk, so it does not add a flush of its own to every job.
    /// </summary>
    public static NpgsqlDataSource? Recorder(IConfiguration configuration) =>
        configuration.GetValue<bool>("Perf:RecordStarts")
            ? NpgsqlDataSource.Create(configuration.GetConnectionString("Portaqor") + ";Options=-c synchronous_commit=off")
            : null;

    /// <summary>With <c>Perf:NoListener</c> the instance hears nothing from the others: it finds their work when it asks the database.</summary>
    public static void Configure(WebApplicationBuilder builder)
    {
        if (!builder.Configuration.GetValue<bool>("Perf:NoListener")) return;
        foreach (var service in builder.Services.Where(service => service.ImplementationType?.Name == "ChangeListener").ToList())
            builder.Services.Remove(service);
    }

    public static void Register(PortaqorBuilder p, NpgsqlDataSource? starts)
    {
        p.Job<WorkInput, None>("tick").WithoutRecord("load").Allow(Rule.SignedIn()).StartableByPages().Handle(async (context, input, cancellationToken) =>
        {
            if (starts is not null)
            {
                await using var command = starts.CreateCommand("INSERT INTO perf.started (job_id) VALUES ($1)");
                command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = context.JobId });
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            if (input.Milliseconds > 0) await Task.Delay(input.Milliseconds, cancellationToken);
            return None.Value;
        });

        // Updates rows that the fake Dataverse has, so that the tables do not grow with the length of the run.
        p.Job<BulkInput, BulkRows>("bulk").WithoutRecord("load").Allow(Rule.SignedIn()).StartableByPages().Handle(async (context, input, cancellationToken) =>
        {
            var dataverse = context.AsApplication("performance lab bulk job");
            var payload = new { perf_payload = new string('y', input.Payload) };
            var clock = Stopwatch.StartNew();
            long next = 0, written = 0, failed = 0;
            await Task.WhenAll(Enumerable.Range(0, input.Calls).Select(async _ =>
            {
                while (input.Seconds > 0 ? clock.Elapsed.TotalSeconds < input.Seconds : Volatile.Read(ref next) < input.Rows)
                {
                    var first = Interlocked.Add(ref next, RowsOfCall) - RowsOfCall;
                    var rows = Enumerable.Range(0, RowsOfCall).Select(i => new RowUpdate(input.Row(first + i), payload)).ToList();
                    var result = await dataverse.UpdateManyAsync(World.Table, rows, cancellationToken);
                    Interlocked.Add(ref written, rows.Count - result.Failures.Count);
                    Interlocked.Add(ref failed, result.Failures.Count);
                }
            }));
            return new BulkRows(written, failed);
        });
    }
}

/// <param name="Rows">How many updates, when <paramref name="Seconds"/> is 0.</param>
/// <param name="Seconds">How long to go on, or 0.</param>
/// <param name="Calls">Calls of <c>UpdateManyAsync</c> at once.</param>
/// <param name="Contacts">Of the world, to name its rows.</param>
/// <param name="Items">Rows of each contact.</param>
/// <param name="Payload">Characters of the new value.</param>
internal sealed record BulkInput(long Rows, int Seconds, int Calls, int Contacts, int Items, int Payload)
{
    /// <summary>The rows in turn. One call never names a row twice when the world has at least as many rows as a call.</summary>
    public Guid Row(long number) => World.Item((int)(number % Contacts), (int)(number / Contacts % Items));
}

internal sealed record BulkRows(long Written, long Failed);
