using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

/// <summary>Quick databases with the newest schema.</summary>
internal static class Schema
{
    public static Task<string> CreateDatabaseAsync(PostgresFixture postgres) => postgres.CreateDatabaseAsync("schema", MigrateAsync);

    /// <summary>On a server that a test has for itself.</summary>
    public static Task<string> CreateDatabaseAsync(PostgresServer server) => server.CreateDatabaseAsync("schema", MigrateAsync);

    /// <summary>For a template that needs more than the schema.</summary>
    public static async Task MigrateAsync(string connection)
    {
        using var test = new TestDatabase(connection);
        await new Migrator(test.Database, TimeProvider.System).RunAsync(Migration.All, null, _ => { }, TestContext.Current.CancellationToken);
    }

    /// <summary>All tables, without partitions.</summary>
    public static async Task<List<(string Name, bool HasEnvironment)>> TablesAsync(TestDatabase test)
    {
        await using var command = test.Database.Source.CreateCommand("""
            SELECT c.relname::text, EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attname = 'environment')
              FROM pg_class c WHERE c.relnamespace = 'portaqor'::regnamespace AND c.relkind IN ('r', 'p') AND NOT c.relispartition
            """);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var tables = new List<(string, bool)>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken)) tables.Add((reader.GetString(0), reader.GetBoolean(1)));
        return tables;
    }
}
