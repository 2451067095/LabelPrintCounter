using System.Globalization;
using LabelPrintCounter.Core.Models;
using Microsoft.Data.Sqlite;

namespace LabelPrintCounter.Windows.Persistence;

internal static class SqliteValueHelpers
{
    public static string Str(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);
    }

    public static int Int(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetInt64(ordinal), CultureInfo.InvariantCulture);
    }

    public static long Long(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? 0L : reader.GetInt64(ordinal);
    }

    public static uint UInt(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? 0U : unchecked((uint)reader.GetInt64(ordinal));
    }

    public static bool Bool(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return !reader.IsDBNull(ordinal) && reader.GetInt64(ordinal) != 0;
    }

    public static int? NullableInt(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal)
            ? null
            : Convert.ToInt32(reader.GetInt64(ordinal), CultureInfo.InvariantCulture);
    }

    public static long? NullableLong(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    public static DateTime Utc(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? DateTime.UnixEpoch : UtcTime.Parse(reader.GetString(ordinal));
    }

    public static DateTime? NullableUtc(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : UtcTime.Parse(reader.GetString(ordinal));
    }

    public static TEnum Enum<TEnum>(SqliteDataReader reader, string column) where TEnum : struct, Enum
    {
        var text = Str(reader, column);
        if (System.Enum.TryParse<TEnum>(text, ignoreCase: true, out var value))
        {
            return value;
        }

        throw new InvalidOperationException($"数据库字段 {column} 的值“{text}”不是有效的 {typeof(TEnum).Name}。");
    }

    public static void AddNullable(SqliteCommand command, string name, int? value)
    {
        command.Parameters.AddWithValue(name, value.HasValue ? value.Value : DBNull.Value);
    }

    public static void AddNullable(SqliteCommand command, string name, long? value)
    {
        command.Parameters.AddWithValue(name, value.HasValue ? value.Value : DBNull.Value);
    }

    public static void AddNullable(SqliteCommand command, string name, DateTime? value)
    {
        command.Parameters.AddWithValue(name, value.HasValue ? UtcTime.Format(value.Value) : DBNull.Value);
    }

    public static void AddNullable(SqliteCommand command, string name, string? value)
    {
        command.Parameters.AddWithValue(name, string.IsNullOrEmpty(value) ? DBNull.Value : value);
    }
}
