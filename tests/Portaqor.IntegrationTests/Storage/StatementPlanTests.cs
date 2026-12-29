using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Portaqor.Admin;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

/// <summary>
/// No statement may read a whole table that grows with history. Every text of the product's assemblies that is a statement is explained with
/// sequential scans penalized, so what still reads all of such a table, or of a whole index of it, has no index to use. A new statement is checked
/// without a change here. A list that stops at a limit may walk an index in its order, when it drops no row on the way.
/// </summary>
public sealed partial class StatementPlanTests(PostgresFixture postgres)
{
    private static readonly string[] Growing =
        [
            "job", "job_step", "job_input", "job_timeline", "audit_entry", "event", "webhook_delivery", "incoming_event", "request_key", "request_problem",
            "log_entry", "schedule_run", "notification", "notification_receipt", "created_row",
        ];

    /// <summary>The start of a statement that may read a whole table, and why.</summary>
    private static readonly string[] MayReadAll =
    [
        // Erasure, a command for one contact now and then. Events live ten minutes, and have no index for this on purpose.
        "DELETE FROM portaqor.event\n WHERE environment = $1 AND (contact_id = $2",
        // Staff page. Events live ten minutes.
        "SELECT environment, site, kind, count(*) AS events",
        // After a restore: every event of the history before is removed.
        "WITH d AS (\n    UPDATE portaqor.deployment",
        // Staff page. Only rows without an event name are dropped on the way, which are the few that remember a content or a signature.
        "SELECT i.job_id, i.environment, i.site, i.caller, i.event,",
        // The command "work list", after a restore.
        "SELECT environment, site, job_type, state, released, count(*) AS jobs",
    ];

    /// <summary>The start of a statement whose numbered values PostgreSQL cannot tell the type of by itself, as the product does with each value.</summary>
    private static readonly (string Start, string Types)[] Typed =
    [
        ("INSERT INTO portaqor.request_problem", "uuid[],interval[],text[],text[],text[],text[],uuid[],text[],text[],smallint[],text[],text[],text[],uuid[],int[],jsonb[],text[],text[]"),
        ("INSERT INTO portaqor.log_entry (at, environment", "interval[],text[],text[],uuid[],text[],uuid[],int[],smallint[],text[],int[],text[],text[],text[],text[]"),
        ("SELECT array_agg(format('ALTER ROLE", "text,text[]"),
        ("UPDATE portaqor.temporary_file SET size_bytes = $2", "uuid,bigint,bytea"),
    ];

    [Fact]
    public async Task No_statement_reads_a_whole_table_that_grows_with_history()
    {
        var token = TestContext.Current.CancellationToken;
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        for (var i = 0; i < 100; i++) await SampleRows.InsertAsync(test, "main", Guid.NewGuid(), "x" + i);
        // Values that are one and the same in every row would make an index look useless.
        await test.ExecuteAsync("UPDATE portaqor.audit_entry SET reference = id::text");
        await test.ExecuteAsync("VACUUM ANALYZE");
        var statements = Statements(typeof(UnitOfWork).Assembly).Concat(Statements(typeof(AdminQueries).Assembly))
            .Concat(TableRetention.Tables.Select(table => new TableRetention(null!, null!, table).Statement))
            .Distinct().ToList();
        // The code puts these together, so the assembly has only their beginnings.
        var lists = new[] { new ListFilter(), new ListFilter { Site = "customers" }, new ListFilter { Work = ["job import"], NotWork = ["job import"] } }
            .SelectMany(AdminQueries.Lists).Select(Plain).Distinct().ToList();
        Assert.Equal(4, statements.RemoveAll(statement => lists.Any(list => list.StartsWith(statement, StringComparison.Ordinal))));
        statements.AddRange(lists);
        // Fewer would mean that the search for statements no longer works.
        Assert.True(statements.Count > 120, $"Only {statements.Count} statements were found.");

        // Not the usual pool: its own prepared statements would not survive DEALLOCATE.
        // A partial index holds only the rows that are asked about, so reading all of it is no fault.
        var partial = ((string[])(await test.ScalarAsync("SELECT array_agg(indexrelid::regclass::text) FROM pg_index WHERE indpred IS NOT NULL"))!)
            .Select(name => name.Replace("portaqor.", "", StringComparison.Ordinal)).ToHashSet();
        await using var connection = await test.Database.Unprepared.OpenConnectionAsync(token);
        await RunAsync(connection, "SET enable_seqscan = off; SET enable_hashjoin = off; SET enable_mergejoin = off", token);
        var problems = new List<string>();
        foreach (var statement in statements)
        {
            // Parts that the code puts together while it runs. None of the finished statements reads a table that grows.
            if (statement.EndsWith('(') || statement.EndsWith('.') || statement.EndsWith("FROM", StringComparison.Ordinal) || statement.EndsWith("IS NOT FALSE", StringComparison.Ordinal)) continue;
            string plan;
            try
            {
                plan = await ExplainAsync(connection, statement, token);
            }
            catch (PostgresException exception)
            {
                problems.Add($"Cannot be explained: {exception.SqlState} {exception.MessageText}\n{statement}");
                continue;
            }

            using var document = JsonDocument.Parse(plan, new JsonDocumentOptions { MaxDepth = 500 });
            var whole = ReadWhole(document.RootElement[0].GetProperty("Plan"), partial, isLimited: false).Distinct().ToArray();
            // The occasional contact export searches ten minutes of topics and recipient lists. Keep the two event indexes
            // dedicated to live delivery and retention. Only this exact statement may scan the event table for an export.
            if (whole is ["event"] && statement == ContactData.EventExport.ReplaceLineEndings("\n")) continue;
            if (whole.Length > 0 && !MayReadAll.Any(start => Flat(statement).StartsWith(Flat(start), StringComparison.Ordinal)))
                problems.Add($"Reads a whole table: {string.Join(", ", whole)}\n{statement}");
        }

        Assert.True(problems.Count == 0, string.Join("\n\n", problems));
    }

    private static async Task<string> ExplainAsync(NpgsqlConnection connection, string statement, CancellationToken token)
    {
        await RunAsync(connection, "DEALLOCATE ALL", token);
        var types = Typed.FirstOrDefault(typed => Flat(statement).StartsWith(typed.Start, StringComparison.Ordinal)).Types;
        // A value that is added to a time is a duration.
        await RunAsync(connection, $"PREPARE checked{(types is null ? "" : $"({types})")} AS {Duration().Replace(statement, "$0::interval")}", token);
        await using var count = new NpgsqlCommand("SELECT cardinality(parameter_types) FROM pg_prepared_statements WHERE name = 'checked'", connection);
        var parameters = (int)(await count.ExecuteScalarAsync(token))!;
        // The lists of the staff page are planned for their values, as the product says: without any filter, one page.
        var isList = statement.Contains("::uuid IS NULL OR", StringComparison.Ordinal);
        await RunAsync(connection, $"SET plan_cache_mode = {(isList ? "force_custom_plan" : "force_generic_plan")}", token);
        var values = parameters == 0 ? "" : $"({string.Join(", ", Enumerable.Range(1, parameters).Select(number => !isList ? "NULL" : number switch
        {
            2 => "51",
            // Only a filter that names a site alone has this part.
            4 when statement.Contains("WITH RECURSIVE e", StringComparison.Ordinal) => "'customers'",
            8 when parameters == 8 && statement.Contains("boolean", StringComparison.Ordinal) => "false",
            _ => "NULL",
        }))})";
        await using var explain = new NpgsqlCommand($"EXPLAIN (FORMAT JSON) EXECUTE checked{values}", connection);
        return (string)(await explain.ExecuteScalarAsync(token))!;
    }

    private static async Task RunAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    private static List<string> Statements(Assembly assembly)
    {
        using var file = new PEReader(File.OpenRead(assembly.Location));
        var metadata = file.GetMetadataReader();
        var texts = new List<string>();
        for (var handle = MetadataTokens.UserStringHandle(1); !handle.IsNil; handle = metadata.GetNextHandle(handle))
        {
            var text = Plain(metadata.GetUserString(handle));
            if (Start().IsMatch(text)) texts.Add(text);
        }

        return texts;
    }

    private static string Plain(string statement) => Comment().Replace(statement.ReplaceLineEndings("\n"), "").Trim();

    private static string Flat(string text) => Space().Replace(text, " ");

    /// <summary>The growing tables that a plan reads from end to end.</summary>
    private static IEnumerable<string> ReadWhole(JsonElement node, HashSet<string> partial, bool isLimited)
    {
        var type = node.GetProperty("Node Type").GetString()!;
        if (node.TryGetProperty("Relation Name", out var relation) && Growing.Contains(relation.GetString())
            && (type is "Seq Scan" || type.StartsWith("Index", StringComparison.Ordinal) && !node.TryGetProperty("Index Cond", out _) && !(isLimited && !node.TryGetProperty("Filter", out _))
                && !partial.Contains(node.GetProperty("Index Name").GetString()!)))
            yield return relation.GetString()!;
        if (!node.TryGetProperty("Plans", out var plans)) yield break;
        // A limit stops the walk through an index, unless something between has to read all of it first.
        var passes = type is "Limit" || isLimited && type is "LockRows" or "Result" or "Subquery Scan";
        foreach (var child in plans.EnumerateArray())
        {
            // Of a nested loop only the outer side is walked once and in order.
            var limited = passes || isLimited && type is "Nested Loop" && child.GetProperty("Parent Relationship").GetString() == "Outer";
            foreach (var name in ReadWhole(child, partial, limited)) yield return name;
        }
    }

    [GeneratedRegex(@"^\(?\s*(SELECT|WITH|INSERT INTO|UPDATE|DELETE FROM)\s")]
    private static partial Regex Start();

    [GeneratedRegex(@"^\s*--.*$", RegexOptions.Multiline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"(?<=(now\(\)|clock_timestamp\(\)) [+-] )\$\d+(?!\d|::)")]
    private static partial Regex Duration();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
}
