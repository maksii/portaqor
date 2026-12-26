using System.Globalization;

namespace Portaqor.TestKit;

/// <summary>The condition operators of FetchXML, those that depend on the calling user and on fiscal periods excepted.</summary>
internal static class Conditions
{
    /// <summary>A test for one row. An empty column passes only "null" and the negated operators, as observed.</summary>
    public static Func<DataverseRow, bool> Compile(FakeDataverse d, TableModel table, ColumnModel column, string op, string? value, IReadOnlyList<string> values)
    {
        object? Get(DataverseRow row) => row[column.Name];
        Func<DataverseRow, bool> Not(Func<DataverseRow, bool> test) => row => !test(row);
        string Needed() => value ?? throw new DataverseError(400, "0x8004111e", $"Attribute 'value' or 'valueof' must be specified for condition operator: {op}");
        Func<DataverseRow, bool> Order(Func<int, bool> accepted)
        {
            var right = Values.FromText(table, column, Needed());
            return row => Get(row) is { } left && accepted(Values.Compare(left, right));
        }
        Func<DataverseRow, bool> Like(string pattern)
        {
            // Only text can be compared with a pattern. Other types fail as they do for "eq" with that text.
            if (column.Type is not (ColumnType.Text or ColumnType.Memo)) Values.FromText(table, column, pattern);
            var expression = Values.Like(pattern);
            return row => Get(row) is string text && expression.IsMatch(text);
        }
        List<object> Many()
        {
            if (values.Count == 0) throw DataverseError.Condition(
                $"The value passed for ConditionOperator.{(op == "in" ? "In" : op)} is empty. Attribute Name: {column.Name}, Attribute Id: {column.MetadataId}");
            return [.. values.Select(v => Values.FromText(table, column, v))];
        }
        Func<DataverseRow, bool> In()
        {
            var many = Many();
            return row => Get(row) is { } left && many.Exists(right => Values.Equals(left, right));
        }
        Func<DataverseRow, bool> Between()
        {
            var many = Many();
            if (many.Count != 2) throw DataverseError.Condition($"The ConditionOperator.{op} requires 2 value/s, not {many.Count}. Parameter Name: {column.Name}");
            return row => Get(row) is { } left && Values.Compare(left, many[0]) >= 0 && Values.Compare(left, many[1]) <= 0;
        }
        Func<DataverseRow, bool> Choices(Func<int[], int[], bool> test)
        {
            var wanted = Many().Cast<int>().ToArray();
            return row => Get(row) is int[] stored && test(stored, wanted);
        }
        Func<DataverseRow, bool> Hierarchy(bool up, bool self)
        {
            if (column.Name != table.Id)
                throw DataverseError.Condition($"The attribute passed for the hierarchy ConditionOperator : {column.Name} is NOT a primary key.");
            var id = (Guid)Values.FromText(table, column, Needed());
            var parent = d.OneToManyList.Find(r => r.Hierarchical && r.Referencing == table.Name)?.Column
                ?? throw DataverseError.Condition($"The entity {table.Name} has no hierarchical relationship.");
            return row =>
            {
                if (row.Id == id) return self;
                var (from, to) = up ? (id, row.Id) : (row.Id, id);
                // The guard ends a loop of parents.
                for (var guard = 0; guard < 100 && d.Store.Find(table.Name, from)?.LookupId(parent) is { } next; guard++, from = next)
                    if (next == to) return true;
                return false;
            };
        }
        Func<DataverseRow, bool> Within(DateTime from, DateTime to) => row => Date(Get(row)) is { } date && date >= from && date < to;

        switch (op)
        {
            case "eq": return Order(c => c == 0);
            case "ne" or "neq": return Not(Order(c => c == 0));
            case "gt": return Order(c => c > 0);
            case "ge": return Order(c => c >= 0);
            case "lt": return Order(c => c < 0);
            case "le": return Order(c => c <= 0);
            case "null": return row => Get(row) is null;
            case "not-null": return row => Get(row) is not null;
            case "in": return In();
            case "not-in": return Not(In());
            case "between": return Between();
            case "not-between":
                var between = Between();
                return row => Get(row) is not null && !between(row);
            case "like": return Like(Needed());
            case "not-like": return Not(Like(Needed()));
            case "begins-with": return Like(Needed() + "%");
            case "not-begin-with": return Not(Like(Needed() + "%"));
            case "ends-with": return Like("%" + Needed());
            case "not-end-with": return Not(Like("%" + Needed()));
            case "contain-values": return Choices((stored, wanted) => stored.Intersect(wanted).Any());
            case "not-contain-values": return Not(Choices((stored, wanted) => stored.Intersect(wanted).Any()));
            case "under": return Hierarchy(up: false, self: false);
            case "eq-or-under": return Hierarchy(up: false, self: true);
            case "not-under": return Not(Hierarchy(up: false, self: false));
            case "above": return Hierarchy(up: true, self: false);
            case "eq-or-above": return Hierarchy(up: true, self: true);
        }

        // Relative dates. "Today" is a UTC day, because application users have no time zone of their own.
        var now = d.Time.GetUtcNow().UtcDateTime;
        var today = now.Date;
        var week = today.AddDays(-(int)today.DayOfWeek);
        var month = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var year = new DateTime(today.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime Day() => Date(Values.FromText(table, column, Needed()))!.Value.Date;
        switch (op)
        {
            case "on": return Within(Day(), Day().AddDays(1));
            case "not-on":
                var on = Within(Day(), Day().AddDays(1));
                return row => !on(row);
            case "on-or-before": return Within(DateTime.MinValue, Day().AddDays(1));
            case "on-or-after": return Within(Day(), DateTime.MaxValue);
            case "today": return Within(today, today.AddDays(1));
            case "yesterday": return Within(today.AddDays(-1), today);
            case "tomorrow": return Within(today.AddDays(1), today.AddDays(2));
            case "last-seven-days": return Within(today.AddDays(-7), now.AddSeconds(1));
            case "next-seven-days": return Within(now, today.AddDays(8));
            case "this-week": return Within(week, week.AddDays(7));
            case "last-week": return Within(week.AddDays(-7), week);
            case "next-week": return Within(week.AddDays(7), week.AddDays(14));
            case "this-month": return Within(month, month.AddMonths(1));
            case "last-month": return Within(month.AddMonths(-1), month);
            case "next-month": return Within(month.AddMonths(1), month.AddMonths(2));
            case "this-year": return Within(year, year.AddYears(1));
            case "last-year": return Within(year.AddYears(-1), year);
            case "next-year": return Within(year.AddYears(1), year.AddYears(2));
        }

        var parts = op.Split('-');
        if (parts is ["last" or "next" or "olderthan", "x", "minutes" or "hours" or "days" or "weeks" or "months" or "years"]
            && (parts[0] == "olderthan" || parts[2] != "minutes"))
        {
            var number = int.TryParse(Needed(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n > 0 ? n
                : throw DataverseError.Condition("The condition value should be greater than zero.");
            DateTime Move(DateTime from, int by) => parts[2] switch
            {
                "minutes" => from.AddMinutes(by), "hours" => from.AddHours(by), "days" => from.AddDays(by),
                "weeks" => from.AddDays(7 * by), "months" => from.AddMonths(by), _ => from.AddYears(by),
            };
            var start = parts[2] is "minutes" or "hours" ? now : today;
            return parts[0] switch
            {
                "last" => Within(Move(start, -number), now.AddSeconds(1)),
                "next" => Within(now, parts[2] == "hours" ? Move(now, number) : Move(start, number).AddDays(1)),
                _ => Within(DateTime.MinValue, Move(now, -number)),
            };
        }
        if (op.Contains("fiscal", StringComparison.Ordinal) || op.Contains("user", StringComparison.Ordinal) || op.Contains("business", StringComparison.Ordinal))
            throw DataverseError.NotSimulated($"the condition operator {op}");
        throw new DataverseError(400, "0x80041120", $"Unknown Condition Operator: {op}");
    }

    private static DateTime? Date(object? value) => value switch
    {
        DateTime time => time,
        DateOnly date => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        _ => null,
    };
}
