using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Portaqor.Testing;

/// <summary>The type of a column of <see cref="FakeDataverse"/>.</summary>
[SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Dataverse names its column types after their content.")]
public enum ColumnType
{
    /// <summary>One line of text.</summary>
    Text,

    /// <summary>Several lines of text.</summary>
    Memo,

    /// <summary>A whole number.</summary>
    Integer,

    /// <summary>A large whole number, such as the row version.</summary>
    BigInt,

    /// <summary>A number with a fixed count of decimals.</summary>
    Decimal,

    /// <summary>A floating point number.</summary>
    Double,

    /// <summary>Yes or no.</summary>
    Boolean,

    /// <summary>Date and time.</summary>
    DateTime,

    /// <summary>A date without a time.</summary>
    DateOnly,

    /// <summary>One of several choices.</summary>
    Choice,

    /// <summary>Several choices at once.</summary>
    Choices,

    /// <summary>Active or inactive.</summary>
    State,

    /// <summary>The reason of the state.</summary>
    Status,

    /// <summary>An ID that is not a lookup.</summary>
    Guid,

    /// <summary>A reference to a row of one or more tables.</summary>
    Lookup,
}

/// <summary>A reference to one row. The value of every lookup column.</summary>
/// <param name="Table">Logical name of the table.</param>
/// <param name="Id">ID of the row.</param>
public readonly record struct Reference(string Table, Guid Id);

/// <summary>What happens to referencing rows when the referenced row is deleted.</summary>
public enum OnDelete
{
    /// <summary>The lookup is emptied.</summary>
    RemoveLink,

    /// <summary>The referencing rows are deleted too.</summary>
    Cascade,

    /// <summary>The deletion is refused.</summary>
    Restrict,
}

/// <summary>One column of a table.</summary>
public sealed class ColumnModel
{
    internal ColumnModel(string table, string schemaName, ColumnType type)
    {
        SchemaName = schemaName;
        Name = schemaName.ToLowerInvariant();
        Type = type;
        MetadataId = StableId.For($"attribute/{table}/{Name}");
    }

    /// <summary>Logical name, always in lower case.</summary>
    public string Name { get; }

    /// <summary>Schema name, with the letter case of its author.</summary>
    public string SchemaName { get; }

    /// <summary>Type of the values.</summary>
    public ColumnType Type { get; }

    /// <summary>Longest text, for text columns.</summary>
    public int MaxLength { get; internal set; }

    /// <summary>Decimals, for decimal columns.</summary>
    public int Precision { get; internal set; } = 2;

    /// <summary>Choice values and their labels.</summary>
    public IReadOnlyDictionary<int, string> Labels { get; internal set; } = new Dictionary<int, string>();

    /// <summary>Tables a lookup can point to.</summary>
    public IReadOnlyList<string> Targets => TargetList;

    /// <summary>False for columns that Dataverse fills itself. A written value is ignored, as on the real service.</summary>
    public bool Writable { get; internal set; } = true;

    /// <summary>True when column security protects this column.</summary>
    public bool Secured { get; internal set; }

    internal List<string> TargetList { get; } = [];
    internal Guid MetadataId { get; }

    /// <summary>The property name in JSON: a lookup is <c>_name_value</c>.</summary>
    internal string Property => Type == ColumnType.Lookup ? $"_{Name}_value" : Name;
}

/// <summary>An alternate key.</summary>
/// <param name="SchemaName">Schema name of the key.</param>
/// <param name="Columns">Logical names of its columns.</param>
public sealed record KeyModel(string SchemaName, IReadOnlyList<string> Columns);

/// <summary>A one-to-many relationship: a lookup column seen from both ends.</summary>
/// <param name="SchemaName">Schema name.</param>
/// <param name="Referencing">Table that holds the lookup.</param>
/// <param name="Column">Logical name of the lookup column.</param>
/// <param name="Referenced">Table it points to.</param>
/// <param name="Navigation">Navigation property on the row that holds the lookup.</param>
/// <param name="CollectionNavigation">Navigation property on the referenced row.</param>
/// <param name="OnDelete">What happens when the referenced row is deleted.</param>
/// <param name="Hierarchical">True when hierarchy operators may follow it.</param>
public sealed record OneToMany(string SchemaName, string Referencing, string Column, string Referenced, string Navigation,
    string CollectionNavigation, OnDelete OnDelete, bool Hierarchical);

/// <summary>A many-to-many relationship with its intersect table.</summary>
/// <param name="SchemaName">Schema name.</param>
/// <param name="First">First table.</param>
/// <param name="Second">Second table.</param>
/// <param name="Intersect">Logical name of the intersect table.</param>
/// <param name="FirstColumn">Column of the intersect table with the ID of the first row.</param>
/// <param name="SecondColumn">Column of the intersect table with the ID of the second row.</param>
public sealed record ManyToMany(string SchemaName, string First, string Second, string Intersect, string FirstColumn, string SecondColumn);

/// <summary>One table of <see cref="FakeDataverse"/>. Its methods add columns and return the table.</summary>
[SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Dataverse names its column types after their content.")]
public sealed class TableModel
{
    private readonly FakeDataverse _owner;
    private readonly Dictionary<string, ColumnModel> _columns = new(StringComparer.Ordinal);

    internal TableModel(FakeDataverse owner, string schemaName)
    {
        _owner = owner;
        SchemaName = schemaName;
        Name = schemaName.ToLowerInvariant();
        SetName = Name + "s";
        Id = Name + "id";
        MetadataId = StableId.For($"entity/{Name}");
    }

    /// <summary>Logical name.</summary>
    public string Name { get; }

    /// <summary>Schema name. Privilege names end with it.</summary>
    public string SchemaName { get; }

    /// <summary>Name of the entity set in addresses.</summary>
    public string SetName { get; internal set; }

    /// <summary>Logical name of the primary key column.</summary>
    public string Id { get; internal set; }

    /// <summary>Logical name of the column that names a row, or null.</summary>
    public string? PrimaryName { get; internal set; }

    /// <summary>All columns by logical name.</summary>
    public IReadOnlyDictionary<string, ColumnModel> Columns => _columns;

    /// <summary>Alternate keys.</summary>
    public IReadOnlyList<KeyModel> Keys => KeyList;

    /// <summary>True when rows belong to a user or team.</summary>
    public bool UserOwned { get; internal set; }

    /// <summary>True for the hidden table of a many-to-many relationship.</summary>
    public bool IsIntersect { get; internal set; }

    /// <summary>Value of the metadata field <c>ChangeTrackingEnabled</c>.</summary>
    public bool ChangeTrackingEnabled { get; private set; }

    internal bool HasBulkMessages { get; private set; } = true;

    internal bool IsVague { get; private set; }

    /// <summary>Value of the metadata field <c>IsOptimisticConcurrencyEnabled</c>.</summary>
    public bool OptimisticConcurrencyEnabled { get; private set; } = true;

    /// <summary>True when rows can have notes.</summary>
    public bool HasNotes { get; private set; }

    /// <summary>Value of the metadata field <c>TableType</c>: Standard, Virtual or Elastic.</summary>
    public string Kind { get; private set; } = "Standard";

    internal List<KeyModel> KeyList { get; } = [];
    internal Guid MetadataId { get; }

    /// <summary>The name in privileges. It is <c>Note</c> for annotations and <c>User</c> for system users.</summary>
    internal string PrivilegeName { get; set; } = "";

    internal bool IsActivity { get; private set; }

    internal bool HasNoPrivileges { get; private set; }

    /// <summary>
    /// Makes it an activity table: it shares the privileges of activities, and an enhanced portal stores the filters of all of them as one query
    /// about <c>activitypointer</c>.
    /// </summary>
    public TableModel Activity()
    {
        (IsActivity, PrivilegeName) = (true, "Activity");
        return this;
    }

    /// <summary>For a table whose privileges are not named after it, as <c>prvReadOrder</c> of salesorder. Null: the metadata names none.</summary>
    public TableModel PrivilegesNamed(string? name)
    {
        (PrivilegeName, HasNoPrivileges) = (name ?? "", name is null);
        return this;
    }

    /// <summary>Adds a text column.</summary>
    public TableModel Text(string name, int maxLength = 100) => With(name, ColumnType.Text, c => c.MaxLength = maxLength);

    /// <summary>Adds a column for long text.</summary>
    public TableModel Memo(string name, int maxLength = 4000) => With(name, ColumnType.Memo, c => c.MaxLength = maxLength);

    /// <summary>Adds a whole number.</summary>
    public TableModel Integer(string name) => With(name, ColumnType.Integer);

    /// <summary>Adds a large whole number.</summary>
    public TableModel BigInt(string name) => With(name, ColumnType.BigInt);

    /// <summary>Adds a decimal number.</summary>
    public TableModel Decimal(string name, int precision = 2) => With(name, ColumnType.Decimal, c => c.Precision = precision);

    /// <summary>Adds a floating point number.</summary>
    public TableModel Double(string name) => With(name, ColumnType.Double);

    /// <summary>Adds a yes/no column.</summary>
    public TableModel Boolean(string name, string no = "No", string yes = "Yes") =>
        With(name, ColumnType.Boolean, c => c.Labels = new Dictionary<int, string> { [0] = no, [1] = yes });

    /// <summary>Adds a date with time.</summary>
    public TableModel DateTime(string name) => With(name, ColumnType.DateTime);

    /// <summary>Adds a date without time.</summary>
    public TableModel DateOnly(string name) => With(name, ColumnType.DateOnly);

    /// <summary>Adds a plain ID column that is not a lookup.</summary>
    public TableModel Guid(string name) => With(name, ColumnType.Guid);

    /// <summary>Adds a choice column.</summary>
    public TableModel Choice(string name, params (int Value, string Label)[] options) =>
        With(name, ColumnType.Choice, c => c.Labels = options.ToDictionary(o => o.Value, o => o.Label));

    /// <summary>Adds a column that holds several choices.</summary>
    public TableModel Choices(string name, params (int Value, string Label)[] options) =>
        With(name, ColumnType.Choices, c => c.Labels = options.ToDictionary(o => o.Value, o => o.Label));

    /// <summary>Adds a lookup together with its relationship. A second call with the same name adds another target table.</summary>
    /// <param name="name">Schema name of the column.</param>
    /// <param name="target">Logical name of the table it points to.</param>
    /// <param name="relationship">Schema name of the relationship. Default: <c>target_table_column</c>.</param>
    /// <param name="navigation">Navigation property. Default: the schema name of the column.</param>
    /// <param name="collection">Navigation property on the target. Default: the relationship name.</param>
    /// <param name="onDelete">What happens when the target row is deleted.</param>
    /// <param name="hierarchical">True when hierarchy operators may follow this lookup.</param>
    public TableModel Lookup(string name, string target, string? relationship = null, string? navigation = null, string? collection = null,
        OnDelete onDelete = OnDelete.RemoveLink, bool hierarchical = false)
    {
        var logical = name.ToLowerInvariant();
        if (!_columns.ContainsKey(logical)) With(name, ColumnType.Lookup);
        _columns[logical].TargetList.Add(target);
        relationship ??= $"{target}_{Name}_{logical}";
        _owner.OneToManyList.Add(new OneToMany(relationship, Name, logical, target, navigation ?? name, collection ?? relationship, onDelete, hierarchical));
        return this;
    }

    /// <summary>Adds an alternate key.</summary>
    public TableModel Key(string schemaName, params string[] columns)
    {
        KeyList.Add(new KeyModel(schemaName, [.. columns.Select(c => c.ToLowerInvariant())]));
        return this;
    }

    /// <summary>Lets rows of this table have notes, through the relationship <c>table_Annotations</c>.</summary>
    public TableModel Notes(string? relationship = null)
    {
        HasNotes = true;
        _owner.Tables["annotation"].Lookup("ObjectId", Name, relationship ?? $"{Name}_Annotations", $"objectid_{Name}", onDelete: OnDelete.Cascade);
        return this;
    }

    /// <summary>Switches change tracking on or off.</summary>
    public TableModel ChangeTracking(bool enabled = true)
    {
        ChangeTrackingEnabled = enabled;
        return this;
    }

    /// <summary>Says in the metadata whether the table supports row versions.</summary>
    public TableModel OptimisticConcurrency(bool enabled)
    {
        OptimisticConcurrencyEnabled = enabled;
        return this;
    }

    /// <summary>
    /// Describes a table of the system like Mirage: nobody learns whether its rows have versions, and its lookups do not name the tables of
    /// solutions, which have a prefix. Only the relationships do.
    /// </summary>
    public TableModel VagueMetadata()
    {
        IsVague = true;
        return this;
    }

    /// <summary>Changes the metadata field <c>TableType</c>, for tests of tables that Portaqor refuses.</summary>
    public TableModel OfKind(string tableType)
    {
        Kind = tableType;
        return this;
    }

    /// <summary>Makes a table without <c>CreateMultiple</c> and <c>UpdateMultiple</c>, as some of Microsoft's own tables are.</summary>
    public TableModel WithoutBulkMessages()
    {
        HasBulkMessages = false;
        return this;
    }

    /// <summary>Marks a column as protected by column security in the metadata.</summary>
    public TableModel Secured(string column)
    {
        _columns[column].Secured = true;
        return this;
    }

    internal TableModel ReadOnly(params string[] names)
    {
        foreach (var name in names) _columns[name].Writable = false;
        return this;
    }

    internal TableModel With(string schemaName, ColumnType type, Action<ColumnModel>? configure = null)
    {
        var column = new ColumnModel(Name, schemaName, type);
        configure?.Invoke(column);
        _columns.Add(column.Name, column);
        return this;
    }

    internal ColumnModel? Find(string logicalName) => _columns.GetValueOrDefault(logicalName);
}

internal static class StableId
{
    /// <summary>The same name always gives the same ID, so answers can be compared between runs.</summary>
    public static Guid For(string name) => new(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 16));
}
