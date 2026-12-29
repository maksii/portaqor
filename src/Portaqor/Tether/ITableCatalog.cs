using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Portaqor.Configuration;

namespace Portaqor.Tether;

/// <summary>Metadata of tables. Singleton, safe for concurrent use.</summary>
internal interface ITableCatalog
{
    /// <summary>
    /// The table, from memory after the first call. A table that does not exist gives null. An outage throws
    /// <see cref="ErrorCode.Unavailable"/> and is not remembered.
    /// </summary>
    ValueTask<TableInfo?> FindAsync(EnvironmentRuntime environment, string table, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the tables that are not in memory yet, many with one request and several requests at once, so that the following <see cref="FindAsync"/>
    /// have them. It reports no failure: whoever needs a table that could not be read asks for it again and hears why.
    /// </summary>
    Task WarmAsync(EnvironmentRuntime environment, IEnumerable<string> tables, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>One table. Immutable.</summary>
internal sealed record TableInfo
{
    public required string Name { get; init; }

    /// <summary>Address part, such as <c>accounts</c>.</summary>
    public required string EntitySet { get; init; }

    public required string PrimaryKey { get; init; }

    public required string PrimaryName { get; init; }

    /// <summary>For Dataverse webhooks and file actions.</summary>
    public required int TypeCode { get; init; }

    /// <summary>Rows have versions, so a write can be bound to the checked one. Null when the metadata does not say it.</summary>
    public required bool? HasVersions { get; init; }

    public required bool TracksChanges { get; init; }

    /// <summary>A virtual table. Refused for writing.</summary>
    public required bool IsVirtual { get; init; }

    /// <summary>An elastic table. It has no transactions, so a bulk message that is refused can have stored some of its rows.</summary>
    public bool IsElastic { get; init; }

    /// <summary>An activity table. Such tables share the privileges of <c>activitypointer</c>.</summary>
    public bool IsActivity { get; init; }

    /// <summary>
    /// The names of its privileges, such as <c>prvReadActivity</c> for a task: not every one is named after its table. Empty when the metadata
    /// names none.
    /// </summary>
    public FrozenDictionary<Privilege, string> Privileges { get; init; } = FrozenDictionary<Privilege, string>.Empty;

    /// <summary>By logical name.</summary>
    public required FrozenDictionary<string, ColumnInfo> Columns { get; init; }

    /// <summary>The columns of each alternate key.</summary>
    public IReadOnlyList<FrozenSet<string>> Keys { get; init; } = [];

    /// <summary>One-to-many relationships in both directions.</summary>
    public required IReadOnlyList<LookupRelationship> Lookups { get; init; }

    /// <summary>By schema name.</summary>
    public required FrozenDictionary<string, ManyToManyRelationship> ManyToMany { get; init; }

    public bool TryGetColumn(string name, [NotNullWhen(true)] out ColumnInfo? column) => Columns.TryGetValue(name, out column);
}

internal enum ColumnKind
{
    Text,
    Number,
    Decimal,
    YesNo,

    /// <summary>A choice, also state and status.</summary>
    Choice,
    Choices,

    /// <summary>A date with time, sent in UTC.</summary>
    Time,
    Date,
    Id,

    /// <summary>A lookup, also owner and customer.</summary>
    Lookup,

    /// <summary>Files, images and everything else that Portaqor does not read or write.</summary>
    Other,
}

/// <remarks>
/// <c>Targets</c>: Tables of a lookup. More than one: the table is part of the value.<br/>
/// <c>NavigationProperties</c>: By target table: the name for <c>@odata.bind</c>, which is case-sensitive.
/// </remarks>
internal sealed record ColumnInfo(
    string Name,
    ColumnKind Kind,
    bool CanRead,
    bool CanCreate,
    bool CanUpdate,
    IReadOnlyList<string> Targets,
    FrozenDictionary<string, string> NavigationProperties)
{
    /// <summary>Column security protects it.</summary>
    public bool IsSecured { get; init; }
}

/// <remarks>
/// <c>Table</c>: Table that holds the lookup.<br/>
/// <c>ReferencedTable</c>: Table that the lookup points to.<br/>
/// <c>IsHierarchical</c>: Works with the "or under" operators.<br/>
/// <c>CascadesDelete</c>: Deleting the referenced row deletes this one as well.
/// </remarks>
internal sealed record LookupRelationship(
    string Name, string Table, string Column, string ReferencedTable, string ReferencedColumn, bool IsHierarchical, bool CascadesDelete);

/// <remarks><c>Table</c>: The hidden table.</remarks>
internal sealed record ManyToManyRelationship(
    string Name, string Table, string FirstTable, string FirstColumn, string SecondTable, string SecondColumn)
{
    /// <summary>Name of the list of links on a row of the first table, in an address.</summary>
    public string FirstNavigation { get; init; } = Name;

    /// <summary>The same on a row of the second table.</summary>
    public string SecondNavigation { get; init; } = Name;
}
