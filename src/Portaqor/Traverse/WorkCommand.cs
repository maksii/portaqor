using System.Globalization;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.Vestige;

namespace Portaqor.Traverse;

/// <summary>
/// <c>work</c>: after a restore the service is paused, and staff decide for each group of unfinished work whether it runs or is thrown away.
/// The paused service takes new work, which a discard must never reach, so it names the time of the restore.
/// </summary>
internal sealed class WorkCommand(IDatabase database, WorkUnits units, IAuditTrail audit, SiteRegistry sites, TimeProvider time) : IPortaqorCommand
{
    private const int Batch = 1000;

    private const string List = """
        SELECT environment, site, job_type, state, released, count(*) AS jobs, min(created_at) AS oldest, max(created_at) AS newest
          FROM portaqor.job WHERE finished_at IS NULL GROUP BY 1, 2, 3, 4, 5 ORDER BY 1, 2, 3, 4, 5
        """;

    /// <summary>$1 environment, $2 site, $3 type, $4 who. At most 1,000 jobs; returns their number.</summary>
    private const string Release = """
        WITH j AS (
            UPDATE portaqor.job SET released = true
             WHERE id = ANY (ARRAY(
                SELECT id FROM portaqor.job
                 WHERE finished_at IS NULL AND NOT released AND environment = $1 AND site = $2 AND job_type = $3
                 ORDER BY id LIMIT 1000 FOR NO KEY UPDATE))
         RETURNING id, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail)
            SELECT id, 'released', attempt, jsonb_build_object('by', $4::text) FROM j
        )
        SELECT count(*) FROM j
        """;

    /// <summary>The same parameters and answer, and $5: only work that was accepted before this time.</summary>
    private const string Discard = $"""
        WITH j AS (
            UPDATE portaqor.job
               SET state = 'cancelled', finished_at = clock_timestamp(), lease_until = NULL, wait_name = NULL, wait_deadline = NULL,
                   error_code = 'discarded_after_restore', cancel_requested_at = clock_timestamp(), cancel_requested_by = $4,
                   cancel_closed_at = NULL,
                   revision = revision + 1
             WHERE id = ANY (ARRAY(
                SELECT id FROM portaqor.job
                 WHERE finished_at IS NULL AND NOT released AND environment = $1 AND site = $2 AND job_type = $3 AND created_at < $5
                 ORDER BY id LIMIT 1000 FOR NO KEY UPDATE))
         RETURNING id, environment, site, job_type, contact_id, state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail)
            SELECT id, 'cancelled', attempt, jsonb_build_object('by', $4::text, 'reason', 'discarded_after_restore') FROM j
        ), file AS (
            UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE job_id IN (SELECT id FROM j)
        ), told AS (
            {JobSql.Event}
        )
        SELECT count(*) FROM j
        """;

    public string Name => "work";

    public IReadOnlyList<string> Usage { get; } =
    [
        "work list                                     unfinished work by group",
        "work release --site NAME --type TYPE          let a group run although the service is paused",
        "work discard --site NAME --type TYPE --before TIME",
        "                                              end what a group had before TIME without running it",
    ];

    public Task<int> RunAsync(IReadOnlyList<string> arguments, TextWriter output, CancellationToken cancellationToken) => arguments.ToArray() switch
    {
        ["list"] => ListAsync(output, cancellationToken),
        ["release", .. var group] => ChangeAsync("release", Release, ReadGroup(group, isBounded: false), output, cancellationToken),
        ["discard", .. var group] => ChangeAsync("discard", Discard, ReadGroup(group, isBounded: true), output, cancellationToken),
        _ => throw new CommandUsageException("Say what to do with the work: list, release or discard."),
    };

    private (SiteRuntime Site, string Type, DateTimeOffset? Before) ReadGroup(string[] arguments, bool isBounded)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < arguments.Length; index += 2)
        {
            if ((arguments[index] is not ("--site" or "--type") && !(isBounded && arguments[index] == "--before")) || index + 1 == arguments.Length
                || !values.TryAdd(arguments[index], arguments[index + 1]))
                throw new CommandUsageException($"'{arguments[index]}' is not understood.");
        }

        if (!values.TryGetValue("--site", out var name) || !values.TryGetValue("--type", out var type)) throw new CommandUsageException("--site and --type are required.");
        var site = sites.Find(name) ?? throw new CommandUsageException($"There is no site '{name}' in the configuration.");
        if (!isBounded) return (site, type, null);
        if (!values.TryGetValue("--before", out var text) || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var before))
            throw new CommandUsageException("--before is required: the time when the instances were stopped for the restore, such as 2026-05-01T14:30:00Z. A time without an offset is UTC.");
        // A time to come would reach the work that the paused service accepts.
        if (before > time.GetUtcNow()) throw new CommandUsageException($"--before {before:u} is still to come.");
        return (site, type, before);
    }

    private async Task<int> ListAsync(TextWriter output, CancellationToken cancellationToken)
    {
        var groups = await database.QueryAsync(List, [], reader =>
            $"{reader.GetString(0)}/{reader.GetString(1)}  {reader.GetString(2)}  {reader.GetString(3)}{(reader.GetBoolean(4) ? ", released" : "")}  {reader.GetInt64(5)} jobs, "
            + $"{reader.GetFieldValue<DateTimeOffset>(6):u} to {reader.GetFieldValue<DateTimeOffset>(7):u}", cancellationToken);
        if (groups.Count == 0) await output.WriteLineAsync("There is no unfinished work.".AsMemory(), cancellationToken);
        foreach (var group in groups) await output.WriteLineAsync(group.AsMemory(), cancellationToken);
        return 0;
    }

    private async Task<int> ChangeAsync(
        string action, string sql, (SiteRuntime Site, string Type, DateTimeOffset? Before) group, TextWriter output, CancellationToken cancellationToken)
    {
        var (site, type, before) = group;
        var entry = AuditEntry.ForCommand(site.Environment.Name, site.Name, $"work {action} {type}");
        long total = 0;
        long count;
        NpgsqlParameter[] parameters = [DbValue.Of(site.Environment.Name), DbValue.Of(site.Name), DbValue.Of(type), DbValue.Of("command")];
        if (before is { } bound) parameters = [.. parameters, DbValue.Of(bound)];
        do
        {
            count = 0;
            var work = units.Begin();
            work.Add(WorkPhase.JobRow, sql, parameters, async (reader, token) =>
            {
                await reader.ReadAsync(token);
                count = reader.GetInt64(0);
            });
            // Each batch adds the same entry, which is stored once.
            audit.AddComplete(work, entry, AuditOutcome.Succeeded, []);
            work.Ring(Hints.Job);
            work.Ring(Hints.Event);
            await work.CommitAsync(cancellationToken);
            total += count;
        }
        while (count == Batch);
        await output.WriteLineAsync($"{total} jobs of type {type} on {site.Environment.Name}/{site.Name}: {(action == "release" ? "released" : "discarded")}.".AsMemory(), cancellationToken);
        return 0;
    }
}
