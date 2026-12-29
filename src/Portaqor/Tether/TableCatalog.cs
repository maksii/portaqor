using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Text.Json;
using Portaqor.Configuration;

namespace Portaqor.Tether;

/// <summary>Reads the metadata of tables and keeps it for an hour, so that a new column or relationship is found without a restart.</summary>
internal sealed class TableCatalog(DataverseClient client, TimeProvider time) : ITableCatalog
{
    private const string Crm = "Microsoft.Dynamics.CRM.";
    private const string Relationship =
        "$select=SchemaName,ReferencingEntity,ReferencingAttribute,ReferencedEntity,ReferencedAttribute,ReferencingEntityNavigationPropertyName,IsHierarchical,CascadeConfiguration";

    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);

    /// <summary>A missing table can appear with the next import of a solution.</summary>
    private static readonly TimeSpan MaxAgeOfNothing = TimeSpan.FromSeconds(10);

    /// <summary>
    /// For one request of <see cref="WarmAsync"/>. Dataverse works on the parts of a batch one after the other, and the metadata of one table can have a
    /// megabyte. So a batch saves the way there and back for a few tables, and the rest of the speed comes from several batches at once.
    /// </summary>
    internal const int TablesPerBatch = 8;

    private const int PartsPerTable = 3;

    private readonly ConcurrentDictionary<(EnvironmentRuntime, string), Entry> _tables = new();

    public ValueTask<TableInfo?> FindAsync(EnvironmentRuntime environment, string table, CancellationToken cancellationToken)
    {
        // The name becomes a part of an address.
        if (!Names.IsColumn(table)) return default;
        var entry = _tables.GetOrAdd((environment, table), static _ => new Entry());
        return FreshAnswer(entry, table) is { } known ? new(known.Table) : ReadAsync(entry, environment, table, cancellationToken);
    }

    public async Task WarmAsync(EnvironmentRuntime environment, IEnumerable<string> tables, CancellationToken cancellationToken)
    {
        var loads = new List<Load>();
        var needed = new List<Task>();
        foreach (var table in tables.Distinct(StringComparer.Ordinal).Where(Names.IsColumn))
        {
            var entry = _tables.GetOrAdd((environment, table), static _ => new Entry());
            if (FreshAnswer(entry, table) is not null) continue;
            lock (entry)
            {
                if (!IsJoinable(entry))
                {
                    var load = new Load(entry, table);
                    entry.LoadingSince = time.GetTimestamp();
                    entry.Loading = load.Done.Task;
                    loads.Add(load);
                }

                // What was known stays in use, so nobody waits for its renewal.
                if (entry.Answer is not { Table: not null }) needed.Add(entry.Loading!);
            }
        }

        foreach (var batch in loads.Chunk(TablesPerBatch)) _ = LoadAsync(environment, batch);
        // Whoever gives up must not end the question for the others.
        await Task.WhenAll(needed).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private Answer? FreshAnswer(Entry entry, string table) =>
        // Every read of a portal asks for the website tables of both data models, every half minute, and they arrive only with the solution of
        // Power Pages. Asked again each time, the absent one would be a tenth of what 10,000 idle pages may cost.
        entry.Answer is { } known && time.GetElapsedTime(known.At) < (known.Table is null && table is not ("powerpagesite" or "adx_website") ? MaxAgeOfNothing : MaxAge) ? known : null;

    private bool IsJoinable(Entry entry) => entry.Loading is not null && time.GetElapsedTime(entry.LoadingSince) <= DataverseClient.JoinedFor;

    private async ValueTask<TableInfo?> ReadAsync(Entry entry, EnvironmentRuntime environment, string table, CancellationToken cancellationToken)
    {
        Task<TableInfo?> loading;
        lock (entry)
        {
            if (!IsJoinable(entry))
            {
                entry.LoadingSince = time.GetTimestamp();
                entry.Loading = LoadAsync(entry, environment, table);
            }

            loading = entry.Loading!;
        }

        if (entry.Answer is { Table: { } old })
        {
            // What was known stays in use until the new answer is there, also during an outage.
            _ = loading.ContinueWith(static failed => failed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return old;
        }

        // Whoever gives up must not end the question for the others.
        return await loading.WaitAsync(cancellationToken);
    }

    private async Task<TableInfo?> LoadAsync(Entry entry, EnvironmentRuntime environment, string table)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            var found = await AskAsync(environment, table);
            entry.Answer = new Answer(found, time.GetTimestamp());
            return found;
        }
        finally
        {
            lock (entry) entry.Loading = null;
        }
    }

    /// <summary>Never throws. Every load ends, in whatever way, or somebody would wait for ever.</summary>
    private async Task LoadAsync(EnvironmentRuntime environment, Load[] loads)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var alone = new List<Load>();
        try
        {
            var request = DataverseRequest.Batch([.. loads.SelectMany(load => Questions(load.Table))], continueOnError: true);
            using var answer = await client.SendAsync(DataverseSender.For(environment, DataversePurpose.Pages), request, CancellationToken.None);
            for (var i = 0; i < loads.Length; i++)
            {
                var parts = answer.Parts.Skip(i * PartsPerTable).Take(PartsPerTable).ToList();
                try
                {
                    if (parts.Select(part => part.Problem).FirstOrDefault(problem => problem is not null) is not { } failed) End(loads[i], Read(parts, loads[i].Table));
                    else if (failed is { Status: HttpStatusCode.NotFound, ErrorNumber: not null }) End(loads[i], null);
                    // One table must not decide about the others, and alone it is asked again as often as every other question.
                    else alone.Add(loads[i]);
                }
                catch (Exception exception)
                {
                    Fail(loads[i], exception);
                }
            }
        }
        catch (PortaqorException exception) when (exception.Code is not ErrorCode.Unavailable)
        {
            // Something in front of Dataverse can refuse the size of a batch.
            alone.AddRange(loads);
        }
        catch (Exception exception)
        {
            foreach (var load in loads) Fail(load, exception);
        }

        await Task.WhenAll(alone.Select(async load =>
        {
            try
            {
                End(load, await AskAsync(environment, load.Table));
            }
            catch (Exception exception)
            {
                Fail(load, exception);
            }
        }));
    }

    private void End(Load load, TableInfo? found)
    {
        load.Entry.Answer = new Answer(found, time.GetTimestamp());
        Leave(load);
        load.Done.TrySetResult(found);
    }

    private static void Fail(Load load, Exception exception)
    {
        Leave(load);
        load.Done.TrySetException(exception);
        // Perhaps nobody waits for it.
        _ = load.Done.Task.Exception;
    }

    private static void Leave(Load load)
    {
        lock (load.Entry)
        {
            if (load.Entry.Loading == load.Done.Task) load.Entry.Loading = null;
        }
    }

    /// <summary>The parts for one table. Their number is <see cref="PartsPerTable"/>.</summary>
    private static DataverseRequest[] Questions(string table)
    {
        var address = $"EntityDefinitions(LogicalName='{table}')";
        // Targets and the kind of a date belong to derived types, which can only be asked for separately.
        return
        [
            DataverseRequest.Get(
                $"{address}?$select=LogicalName,EntitySetName,PrimaryIdAttribute,PrimaryNameAttribute,ObjectTypeCode,TableType,ChangeTrackingEnabled,IsOptimisticConcurrencyEnabled,IsActivity,Privileges"
                + "&$expand=Attributes($select=LogicalName,AttributeType,AttributeTypeName,AttributeOf,IsValidForRead,IsValidForCreate,IsValidForUpdate,IsSecured),"
                + $"Keys($select=KeyAttributes),ManyToOneRelationships({Relationship}),OneToManyRelationships({Relationship}),"
                + "ManyToManyRelationships($select=SchemaName,IntersectEntityName,Entity1LogicalName,Entity1IntersectAttribute,Entity1NavigationPropertyName,"
                + "Entity2LogicalName,Entity2IntersectAttribute,Entity2NavigationPropertyName)",
                table),
            DataverseRequest.Get($"{address}/Attributes/{Crm}LookupAttributeMetadata?$select=LogicalName,Targets", table),
            DataverseRequest.Get($"{address}/Attributes/{Crm}DateTimeAttributeMetadata?$select=LogicalName,DateTimeBehavior", table),
        ];
    }

    private async Task<TableInfo?> AskAsync(EnvironmentRuntime environment, string table)
    {
        try
        {
            using var answer = await client.SendAsync(DataverseSender.For(environment, DataversePurpose.Pages), DataverseRequest.Batch(Questions(table)), CancellationToken.None);
            return Read(answer.Parts, table);
        }
        catch (PortaqorException exception) when (exception.InnerException is DataverseException { Status: HttpStatusCode.NotFound, Code: not null })
        {
            return null;
        }
    }

    private static TableInfo Read(IReadOnlyList<DataverseAnswer> parts, string table)
    {
        try
        {
            return Read(parts[0].Json!.Value, parts[1].Json!.Value, parts[2].Json!.Value);
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new PortaqorException(ErrorCode.Failed, $"The metadata of '{table}' has another form than expected.", exception);
        }
    }

    private static TableInfo Read(JsonElement table, JsonElement lookups, JsonElement dates)
    {
        var name = Text(table, "LogicalName")!;
        var targets = Items(lookups, "value").ToDictionary(item => Text(item, "LogicalName")!, item => Items(item, "Targets").Select(target => target.GetString()!).ToList(), StringComparer.Ordinal);
        // The value has a time unless the behaviour, not only the format, is "date only".
        var days = Items(dates, "value").Where(item => Text(item.GetProperty("DateTimeBehavior"), "Value") == "DateOnly").Select(item => Text(item, "LogicalName")!).ToHashSet(StringComparer.Ordinal);
        var parents = Items(table, "ManyToOneRelationships").ToList();
        var navigation = parents.ToLookup(
            item => Text(item, "ReferencingAttribute")!, item => (Table: Text(item, "ReferencedEntity")!, Name: Text(item, "ReferencingEntityNavigationPropertyName")), StringComparer.Ordinal);
        return new TableInfo
        {
            Name = name,
            EntitySet = Text(table, "EntitySetName")!,
            PrimaryKey = Text(table, "PrimaryIdAttribute")!,
            PrimaryName = Text(table, "PrimaryNameAttribute") ?? "",
            TypeCode = table.GetProperty("ObjectTypeCode").GetInt32(),
            // Mirage does not say it for the tables of the system.
            HasVersions = table.GetProperty("IsOptimisticConcurrencyEnabled").ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null },
            TracksChanges = table.GetProperty("ChangeTrackingEnabled").GetBoolean(),
            IsVirtual = Text(table, "TableType") == "Virtual",
            IsElastic = Text(table, "TableType") == "Elastic",
            IsActivity = table.TryGetProperty("IsActivity", out var activity) && activity.ValueKind is JsonValueKind.True,
            Privileges = Privileges(table),
            Columns = Items(table, "Attributes").Select(Column).ToFrozenDictionary(column => column.Name, StringComparer.Ordinal),
            Keys = [.. Items(table, "Keys").Select(key => Items(key, "KeyAttributes").Select(column => column.GetString()!).ToFrozenSet(StringComparer.Ordinal))],
            // A relationship of a table with itself is in both lists.
            Lookups = [.. parents.Concat(Items(table, "OneToManyRelationships")).Select(OneToMany).DistinctBy(item => (item.Name, item.ReferencedTable))],
            ManyToMany = Items(table, "ManyToManyRelationships").Select(ManyToMany).DistinctBy(item => item.Name).ToFrozenDictionary(item => item.Name, StringComparer.Ordinal),
        };

        ColumnInfo Column(JsonElement item)
        {
            var column = Text(item, "LogicalName")!;
            // A column that belongs to another one, such as the name of a lookup, is no column of its own in a query.
            var kind = Text(item, "AttributeOf") is not null ? ColumnKind.Other : Kind(Text(item, "AttributeType"), Text(item.GetProperty("AttributeTypeName"), "Value"), days.Contains(column));
            // A relationship proves a target too. Mirage leaves out the tables whose notes a solution has switched on.
            List<string> tables = kind is ColumnKind.Lookup && targets.TryGetValue(column, out var found)
                ? [.. found.Union(navigation[column].Select(entry => entry.Table).Where(entry => entry != "owner"), StringComparer.Ordinal)] : [];
            var names = navigation[column].Where(entry => entry.Name is not null).DistinctBy(entry => entry.Table).ToDictionary(entry => entry.Table, entry => entry.Name!, StringComparer.Ordinal);
            // The relationship of an owner names a table "owner" that has users and teams.
            if (names.TryGetValue("owner", out var owner)) foreach (var target in tables) names.TryAdd(target, owner);
            return new ColumnInfo(
                column,
                kind,
                kind is not ColumnKind.Other && item.GetProperty("IsValidForRead").GetBoolean(),
                kind is not ColumnKind.Other && item.GetProperty("IsValidForCreate").GetBoolean(),
                kind is not ColumnKind.Other && item.GetProperty("IsValidForUpdate").GetBoolean(),
                tables,
                names.ToFrozenDictionary(StringComparer.Ordinal))
            {
                // A column whose protection is not said counts as protected.
                IsSecured = !item.TryGetProperty("IsSecured", out var secured) || secured.ValueKind is not JsonValueKind.False,
            };
        }
    }

    /// <summary>A table without them in its metadata has none, and the check that needs one refuses.</summary>
    private static FrozenDictionary<Privilege, string> Privileges(JsonElement table) =>
        !table.TryGetProperty("Privileges", out var list) || list.ValueKind is not JsonValueKind.Array
            ? FrozenDictionary<Privilege, string>.Empty
            : list.EnumerateArray()
                .Select(item => (Type: Text(item, "PrivilegeType"), Name: Text(item, "Name")))
                // Kinds that Portaqor does not ask for, such as Assign, Share and None.
                .Where(item => item.Name is { Length: > 0 } && Enum.GetNames<Privilege>().Contains(item.Type) && item.Type != nameof(Privilege.None))
                .GroupBy(item => Enum.Parse<Privilege>(item.Type!))
                .ToFrozenDictionary(group => group.Key, group => group.First().Name!);

    private static ColumnKind Kind(string? type, string? typeName, bool isDay) => type switch
    {
        "String" or "Memo" or "EntityName" => ColumnKind.Text,
        "Integer" or "BigInt" => ColumnKind.Number,
        "Decimal" or "Money" or "Double" => ColumnKind.Decimal,
        "Boolean" => ColumnKind.YesNo,
        "Picklist" or "State" or "Status" => ColumnKind.Choice,
        "DateTime" => isDay ? ColumnKind.Date : ColumnKind.Time,
        "Uniqueidentifier" => ColumnKind.Id,
        "Lookup" or "Customer" or "Owner" => ColumnKind.Lookup,
        _ => typeName == "MultiSelectPicklistType" ? ColumnKind.Choices : ColumnKind.Other,
    };

    private static LookupRelationship OneToMany(JsonElement item) => new(
        Text(item, "SchemaName")!,
        Text(item, "ReferencingEntity")!,
        Text(item, "ReferencingAttribute")!,
        Text(item, "ReferencedEntity")!,
        Text(item, "ReferencedAttribute")!,
        item.GetProperty("IsHierarchical").ValueKind is JsonValueKind.True,
        Text(item.GetProperty("CascadeConfiguration"), "Delete") == "Cascade");

    private static ManyToManyRelationship ManyToMany(JsonElement item) => new(
        Text(item, "SchemaName")!,
        Text(item, "IntersectEntityName")!,
        Text(item, "Entity1LogicalName")!,
        Text(item, "Entity1IntersectAttribute")!,
        Text(item, "Entity2LogicalName")!,
        Text(item, "Entity2IntersectAttribute")!)
    {
        FirstNavigation = Text(item, "Entity1NavigationPropertyName")!,
        SecondNavigation = Text(item, "Entity2NavigationPropertyName")!,
    };

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind is JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String ? value.GetString() : null;

    private static JsonElement.ArrayEnumerator Items(JsonElement item, string name) => item.GetProperty(name).EnumerateArray();

    private sealed class Entry
    {
        private volatile Answer? _answer;

        public Answer? Answer
        {
            get => _answer;
            set => _answer = value;
        }

        public Task<TableInfo?>? Loading { get; set; }

        public long LoadingSince { get; set; }
    }

    private sealed record Answer(TableInfo? Table, long At);

    /// <summary>One table of a batch.</summary>
    private sealed record Load(Entry Entry, string Table)
    {
        public TaskCompletionSource<TableInfo?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
