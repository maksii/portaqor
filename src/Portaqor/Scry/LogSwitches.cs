using Npgsql;
using NpgsqlTypes;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Storage;

namespace Portaqor.Scry;

/// <inheritdoc cref="ILogSwitches"/>
internal sealed class LogSwitches(TimeProvider time, PortaqorSettings settings) : ILogSwitches
{
    private readonly TimeSpan _longest = TimeSpan.FromHours(settings.Diagnostics.MaxDetailHours);

    private volatile ActiveSwitch[] _active = [];

    public bool IsDetailed(CallState call)
    {
        // Nearly always empty, and asked for with every request to Dataverse.
        foreach (var entry in _active)
        {
            if ((entry.Environment is null || entry.Environment == call.Site.Environment.Name) && Fits(entry, call) && time.GetElapsedTime(entry.ReadAt) < entry.Remaining) return true;
        }

        return false;
    }

    public void Add(UnitOfWork work, LogSwitch entry)
    {
        if (entry.Duration <= TimeSpan.Zero || entry.Duration > _longest)
            throw PortaqorException.InvalidField("duration", $"Detailed logging ends after {settings.Diagnostics.MaxDetailHours} hours at the latest.");
        Guid? contact = null;
        if (entry.Kind is LogSwitchKind.Contact)
            contact = Guid.TryParse(entry.Value, out var id) ? id : throw PortaqorException.InvalidField("value", "This is not the ID of a contact.");
        work.Add(
            WorkPhase.Write,
            "INSERT INTO portaqor.log_switch (id, environment, kind, contact_id, value, created_by, expires_at) VALUES ($1, $2, $3, $4, $5, $6, now() + $7) ON CONFLICT (id) DO NOTHING",
            [
                new NpgsqlParameter<Guid> { TypedValue = entry.Id },
                Text(entry.Environment?.Name),
                Text(Name(entry.Kind)),
                new NpgsqlParameter { Value = (object?)contact ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid },
                Text(contact is null ? entry.Value : null),
                Text(entry.By),
                new NpgsqlParameter<TimeSpan> { TypedValue = entry.Duration },
            ]);
        work.Ring(Hints.Log);
    }

    public void End(UnitOfWork work, Guid id)
    {
        work.Add(WorkPhase.Write, "DELETE FROM portaqor.log_switch WHERE id = $1", [new NpgsqlParameter<Guid> { TypedValue = id }]);
        work.Ring(Hints.Log);
    }

    /// <summary>Takes over what the database has now. Each entry ends by itself, also when the database is away by then.</summary>
    internal async Task ReadAsync(IDatabase database, CancellationToken cancellationToken)
    {
        if (_longest == TimeSpan.Zero) return;
        await using var connection = await database.OpenAsync(cancellationToken);
        // Existing switches may have been set under a longer limit.
        await using var command = new NpgsqlCommand("""
            SELECT environment, kind, contact_id, value, least(expires_at, created_at + $1) - now()
              FROM portaqor.log_switch WHERE expires_at > now() AND created_at + $1 > now() ORDER BY created_at
            """, connection);
        command.Parameters.Add(new NpgsqlParameter<TimeSpan> { TypedValue = _longest });
        // Before the question: then an entry can end a little early, and never late.
        var readAt = time.GetTimestamp();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var active = new List<ActiveSwitch>();
        while (await reader.ReadAsync(cancellationToken))
        {
            active.Add(new ActiveSwitch(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                readAt,
                reader.GetTimeSpan(4)));
        }

        _active = [.. active];
    }

    private static bool Fits(ActiveSwitch entry, CallState call) => entry.Kind switch
    {
        "contact" => entry.ContactId == call.Originator.ContactId,
        "operation" => call.Name.StartsWith("operation ", StringComparison.Ordinal) && call.Name.AsSpan("operation ".Length).SequenceEqual(entry.Value),
        // The type of a consumer's job stands in the name of its attempts and of the requests that start it.
        "job" => entry.JobId is { } id ? call.Lease?.JobId == id
            : call.Name == entry.Value || (call.Name.StartsWith("job ", StringComparison.Ordinal) && call.Name.AsSpan("job ".Length).SequenceEqual(entry.Value)),
        _ => false,
    };

    private static string Name(LogSwitchKind kind) => kind switch
    {
        LogSwitchKind.Contact => "contact",
        LogSwitchKind.Operation => "operation",
        _ => "job",
    };

    private static NpgsqlParameter Text(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };

    private sealed record ActiveSwitch(string? Environment, string Kind, Guid? ContactId, string? Value, long ReadAt, TimeSpan Remaining)
    {
        public Guid? JobId { get; } = Guid.TryParse(Value, out var id) ? id : null;
    }
}
