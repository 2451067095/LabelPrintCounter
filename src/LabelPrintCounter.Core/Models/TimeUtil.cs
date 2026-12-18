using System.Globalization;

namespace LabelPrintCounter.Core.Models;

public static class UtcTime
{
    public const string DbFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static string Format(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString(DbFormat, CultureInfo.InvariantCulture);

    public static string? Format(DateTime? utc) => utc.HasValue ? Format(utc.Value) : null;

    public static DateTime Parse(string value)
    {
        var parsed = DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return parsed.Kind switch
        {
            DateTimeKind.Utc => parsed,
            DateTimeKind.Local => parsed.ToUniversalTime(),
            _ => DateTime.SpecifyKind(parsed, DateTimeKind.Utc),
        };
    }

    public static DateTime? ParseNullable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : Parse(value);

    public static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
