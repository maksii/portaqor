using Npgsql;
using NpgsqlTypes;

namespace Portaqor.Traverse;

/// <summary>Parameters with a type, so that also a null has one and PostgreSQL never guesses.</summary>
internal static class DbValue
{
    public static NpgsqlParameter Of(Guid value) => new NpgsqlParameter<Guid> { TypedValue = value };

    public static NpgsqlParameter Of(Guid? value) => Create(value, NpgsqlDbType.Uuid);

    public static NpgsqlParameter Of(string? value) => Create(value, NpgsqlDbType.Text);

    public static NpgsqlParameter Of(int value) => new NpgsqlParameter<int> { TypedValue = value };

    public static NpgsqlParameter Of(int? value) => Create(value, NpgsqlDbType.Integer);

    public static NpgsqlParameter Of(double value) => new NpgsqlParameter<double> { TypedValue = value };

    public static NpgsqlParameter Of(bool value) => new NpgsqlParameter<bool> { TypedValue = value };

    public static NpgsqlParameter Of(TimeSpan value) => new NpgsqlParameter<TimeSpan> { TypedValue = value, NpgsqlDbType = NpgsqlDbType.Interval };

    public static NpgsqlParameter Of(DateTimeOffset value) => new NpgsqlParameter<DateTimeOffset> { TypedValue = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    public static NpgsqlParameter Of(DateTimeOffset? value) => Create(value?.ToUniversalTime(), NpgsqlDbType.TimestampTz);

    public static NpgsqlParameter Bytes(byte[]? value) => Create(value, NpgsqlDbType.Bytea);

    /// <summary>UTF-8 JSON without U+0000.</summary>
    public static NpgsqlParameter Json(byte[]? value) => Create(value, NpgsqlDbType.Jsonb);

    public static NpgsqlParameter Of(IEnumerable<Guid> values) => Create(values.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid);

    public static NpgsqlParameter Of(IEnumerable<string> values) => Create(values.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text);

    public static NpgsqlParameter Of(IEnumerable<int> values) => Create(values.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Integer);

    public static NpgsqlParameter Of(IEnumerable<TimeSpan> values) => Create(values.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Interval);

    public static NpgsqlParameter Of(IEnumerable<DateTimeOffset?> values) =>
        Create(values.Select(value => value?.ToUniversalTime()).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.TimestampTz);

    public static NpgsqlParameter Bytes(IEnumerable<byte[]?> values) => Create(values.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Bytea);

    private static NpgsqlParameter Create(object? value, NpgsqlDbType type) => new() { Value = value ?? DBNull.Value, NpgsqlDbType = type };
}
