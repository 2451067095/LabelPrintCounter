using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;
using Microsoft.Data.Sqlite;
using System.Text;

namespace LabelPrintCounter.Windows.Persistence;

public sealed class SqlitePrintJobRepository : IPrintJobRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqlitePrintJobRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    private const string JobColumns = """
        id, job_key, printer_name, printer_name_norm, job_id, document_name, template_name, user_name, machine_name,
        submitted_at_utc, first_seen_utc, last_updated_utc, disappeared_at_utc, ended_at_utc,
        total_pages, pages_printed, pages_printed_peak, status, is_terminal, copies, template_expected_pages,
        last_job_status_flags, last_printer_status_flags, job_size_bytes, port_name, driver_name, comment,
        category, category_source, registered_quantity, quantity_source, quantity_confidence, needs_review,
        is_reprint, reprint_of_job_id, had_interruption, recovered, deleting_seen, error_message, notes, source,
        eventlog_outcome, eventlog_pages, eventlog_event_time_utc, eventlog_record_id
        """;

    public async Task<long> InsertAsync(PrintJobRecord record, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO print_jobs (
                job_key, printer_name, printer_name_norm, job_id, document_name, template_name, user_name, machine_name,
                submitted_at_utc, first_seen_utc, last_updated_utc, disappeared_at_utc, ended_at_utc,
                total_pages, pages_printed, pages_printed_peak, status, is_terminal, copies, template_expected_pages,
                last_job_status_flags, last_printer_status_flags, job_size_bytes, port_name, driver_name, comment,
                category, category_source, registered_quantity, quantity_source, quantity_confidence, needs_review,
                is_reprint, reprint_of_job_id, had_interruption, recovered, deleting_seen, error_message, notes, source,
                eventlog_outcome, eventlog_pages, eventlog_event_time_utc, eventlog_record_id
            ) VALUES (
                $job_key, $printer_name, $printer_name_norm, $job_id, $document_name, $template_name, $user_name, $machine_name,
                $submitted_at_utc, $first_seen_utc, $last_updated_utc, $disappeared_at_utc, $ended_at_utc,
                $total_pages, $pages_printed, $pages_printed_peak, $status, $is_terminal, $copies, $template_expected_pages,
                $last_job_status_flags, $last_printer_status_flags, $job_size_bytes, $port_name, $driver_name, $comment,
                $category, $category_source, $registered_quantity, $quantity_source, $quantity_confidence, $needs_review,
                $is_reprint, $reprint_of_job_id, $had_interruption, $recovered, $deleting_seen, $error_message, $notes, $source,
                $eventlog_outcome, $eventlog_pages, $eventlog_event_time_utc, $eventlog_record_id
            );
            SELECT last_insert_rowid();
            """;
        AddJobParameters(command, record);
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        record.Id = id;
        return id;
    }

    public async Task UpdateAsync(PrintJobRecord record, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE print_jobs SET
                job_key = $job_key,
                printer_name = $printer_name,
                printer_name_norm = $printer_name_norm,
                job_id = $job_id,
                document_name = $document_name,
                template_name = $template_name,
                user_name = $user_name,
                machine_name = $machine_name,
                submitted_at_utc = $submitted_at_utc,
                first_seen_utc = $first_seen_utc,
                last_updated_utc = $last_updated_utc,
                disappeared_at_utc = $disappeared_at_utc,
                ended_at_utc = $ended_at_utc,
                total_pages = $total_pages,
                copies = $copies,
                template_expected_pages = $template_expected_pages,
                pages_printed = $pages_printed,
                pages_printed_peak = $pages_printed_peak,
                status = $status,
                is_terminal = $is_terminal,
                last_job_status_flags = $last_job_status_flags,
                last_printer_status_flags = $last_printer_status_flags,
                job_size_bytes = $job_size_bytes,
                port_name = $port_name,
                driver_name = $driver_name,
                comment = $comment,
                category = $category,
                category_source = $category_source,
                registered_quantity = $registered_quantity,
                quantity_source = $quantity_source,
                quantity_confidence = $quantity_confidence,
                needs_review = $needs_review,
                is_reprint = $is_reprint,
                reprint_of_job_id = $reprint_of_job_id,
                had_interruption = $had_interruption,
                recovered = $recovered,
                deleting_seen = $deleting_seen,
                error_message = $error_message,
                notes = $notes,
                source = $source,
                eventlog_outcome = $eventlog_outcome,
                eventlog_pages = $eventlog_pages,
                eventlog_event_time_utc = $eventlog_event_time_utc,
                eventlog_record_id = $eventlog_record_id
            WHERE id = $id;
            """;
        AddJobParameters(command, record);
        command.Parameters.AddWithValue("$id", record.Id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM print_jobs WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    public async Task<PrintJobRecord?> GetByIdAsync(long id, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {JobColumns} FROM print_jobs WHERE id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadJob(reader) : null;
    }

    public async Task<PrintJobRecord?> GetByKeyAsync(string jobKey, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {JobColumns} FROM print_jobs WHERE job_key = $key LIMIT 1;";
        command.Parameters.AddWithValue("$key", jobKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadJob(reader) : null;
    }

    public async Task<IReadOnlyList<PrintJobRecord>> GetActiveAsync(CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {JobColumns} FROM print_jobs WHERE is_terminal = 0 ORDER BY first_seen_utc, id;";
        return await ReadListAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PrintJobRecord>> FindRecentByJobIdAsync(
        string printerName, int jobId, DateTime updatedSinceUtc, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {JobColumns} FROM print_jobs
            WHERE printer_name_norm = $printer AND job_id = $jobId AND last_updated_utc >= $since
            ORDER BY last_updated_utc DESC, id DESC
            LIMIT 100;
            """;
        command.Parameters.AddWithValue("$printer", JobIdentity.NormalizePrinter(printerName));
        command.Parameters.AddWithValue("$jobId", jobId);
        command.Parameters.AddWithValue("$since", UtcTime.Format(updatedSinceUtc));
        return await ReadListAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PrintJobRecord>> FindByPrinterAndJobIdAsync(
        string printerName, int jobId, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {JobColumns} FROM print_jobs
            WHERE printer_name_norm = $printer AND job_id = $jobId
            ORDER BY last_updated_utc DESC, id DESC
            LIMIT 100;
            """;
        command.Parameters.AddWithValue("$printer", JobIdentity.NormalizePrinter(printerName));
        command.Parameters.AddWithValue("$jobId", jobId);
        return await ReadListAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PrintJobRecord>> FindRecentByDocumentAsync(
        string printerName, string documentName, DateTime updatedSinceUtc, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {JobColumns} FROM print_jobs
            WHERE printer_name_norm = $printer
              AND trim(lower(document_name)) = trim(lower($document))
              AND last_updated_utc >= $since
            ORDER BY last_updated_utc DESC, id DESC
            LIMIT 100;
            """;
        command.Parameters.AddWithValue("$printer", JobIdentity.NormalizePrinter(printerName));
        command.Parameters.AddWithValue("$document", documentName ?? string.Empty);
        command.Parameters.AddWithValue("$since", UtcTime.Format(updatedSinceUtc));
        return await ReadListAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PrintJobRecord>> FindReprintCandidatesAsync(
        string printerName, string documentName, string templateName, DateTime sinceUtc, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {JobColumns} FROM print_jobs
            WHERE printer_name_norm = $printer
              AND is_terminal = 1
              AND status IN ('Cancelled', 'Failed', 'NotPrinted', 'PartiallyPrinted', 'PendingConfirmation')
              AND COALESCE(ended_at_utc, last_updated_utc) >= $since
              AND (
                    (trim(lower($template)) <> '' AND lower(trim(template_name)) = lower(trim($template)))
                    OR
                    (trim(lower($template)) = '' AND template_name = '' AND trim(lower(document_name)) = trim(lower($document)))
              )
            ORDER BY COALESCE(ended_at_utc, last_updated_utc) DESC, id DESC
            LIMIT 20;
            """;
        command.Parameters.AddWithValue("$printer", JobIdentity.NormalizePrinter(printerName));
        command.Parameters.AddWithValue("$document", documentName ?? string.Empty);
        command.Parameters.AddWithValue("$template", templateName ?? string.Empty);
        command.Parameters.AddWithValue("$since", UtcTime.Format(sinceUtc));
        return await ReadListAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PrintJobRecord>> QueryAsync(JobQuery query, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        var builder = new System.Text.StringBuilder();
        builder.Append("SELECT ").Append(JobColumns).Append(" FROM print_jobs WHERE 1=1");
        if (!query.IncludeActive)
        {
            builder.Append(" AND is_terminal = 1");
        }

        if (query.FromUtc.HasValue)
        {
            builder.Append(" AND first_seen_utc >= $from");
            command.Parameters.AddWithValue("$from", UtcTime.Format(query.FromUtc.Value));
        }

        if (query.ToUtc.HasValue)
        {
            builder.Append(" AND first_seen_utc < $to");
            command.Parameters.AddWithValue("$to", UtcTime.Format(query.ToUtc.Value));
        }

        if (!string.IsNullOrWhiteSpace(query.PrinterName))
        {
            builder.Append(" AND printer_name_norm = $printer");
            command.Parameters.AddWithValue("$printer", JobIdentity.NormalizePrinter(query.PrinterName));
        }

        if (!string.IsNullOrWhiteSpace(query.Category))
        {
            builder.Append(" AND category = $category");
            command.Parameters.AddWithValue("$category", query.Category.Trim());
        }

        if (query.Status.HasValue)
        {
            builder.Append(" AND status = $status");
            command.Parameters.AddWithValue("$status", query.Status.Value.ToString());
        }

        if (query.OnlyNeedsReview)
        {
            builder.Append(" AND needs_review = 1");
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            builder.Append("""
                 AND (
                    instr(lower(document_name), lower($search)) > 0 OR
                    instr(lower(template_name), lower($search)) > 0 OR
                    instr(lower(printer_name), lower($search)) > 0 OR
                    instr(lower(user_name), lower($search)) > 0 OR
                    instr(lower(category), lower($search)) > 0 OR
                    instr(CAST(job_id AS TEXT), $search) > 0
                 )
                """);
            command.Parameters.AddWithValue("$search", search);
        }

        builder.Append(" ORDER BY first_seen_utc DESC, id DESC LIMIT $limit;");
        command.Parameters.AddWithValue("$limit", Math.Clamp(query.Limit, 1, 100_000));
        command.CommandText = builder.ToString();
        return await ReadListAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PrintJobRecord>> GetJobsForAutoClassificationAsync(CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {JobColumns} FROM print_jobs
            WHERE category_source <> 'Manual'
            ORDER BY first_seen_utc, id;
            """;
        return await ReadListAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> GetPrinterNamesAsync(CancellationToken cancellationToken)
    {
        return await ReadStringListAsync(
            "SELECT DISTINCT printer_name FROM print_jobs WHERE printer_name <> '' ORDER BY printer_name;",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> GetCategoriesAsync(CancellationToken cancellationToken)
    {
        return await ReadStringListAsync(
            "SELECT DISTINCT category FROM print_jobs WHERE category <> '' ORDER BY category;",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<JobStatisticsSummary> GetSummaryAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? printerNames = null)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        var printerFilter = BuildPrinterFilter(command, printerNames);
        command.CommandText = $"""
            SELECT
                COUNT(*) AS job_count,
                COALESCE(SUM(registered_quantity), 0) AS qty,
                COALESCE(SUM(total_pages), 0) AS total_pages,
                COALESCE(SUM(CASE WHEN status = 'Completed' THEN 1 ELSE 0 END), 0) AS completed,
                COALESCE(SUM(CASE WHEN status = 'CompletedAfterRecovery' THEN 1 ELSE 0 END), 0) AS recovered,
                COALESCE(SUM(CASE WHEN status = 'Cancelled' THEN 1 ELSE 0 END), 0) AS cancelled,
                COALESCE(SUM(CASE WHEN status = 'Failed' THEN 1 ELSE 0 END), 0) AS failed,
                COALESCE(SUM(CASE WHEN status = 'NotPrinted' THEN 1 ELSE 0 END), 0) AS not_printed,
                COALESCE(SUM(CASE WHEN status = 'PartiallyPrinted' THEN 1 ELSE 0 END), 0) AS partial,
                COALESCE(SUM(CASE WHEN status = 'PendingConfirmation' THEN 1 ELSE 0 END), 0) AS pending,
                COALESCE(SUM(CASE WHEN needs_review = 1 THEN 1 ELSE 0 END), 0) AS needs_review
            FROM print_jobs
            WHERE is_terminal = 1 AND first_seen_utc >= $from AND first_seen_utc < $to{printerFilter};
            """;
        command.Parameters.AddWithValue("$from", UtcTime.Format(fromUtc));
        command.Parameters.AddWithValue("$to", UtcTime.Format(toUtc));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new JobStatisticsSummary();
        }

        return new JobStatisticsSummary
        {
            JobCount = (int)reader.GetInt64(reader.GetOrdinal("job_count")),
            RegisteredQuantity = reader.GetInt64(reader.GetOrdinal("qty")),
            TotalPages = reader.GetInt64(reader.GetOrdinal("total_pages")),
            CompletedCount = (int)reader.GetInt64(reader.GetOrdinal("completed")),
            CompletedAfterRecoveryCount = (int)reader.GetInt64(reader.GetOrdinal("recovered")),
            CancelledCount = (int)reader.GetInt64(reader.GetOrdinal("cancelled")),
            FailedCount = (int)reader.GetInt64(reader.GetOrdinal("failed")),
            NotPrintedCount = (int)reader.GetInt64(reader.GetOrdinal("not_printed")),
            PartiallyPrintedCount = (int)reader.GetInt64(reader.GetOrdinal("partial")),
            PendingConfirmationCount = (int)reader.GetInt64(reader.GetOrdinal("pending")),
            NeedsReviewCount = (int)reader.GetInt64(reader.GetOrdinal("needs_review")),
        };
    }

    public async Task<IReadOnlyList<CategoryStat>> GetCategoryStatsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? printerNames = null)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        var printerFilter = BuildPrinterFilter(command, printerNames);
        command.CommandText = $"""
            SELECT category,
                   COUNT(*) AS job_count,
                   COALESCE(SUM(registered_quantity), 0) AS qty,
                   COALESCE(SUM(total_pages), 0) AS total_pages,
                   COALESCE(SUM(CASE WHEN status IN ('Completed', 'CompletedAfterRecovery') THEN 1 ELSE 0 END), 0) AS completed
            FROM print_jobs
            WHERE is_terminal = 1 AND first_seen_utc >= $from AND first_seen_utc < $to{printerFilter}
            GROUP BY category
            ORDER BY qty DESC, job_count DESC, category;
            """;
        command.Parameters.AddWithValue("$from", UtcTime.Format(fromUtc));
        command.Parameters.AddWithValue("$to", UtcTime.Format(toUtc));
        var result = new List<CategoryStat>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new CategoryStat
            {
                Category = reader.GetString(0),
                JobCount = (int)reader.GetInt64(1),
                RegisteredQuantity = reader.GetInt64(2),
                TotalPages = reader.GetInt64(3),
                CompletedCount = (int)reader.GetInt64(4),
            });
        }

        return result;
    }

    public async Task<IReadOnlyList<PrinterStat>> GetPrinterStatsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? printerNames = null)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        var printerFilter = BuildPrinterFilter(command, printerNames);
        command.CommandText = $"""
            SELECT printer_name,
                   COUNT(*) AS job_count,
                   COALESCE(SUM(registered_quantity), 0) AS qty,
                   COALESCE(SUM(CASE WHEN status IN ('Completed', 'CompletedAfterRecovery') THEN 1 ELSE 0 END), 0) AS completed,
                   COALESCE(SUM(CASE WHEN status = 'Cancelled' THEN 1 ELSE 0 END), 0) AS cancelled,
                   COALESCE(SUM(CASE WHEN status = 'Failed' THEN 1 ELSE 0 END), 0) AS failed,
                   COALESCE(SUM(CASE WHEN status = 'NotPrinted' THEN 1 ELSE 0 END), 0) AS not_printed,
                   COALESCE(SUM(CASE WHEN status = 'PartiallyPrinted' THEN 1 ELSE 0 END), 0) AS partial,
                   COALESCE(SUM(CASE WHEN status = 'PendingConfirmation' THEN 1 ELSE 0 END), 0) AS pending
            FROM print_jobs
            WHERE is_terminal = 1 AND first_seen_utc >= $from AND first_seen_utc < $to{printerFilter}
            GROUP BY printer_name
            ORDER BY job_count DESC, printer_name;
            """;
        command.Parameters.AddWithValue("$from", UtcTime.Format(fromUtc));
        command.Parameters.AddWithValue("$to", UtcTime.Format(toUtc));
        var result = new List<PrinterStat>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new PrinterStat
            {
                PrinterName = reader.GetString(0),
                JobCount = (int)reader.GetInt64(1),
                RegisteredQuantity = reader.GetInt64(2),
                CompletedCount = (int)reader.GetInt64(3),
                CancelledCount = (int)reader.GetInt64(4),
                FailedCount = (int)reader.GetInt64(5),
                NotPrintedCount = (int)reader.GetInt64(6),
                PartiallyPrintedCount = (int)reader.GetInt64(7),
                PendingConfirmationCount = (int)reader.GetInt64(8),
            });
        }

        return result;
    }

    public async Task<IReadOnlyList<LabelStat>> GetLabelStatsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken,
        bool groupByTemplate = false, IReadOnlyCollection<string>? printerNames = null)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        var labelExpression = groupByTemplate
            ? "TRIM(COALESCE(NULLIF(TRIM(template_name), ''), document_name))"
            : "TRIM(COALESCE(NULLIF(TRIM(document_name), ''), template_name))";
        var printerFilter = BuildPrinterFilter(command, printerNames);
        command.CommandText = $"""
            SELECT {labelExpression} AS label_name,
                   COUNT(*) AS job_count,
                   COALESCE(SUM(registered_quantity), 0) AS qty,
                   COALESCE(SUM(total_pages), 0) AS total_pages,
                   COALESCE(SUM(CASE WHEN status IN ('Completed', 'CompletedAfterRecovery') THEN 1 ELSE 0 END), 0) AS completed,
                   COALESCE(SUM(CASE WHEN status IN ('Cancelled', 'Failed', 'NotPrinted', 'PartiallyPrinted', 'PendingConfirmation') THEN 1 ELSE 0 END), 0) AS abnormal,
                   MAX(COALESCE(ended_at_utc, last_updated_utc)) AS last_at
            FROM print_jobs
            WHERE is_terminal = 1 AND first_seen_utc >= $from AND first_seen_utc < $to{printerFilter}
            GROUP BY label_name COLLATE NOCASE
            ORDER BY qty DESC, job_count DESC, label_name;
            """;
        command.Parameters.AddWithValue("$from", UtcTime.Format(fromUtc));
        command.Parameters.AddWithValue("$to", UtcTime.Format(toUtc));
        var result = new List<LabelStat>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var lastAt = reader.IsDBNull(6) ? string.Empty : reader.GetString(6);
            result.Add(new LabelStat
            {
                LabelName = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                JobCount = (int)reader.GetInt64(1),
                RegisteredQuantity = reader.GetInt64(2),
                TotalPages = reader.GetInt64(3),
                CompletedCount = (int)reader.GetInt64(4),
                AbnormalCount = (int)reader.GetInt64(5),
                LastPrintedAtUtc = string.IsNullOrWhiteSpace(lastAt) ? null : UtcTime.Parse(lastAt),
            });
        }

        return result;
    }

    private static string BuildPrinterFilter(
        SqliteCommand command,
        IReadOnlyCollection<string>? printerNames)
    {
        if (printerNames is null || printerNames.Count == 0)
        {
            return string.Empty;
        }

        var names = printerNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(JobIdentity.NormalizePrinter)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (names.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(" AND printer_name_norm IN (");
        for (var i = 0; i < names.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            var parameterName = "$printer" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            builder.Append(parameterName);
            command.Parameters.AddWithValue(parameterName, names[i]);
        }

        builder.Append(')');
        return builder.ToString();
    }

    // ------------------------------------------------------------------

    private async Task<IReadOnlyList<PrintJobRecord>> ReadListAsync(
        SqliteCommand command, CancellationToken cancellationToken)
    {
        var result = new List<PrintJobRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(ReadJob(reader));
        }

        return result;
    }

    private async Task<IReadOnlyList<string>> ReadStringListAsync(string sql, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
            {
                result.Add(reader.GetString(0));
            }
        }

        return result;
    }

    private static PrintJobRecord ReadJob(SqliteDataReader reader)
    {
        var record = new PrintJobRecord
        {
            Id = SqliteValueHelpers.Long(reader, "id"),
            JobKey = SqliteValueHelpers.Str(reader, "job_key"),
            PrinterName = SqliteValueHelpers.Str(reader, "printer_name"),
            JobId = SqliteValueHelpers.Int(reader, "job_id"),
            DocumentName = SqliteValueHelpers.Str(reader, "document_name"),
            TemplateName = SqliteValueHelpers.Str(reader, "template_name"),
            UserName = SqliteValueHelpers.Str(reader, "user_name"),
            MachineName = SqliteValueHelpers.Str(reader, "machine_name"),
            SubmittedAtUtc = SqliteValueHelpers.NullableUtc(reader, "submitted_at_utc"),
            FirstSeenUtc = SqliteValueHelpers.Utc(reader, "first_seen_utc"),
            LastUpdatedUtc = SqliteValueHelpers.Utc(reader, "last_updated_utc"),
            DisappearedAtUtc = SqliteValueHelpers.NullableUtc(reader, "disappeared_at_utc"),
            EndedAtUtc = SqliteValueHelpers.NullableUtc(reader, "ended_at_utc"),
            TotalPages = SqliteValueHelpers.Int(reader, "total_pages"),
            Copies = SqliteValueHelpers.Int(reader, "copies"),
            TemplateExpectedPages = SqliteValueHelpers.Int(reader, "template_expected_pages"),
            PagesPrinted = SqliteValueHelpers.Int(reader, "pages_printed"),
            PagesPrintedPeak = SqliteValueHelpers.Int(reader, "pages_printed_peak"),
            Status = SqliteValueHelpers.Enum<JobLifecycleState>(reader, "status"),
            IsTerminal = SqliteValueHelpers.Bool(reader, "is_terminal"),
            LastJobStatusFlags = SqliteValueHelpers.UInt(reader, "last_job_status_flags"),
            LastPrinterStatusFlags = SqliteValueHelpers.UInt(reader, "last_printer_status_flags"),
            JobSizeBytes = SqliteValueHelpers.Long(reader, "job_size_bytes"),
            PortName = SqliteValueHelpers.Str(reader, "port_name"),
            DriverName = SqliteValueHelpers.Str(reader, "driver_name"),
            Comment = SqliteValueHelpers.Str(reader, "comment"),
            Category = SqliteValueHelpers.Str(reader, "category"),
            CategorySource = SqliteValueHelpers.Enum<CategorySource>(reader, "category_source"),
            RegisteredQuantity = SqliteValueHelpers.Int(reader, "registered_quantity"),
            QuantitySource = SqliteValueHelpers.Enum<QuantitySource>(reader, "quantity_source"),
            QuantityConfidence = SqliteValueHelpers.Enum<QuantityConfidence>(reader, "quantity_confidence"),
            NeedsReview = SqliteValueHelpers.Bool(reader, "needs_review"),
            IsReprint = SqliteValueHelpers.Bool(reader, "is_reprint"),
            ReprintOfJobId = SqliteValueHelpers.NullableLong(reader, "reprint_of_job_id"),
            HadInterruption = SqliteValueHelpers.Bool(reader, "had_interruption"),
            Recovered = SqliteValueHelpers.Bool(reader, "recovered"),
            DeletingSeen = SqliteValueHelpers.Bool(reader, "deleting_seen"),
            ErrorMessage = SqliteValueHelpers.Str(reader, "error_message"),
            Notes = SqliteValueHelpers.Str(reader, "notes"),
            Source = SqliteValueHelpers.Enum<JobRecordSource>(reader, "source"),
            EventLogOutcome = SqliteValueHelpers.Enum<EventLogOutcome>(reader, "eventlog_outcome"),
            EventLogPages = SqliteValueHelpers.NullableInt(reader, "eventlog_pages"),
            EventLogEventTimeUtc = SqliteValueHelpers.NullableUtc(reader, "eventlog_event_time_utc"),
            EventLogRecordId = SqliteValueHelpers.NullableLong(reader, "eventlog_record_id"),
        };
        return record;
    }

    private static void AddJobParameters(SqliteCommand command, PrintJobRecord record)
    {
        command.Parameters.AddWithValue("$job_key", record.JobKey);
        command.Parameters.AddWithValue("$printer_name", record.PrinterName);
        command.Parameters.AddWithValue("$printer_name_norm", JobIdentity.NormalizePrinter(record.PrinterName));
        command.Parameters.AddWithValue("$job_id", record.JobId);
        command.Parameters.AddWithValue("$document_name", record.DocumentName ?? string.Empty);
        command.Parameters.AddWithValue("$template_name", record.TemplateName ?? string.Empty);
        command.Parameters.AddWithValue("$user_name", record.UserName ?? string.Empty);
        command.Parameters.AddWithValue("$machine_name", record.MachineName ?? string.Empty);
        SqliteValueHelpers.AddNullable(command, "$submitted_at_utc", record.SubmittedAtUtc);
        command.Parameters.AddWithValue("$first_seen_utc", UtcTime.Format(record.FirstSeenUtc));
        command.Parameters.AddWithValue("$last_updated_utc", UtcTime.Format(record.LastUpdatedUtc));
        SqliteValueHelpers.AddNullable(command, "$disappeared_at_utc", record.DisappearedAtUtc);
        SqliteValueHelpers.AddNullable(command, "$ended_at_utc", record.EndedAtUtc);
        command.Parameters.AddWithValue("$total_pages", record.TotalPages);
        command.Parameters.AddWithValue("$copies", Math.Max(1, record.Copies));
        command.Parameters.AddWithValue("$template_expected_pages", Math.Max(0, record.TemplateExpectedPages));
        command.Parameters.AddWithValue("$pages_printed", record.PagesPrinted);
        command.Parameters.AddWithValue("$pages_printed_peak", record.PagesPrintedPeak);
        command.Parameters.AddWithValue("$status", record.Status.ToString());
        command.Parameters.AddWithValue("$is_terminal", record.IsTerminal ? 1 : 0);
        command.Parameters.AddWithValue("$last_job_status_flags", (long)record.LastJobStatusFlags);
        command.Parameters.AddWithValue("$last_printer_status_flags", (long)record.LastPrinterStatusFlags);
        command.Parameters.AddWithValue("$job_size_bytes", record.JobSizeBytes);
        command.Parameters.AddWithValue("$port_name", record.PortName ?? string.Empty);
        command.Parameters.AddWithValue("$driver_name", record.DriverName ?? string.Empty);
        command.Parameters.AddWithValue("$comment", record.Comment ?? string.Empty);
        command.Parameters.AddWithValue("$category", record.Category ?? DisplayText.DefaultCategory);
        command.Parameters.AddWithValue("$category_source", record.CategorySource.ToString());
        command.Parameters.AddWithValue("$registered_quantity", record.RegisteredQuantity);
        command.Parameters.AddWithValue("$quantity_source", record.QuantitySource.ToString());
        command.Parameters.AddWithValue("$quantity_confidence", record.QuantityConfidence.ToString());
        command.Parameters.AddWithValue("$needs_review", record.NeedsReview ? 1 : 0);
        command.Parameters.AddWithValue("$is_reprint", record.IsReprint ? 1 : 0);
        SqliteValueHelpers.AddNullable(command, "$reprint_of_job_id", record.ReprintOfJobId);
        command.Parameters.AddWithValue("$had_interruption", record.HadInterruption ? 1 : 0);
        command.Parameters.AddWithValue("$recovered", record.Recovered ? 1 : 0);
        command.Parameters.AddWithValue("$deleting_seen", record.DeletingSeen ? 1 : 0);
        command.Parameters.AddWithValue("$error_message", record.ErrorMessage ?? string.Empty);
        command.Parameters.AddWithValue("$notes", record.Notes ?? string.Empty);
        command.Parameters.AddWithValue("$source", record.Source.ToString());
        command.Parameters.AddWithValue("$eventlog_outcome", record.EventLogOutcome.ToString());
        SqliteValueHelpers.AddNullable(command, "$eventlog_pages", record.EventLogPages);
        SqliteValueHelpers.AddNullable(command, "$eventlog_event_time_utc", record.EventLogEventTimeUtc);
        SqliteValueHelpers.AddNullable(command, "$eventlog_record_id", record.EventLogRecordId);
    }
}
