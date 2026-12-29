using System.Globalization;
using System.Text;

namespace Portaqor.Threshold;

/// <summary>How a column is compared.</summary>
/// <remarks>
/// There is no "not equal", because Dataverse does not document it for empty columns. There is no hierarchy either: beside a
/// link in a filter it silently returns too few rows. Use <see cref="Tether.IApplicationConnection.FindWithDescendantsAsync"/>
/// and then <see cref="In"/>.
/// </remarks>
internal enum CompareOperator
{
    /// <summary>One value.</summary>
    Equal,

    /// <summary>One value or more.</summary>
    In,

    /// <summary>No value.</summary>
    IsNull,

    /// <summary>No value.</summary>
    IsNotNull,

    LessThan,

    LessOrEqual,

    GreaterThan,

    GreaterOrEqual,
}

/// <summary>
/// Which rows of a table are allowed. The same predicate filters a list, checks one row and judges a row before it is written, so
/// the three cannot differ. Immutable.
/// </summary>
/// <remarks>
/// The records hold lists, which C# compares by reference. Two equal predicates are therefore not equal: compare
/// <see cref="Key"/>.
/// </remarks>
internal abstract record RowPredicate
{
    private string? _key;

    private RowPredicate() { }

    /// <summary>No row. It never reaches Dataverse.</summary>
    public static RowPredicate Nothing { get; } = new NoRow();

    /// <summary>Every row. In a query the filter is left out.</summary>
    public static RowPredicate Everything { get; } = new EveryRow();

    /// <summary>A text that is equal exactly for equal predicates. It contains values: never log it.</summary>
    public string Key
    {
        get
        {
            if (_key is { } known) return known;
            var text = new StringBuilder();
            WriteKey(text);
            return _key = text.ToString();
        }
    }

    public static RowPredicate Equal(string column, object value) => new Compare(column, CompareOperator.Equal, [value]);

    /// <summary>One of the values. No value means no row.</summary>
    public static RowPredicate In(string column, IReadOnlyCollection<object> values) => values.Count switch
    {
        0 => Nothing,
        1 => Equal(column, values.First()),
        _ => new Compare(column, CompareOperator.In, [.. values]),
    };

    public static RowPredicate IsNull(string column) => new Compare(column, CompareOperator.IsNull, []);

    public static RowPredicate IsNotNull(string column) => new Compare(column, CompareOperator.IsNotNull, []);

    /// <summary>
    /// All of them must hold. An empty list throws: it would allow everything, and only a mistake in Portaqor makes one.
    /// </summary>
    public static RowPredicate AllOf(IEnumerable<RowPredicate> parts)
    {
        var items = new List<RowPredicate>();
        var any = false;
        foreach (var part in parts)
        {
            any = true;
            if (part is NoRow) return Nothing;
            if (part is And and) items.AddRange(and.Items);
            else if (part is not EveryRow) items.Add(part);
        }

        if (!any) throw new ArgumentException("\"All\" of nothing would allow every row.", nameof(parts));
        items = [.. items.DistinctBy(item => item.Key)];
        return items.Count switch { 0 => Everything, 1 => items[0], _ => new And(items) };
    }

    public static RowPredicate AllOf(params RowPredicate[] parts) => AllOf(parts.AsEnumerable());

    /// <summary>At least one must hold. An empty list allows nothing.</summary>
    public static RowPredicate AnyOf(IEnumerable<RowPredicate> parts)
    {
        var items = new List<RowPredicate>();
        foreach (var part in parts)
        {
            if (part is EveryRow) return Everything;
            if (part is Or or) items.AddRange(or.Items);
            else if (part is not NoRow) items.Add(part);
        }

        items = [.. items.DistinctBy(item => item.Key)];
        return items.Count switch { 0 => Nothing, 1 => items[0], _ => new Or(items) };
    }

    public static RowPredicate AnyOf(params RowPredicate[] parts) => AnyOf(parts.AsEnumerable());

    /// <summary>
    /// A related row exists. When no related row is allowed, the answer is <see cref="Nothing"/> without a query.
    /// </summary>
    /// <param name="table">Table of the related row.</param>
    /// <param name="from">Its column.</param>
    /// <param name="to">Column of the row this is about.</param>
    /// <param name="where">What must hold for the related row.</param>
    /// <param name="through">For a many-to-many relationship.</param>
    public static RowPredicate Related(string table, string from, string to, RowPredicate where, Intersect? through = null) =>
        where is NoRow ? Nothing : new Exists(table, from, to, where, through);

    private protected abstract void WriteKey(StringBuilder text);

    internal sealed record NoRow : RowPredicate
    {
        internal NoRow() { }

        private protected override void WriteKey(StringBuilder text) => text.Append('0');
    }

    internal sealed record EveryRow : RowPredicate
    {
        internal EveryRow() { }

        private protected override void WriteKey(StringBuilder text) => text.Append('1');
    }

    /// <summary>
    /// A column of the row. Values are <see cref="Guid"/>, <see cref="string"/>, <see cref="int"/>, <see cref="long"/>,
    /// <see cref="decimal"/>, <see cref="bool"/>, <see cref="DateTimeOffset"/> or <see cref="DateOnly"/>, already in the type of the
    /// column.
    /// </summary>
    internal sealed record Compare : RowPredicate
    {
        public Compare(string column, CompareOperator @operator, IReadOnlyList<object> values)
        {
            var fits = @operator switch
            {
                CompareOperator.In => values.Count > 0,
                CompareOperator.IsNull or CompareOperator.IsNotNull => values.Count == 0,
                _ => values.Count == 1,
            };
            if (!fits || values.Any(value => value is null)) throw new ArgumentException($"{@operator} does not fit {values.Count} values.", nameof(values));
            Column = column;
            Operator = @operator;
            Values = values;
        }

        public string Column { get; }

        public CompareOperator Operator { get; }

        public IReadOnlyList<object> Values { get; }

        private protected override void WriteKey(StringBuilder text)
        {
            text.Append('c');
            Part(text, Column);
            text.Append((int)Operator).Append('(');
            foreach (var value in Values.Select(Text).Order(StringComparer.Ordinal)) Part(text, value);
            text.Append(')');
        }

        private static string Text(object value) => value switch
        {
            DateTimeOffset time => $"t{time.UtcTicks}",
            DateOnly date => $"d{date.DayNumber}",
            Guid id => $"g{id:N}",
            bool flag => flag ? "b1" : "b0",
            string content => $"s{content}",
            IFormattable number => $"n{number.ToString(null, CultureInfo.InvariantCulture)}",
            _ => throw new ArgumentException($"{value.GetType().Name} is not a value of a predicate."),
        };
    }

    /// <summary>Two parts or more. Use <see cref="AllOf(IEnumerable{RowPredicate})"/>.</summary>
    internal sealed record And : RowPredicate
    {
        internal And(IReadOnlyList<RowPredicate> items) => Items = items;

        public IReadOnlyList<RowPredicate> Items { get; }

        private protected override void WriteKey(StringBuilder text) => List(text, 'a', Items);
    }

    /// <summary>Two parts or more. Use <see cref="AnyOf(IEnumerable{RowPredicate})"/>.</summary>
    internal sealed record Or : RowPredicate
    {
        internal Or(IReadOnlyList<RowPredicate> items) => Items = items;

        public IReadOnlyList<RowPredicate> Items { get; }

        private protected override void WriteKey(StringBuilder text) => List(text, 'o', Items);
    }

    /// <summary>Use <see cref="Related"/>.</summary>
    internal sealed record Exists : RowPredicate
    {
        internal Exists(string table, string from, string to, RowPredicate where, Intersect? through)
        {
            Table = table;
            From = from;
            To = to;
            Where = where;
            Through = through;
        }

        public string Table { get; }

        public string From { get; }

        public string To { get; }

        public RowPredicate Where { get; }

        public Intersect? Through { get; }

        private protected override void WriteKey(StringBuilder text)
        {
            text.Append('e');
            foreach (var name in new[] { Table, From, To, Through?.Table ?? "", Through?.From ?? "", Through?.To ?? "" }) Part(text, name);
            Where.WriteKey(text);
        }
    }

    /// <summary>
    /// Is about the row as it is stored, also in a question about the row after a write. Only <see cref="AfterImage"/> meets it, and takes it off.
    /// </summary>
    internal sealed record AsStored : RowPredicate
    {
        public AsStored(RowPredicate where) => Where = where;

        public RowPredicate Where { get; }

        private protected override void WriteKey(StringBuilder text)
        {
            text.Append('s');
            Where.WriteKey(text);
        }
    }

    // Each text with its length, so two different predicates cannot give the same key.
    private static void Part(StringBuilder text, string value) => text.Append(value.Length).Append(':').Append(value);

    private static void List(StringBuilder text, char kind, IReadOnlyList<RowPredicate> items)
    {
        text.Append(kind).Append('(');
        foreach (var key in items.Select(item => item.Key).Order(StringComparer.Ordinal)) Part(text, key);
        text.Append(')');
    }
}

/// <summary>The hidden table of a many-to-many relationship.</summary>
/// <param name="Table">Name of the hidden table.</param>
/// <param name="From">Its column for the row this is about.</param>
/// <param name="To">Its column for the related row.</param>
internal sealed record Intersect(string Table, string From, string To);
