using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Npgsql;

namespace Portaqor.Storage;

/// <summary>
/// The keys of ASP.NET Core Data Protection, shared by all instances. Whoever may read this table can use them, so a host that wants more adds one of the
/// standard <c>ProtectKeysWith…</c> methods.
/// </summary>
/// <remarks>The interface has no asynchronous form. It is used with the first page token, then once a day and every 90 days for a new key.</remarks>
internal sealed class ProtectionKeyStore(IDatabase database) : IXmlRepository
{
    private const int Seconds = 10;

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var connection = database.Source.OpenConnection();
        using var command = new NpgsqlCommand("SELECT xml FROM portaqor.protection_key ORDER BY created_at, id", connection) { CommandTimeout = Seconds };
        using var reader = command.ExecuteReader();
        var elements = new List<XElement>();
        while (reader.Read()) elements.Add(XElement.Parse(reader.GetString(0)));
        return elements;
    }

    /// <remarks>
    /// Instances that start together on an empty table would each make a key, and learn of the others a day later. The first one wins. Data Protection
    /// reads all keys after storing one, so the others use its key.
    /// </remarks>
    public void StoreElement(XElement element, string friendlyName)
    {
        using var connection = database.Source.OpenConnection();
        using var batch = new NpgsqlBatch(connection)
        {
            Timeout = Seconds,
            BatchCommands =
            {
                new NpgsqlBatchCommand($"SELECT pg_advisory_xact_lock({AdvisoryLocks.Space}, {AdvisoryLocks.ProtectionKey})"),
                new NpgsqlBatchCommand("""
                    INSERT INTO portaqor.protection_key (id, name, xml)
                    SELECT $1, $2, $3
                     WHERE NOT ($4 AND EXISTS (SELECT 1 FROM portaqor.protection_key WHERE name LIKE 'key-%' AND created_at > now() - interval '1 minute'))
                    ON CONFLICT (name) DO NOTHING
                    """)
                {
                    Parameters =
                    {
                        new NpgsqlParameter<Guid> { TypedValue = Guid.CreateVersion7() },
                        new NpgsqlParameter<string> { TypedValue = friendlyName },
                        new NpgsqlParameter<string> { TypedValue = element.ToString(SaveOptions.DisableFormatting) },
                        // The other elements are revocations.
                        new NpgsqlParameter<bool> { TypedValue = friendlyName.StartsWith("key-", StringComparison.Ordinal) },
                    },
                },
            },
        };
        batch.ExecuteNonQuery();
    }
}
