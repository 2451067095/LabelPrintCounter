using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Windows.Persistence;

public sealed class SqlitePrinterRepository : IPrinterRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqlitePrinterRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task UpsertAsync(
        PrinterSnapshot printer, DateTime firstSeenUtc, DateTime lastSeenUtc, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO printers (
                printer_name, server_name, port_name, driver_name, comment,
                status_flags, attributes, is_default, is_offline, is_paper_out, job_count,
                first_seen_utc, last_seen_utc
            ) VALUES (
                $name, $server, $port, $driver, $comment,
                $status, $attributes, $default, $offline, $paperout, $jobs,
                $first, $last
            )
            ON CONFLICT(printer_name) DO UPDATE SET
                server_name = excluded.server_name,
                port_name = excluded.port_name,
                driver_name = excluded.driver_name,
                comment = excluded.comment,
                status_flags = excluded.status_flags,
                attributes = excluded.attributes,
                is_default = excluded.is_default,
                is_offline = excluded.is_offline,
                is_paper_out = excluded.is_paper_out,
                job_count = excluded.job_count,
                last_seen_utc = excluded.last_seen_utc;
            """;
        command.Parameters.AddWithValue("$name", printer.PrinterName);
        command.Parameters.AddWithValue("$server", printer.ServerName ?? string.Empty);
        command.Parameters.AddWithValue("$port", printer.PortName ?? string.Empty);
        command.Parameters.AddWithValue("$driver", printer.DriverName ?? string.Empty);
        command.Parameters.AddWithValue("$comment", printer.Comment ?? string.Empty);
        command.Parameters.AddWithValue("$status", (long)printer.StatusFlags);
        command.Parameters.AddWithValue("$attributes", (long)printer.Attributes);
        command.Parameters.AddWithValue("$default", printer.IsDefault ? 1 : 0);
        command.Parameters.AddWithValue("$offline", printer.IsOffline ? 1 : 0);
        command.Parameters.AddWithValue("$paperout", printer.IsPaperOut ? 1 : 0);
        command.Parameters.AddWithValue("$jobs", printer.Jobs.Count);
        command.Parameters.AddWithValue("$first", UtcTime.Format(firstSeenUtc));
        command.Parameters.AddWithValue("$last", UtcTime.Format(lastSeenUtc));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PrinterSnapshot>> GetAllAsync(CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT printer_name, server_name, port_name, driver_name, comment,
                   status_flags, attributes, is_default, is_offline, is_paper_out, job_count,
                   first_seen_utc, last_seen_utc
            FROM printers
            ORDER BY printer_name;
            """;
        var result = new List<PrinterSnapshot>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var attributes = unchecked((uint)reader.GetInt64(6));
            result.Add(new PrinterSnapshot
            {
                PrinterName = reader.GetString(0),
                ServerName = reader.GetString(1),
                PortName = reader.GetString(2),
                DriverName = reader.GetString(3),
                Comment = reader.GetString(4),
                StatusFlags = unchecked((uint)reader.GetInt64(5)),
                Attributes = attributes,
                IsDefault = reader.GetInt64(7) != 0,
                IsLocal = (attributes & PrinterStatusFlags.AttributeLocal) != 0,
                IsNetwork = (attributes & PrinterStatusFlags.AttributeNetwork) != 0,
                FirstSeenUtc = UtcTime.Parse(reader.GetString(11)),
                LastSeenUtc = UtcTime.Parse(reader.GetString(12)),
            });
        }

        return result;
    }
}
