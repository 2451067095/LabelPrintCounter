using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;
using Microsoft.Data.Sqlite;

namespace LabelPrintCounter.Windows.Persistence;

public sealed class SqlitePrintEventRepository : IPrintEventRepository
{
    private readonly SqliteConnectionFactory _factory;
    private static readonly string AnomalyTypesSql = string.Join(", ",
        Enum.GetValues<PrintEventType>()
            .Where(EventKinds.IsAnomaly)
            .Select(type => $"'{type}'"));

    private const string EventColumns = """
        id, job_db_id, job_key, printer_name, printer_name_norm, job_id, document_name,
        event_type, event_time_utc, error_code, error_description, pages, notes, source,
        source_event_key, recorded_at_utc
        """;

    public SqlitePrintEventRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task<long> InsertAsync(PrintEventRecord record, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO print_events (
                job_db_id, job_key, printer_name, printer_name_norm, job_id, document_name,
                event_type, event_time_utc, error_code, error_description, pages, notes, source,
                source_event_key, recorded_at_utc
            ) VALUES (
                $job_db_id, $job_key, $printer_name, $printer_name_norm, $job_id, $document_name,
                $event_type, $event_time_utc, $error_code, $error_description, $pages, $notes, $source,
                $source_event_key, $recorded_at_utc
            )
            ON CONFLICT(source_event_key) DO NOTHING;
            """;
        SqliteValueHelpers.AddNullable(command, "$job_db_id", record.JobDbId);
        command.Parameters.AddWithValue("$job_key", record.JobKey ?? string.Empty);
        command.Parameters.AddWithValue("$printer_name", record.PrinterName ?? string.Empty);
        command.Parameters.AddWithValue("$printer_name_norm", JobIdentity.NormalizePrinter(record.PrinterName));
        SqliteValueHelpers.AddNullable(command, "$job_id", record.JobId);
        command.Parameters.AddWithValue("$document_name", record.DocumentName ?? string.Empty);
        command.Parameters.AddWithValue("$event_type", record.EventType.ToString());
        command.Parameters.AddWithValue("$event_time_utc", UtcTime.Format(record.EventTimeUtc));
        command.Parameters.AddWithValue("$error_code", record.ErrorCode ?? string.Empty);
        command.Parameters.AddWithValue("$error_description", record.ErrorDescription ?? string.Empty);
        SqliteValueHelpers.AddNullable(command, "$pages", record.Pages);
        command.Parameters.AddWithValue("$notes", record.Notes ?? string.Empty);
        command.Parameters.AddWithValue("$source", record.Source.ToString());
        SqliteValueHelpers.AddNullable(command, "$source_event_key", record.SourceEventKey);
        command.Parameters.AddWithValue("$recorded_at_utc", UtcTime.Format(record.RecordedAtUtc));

        var inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (inserted == 0)
        {
            return 0;
        }

        await using var idCommand = connection.CreateCommand();
        idCommand.CommandText = "SELECT last_insert_rowid();";
        var id = Convert.ToInt64(await idCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        record.Id = id;
        return id;
    }

    public async Task<IReadOnlyList<PrintEventRecord>> QueryAsync(
        EventQuery query, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        var builder = new System.Text.StringBuilder();
        builder.Append("SELECT ").Append(EventColumns).Append(" FROM print_events WHERE 1=1");

        if (query.OnlyAnomalies)
        {
            builder.Append(" AND event_type IN (").Append(AnomalyTypesSql).Append(')');
        }

        if (query.FromUtc.HasValue)
        {
            builder.Append(" AND event_time_utc >= $from");
            command.Parameters.AddWithValue("$from", UtcTime.Format(query.FromUtc.Value));
        }

        if (query.ToUtc.HasValue)
        {
            builder.Append(" AND event_time_utc < $to");
            command.Parameters.AddWithValue("$to", UtcTime.Format(query.ToUtc.Value));
        }

        if (!string.IsNullOrWhiteSpace(query.PrinterName))
        {
            builder.Append(" AND printer_name_norm = $printer");
            command.Parameters.AddWithValue("$printer", JobIdentity.NormalizePrinter(query.PrinterName));
        }

        if (query.EventType.HasValue)
        {
            builder.Append(" AND event_type = $type");
            command.Parameters.AddWithValue("$type", query.EventType.Value.ToString());
        }

        if (query.JobDbId.HasValue)
        {
            builder.Append(" AND job_db_id = $jobDbId");
            command.Parameters.AddWithValue("$jobDbId", query.JobDbId.Value);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            builder.Append("""
                 AND (
                    instr(lower(document_name), lower($search)) > 0 OR
                    instr(lower(printer_name), lower($search)) > 0 OR
                    instr(lower(error_code), lower($search)) > 0 OR
                    instr(lower(error_description), lower($search)) > 0 OR
                    instr(lower(notes), lower($search)) > 0
                 )
                """);
            command.Parameters.AddWithValue("$search", query.Search.Trim());
        }

        builder.Append(" ORDER BY event_time_utc DESC, id DESC LIMIT $limit;");
        command.Parameters.AddWithValue("$limit", Math.Clamp(query.Limit, 1, 100_000));
        command.CommandText = builder.ToString();

        var result = new List<PrintEventRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(ReadEvent(reader));
        }

        return result;
    }

    public async Task<IReadOnlyList<PrintEventRecord>> GetByJobAsync(long jobDbId, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {EventColumns} FROM print_events WHERE job_db_id = $job ORDER BY event_time_utc, id;";
        command.Parameters.AddWithValue("$job", jobDbId);
        var result = new List<PrintEventRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(ReadEvent(reader));
        }

        return result;
    }

    public async Task<bool> ReassignJobAsync(
        long eventId,
        long jobDbId,
        string jobKey,
        string documentName,
        string notes,
        CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE print_events
            SET job_db_id = $jobDbId, job_key = $jobKey, document_name = $documentName, notes = $notes
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$jobDbId", jobDbId);
        command.Parameters.AddWithValue("$jobKey", jobKey);
        command.Parameters.AddWithValue("$documentName", documentName);
        command.Parameters.AddWithValue("$notes", notes);
        command.Parameters.AddWithValue("$id", eventId);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    private static PrintEventRecord ReadEvent(SqliteDataReader reader) => new()
    {
        Id = SqliteValueHelpers.Long(reader, "id"),
        JobDbId = SqliteValueHelpers.NullableLong(reader, "job_db_id"),
        JobKey = SqliteValueHelpers.Str(reader, "job_key"),
        PrinterName = SqliteValueHelpers.Str(reader, "printer_name"),
        JobId = SqliteValueHelpers.NullableInt(reader, "job_id"),
        DocumentName = SqliteValueHelpers.Str(reader, "document_name"),
        EventType = SqliteValueHelpers.Enum<PrintEventType>(reader, "event_type"),
        EventTimeUtc = SqliteValueHelpers.Utc(reader, "event_time_utc"),
        ErrorCode = SqliteValueHelpers.Str(reader, "error_code"),
        ErrorDescription = SqliteValueHelpers.Str(reader, "error_description"),
        Pages = SqliteValueHelpers.NullableInt(reader, "pages"),
        Notes = SqliteValueHelpers.Str(reader, "notes"),
        Source = SqliteValueHelpers.Enum<EventSource>(reader, "source"),
        SourceEventKey = SqliteValueHelpers.Str(reader, "source_event_key") is { Length: > 0 } key ? key : null,
        RecordedAtUtc = SqliteValueHelpers.Utc(reader, "recorded_at_utc"),
    };
}
