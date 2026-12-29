using Npgsql;
using NpgsqlTypes;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Storage;
using Portaqor.Vestige;

namespace Portaqor.Admin;

/// <summary>Audit entries about staff that belong to no change of a job or receiver: who came in, who was refused and who left. Singleton.</summary>
internal sealed class StaffAudit(WorkUnits units, IAuditTrail audit, SiteRegistry sites)
{
    public const string SignIn = "staff sign_in";

    public const string SignOut = "staff sign_out";

    public static string RoleName(StaffRole role) => role is StaffRole.Admin ? "Portaqor Admin" : "Portaqor Viewer";

    /// <summary>One complete entry of its own. An entry too many does no harm, so an unknown commit is sent again.</summary>
    public async Task AddAsync(string work, Guid objectId, StaffRole? role, string outcome, IReadOnlyList<string> notes, CancellationToken cancellationToken)
    {
        var unit = units.Begin();
        var entry = new AuditEntry
        {
            Id = Guid.CreateVersion7(), Environment = sites.Primary.Name, Site = null, OriginatorKind = "staff", OriginatorName = objectId.ToString("D"), Work = work,
            Roles = role is { } known ? [RoleName(known)] : [], Reference = Reference.New(),
        };
        audit.AddComplete(unit, entry, outcome, notes);
        unit.VerifyWith((connection, token) => IsStoredAsync(connection, entry.Id, token));
        await unit.CommitAsync(cancellationToken);
    }

    public static async Task<bool> IsStoredAsync(NpgsqlConnection connection, Guid entry, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM portaqor.audit_entry WHERE id = $1)", connection)
        {
            Parameters = { new() { Value = entry, NpgsqlDbType = NpgsqlDbType.Uuid } },
        };
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
}
