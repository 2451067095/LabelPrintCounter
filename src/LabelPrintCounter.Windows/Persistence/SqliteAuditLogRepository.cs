using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;
using Microsoft.Data.Sqlite;

namespace LabelPrintCounter.Windows.Persistence;

public sealed class SqliteAuditLogRepository : IAuditLogRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteAuditLogRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task AddRangeAsync(IReadOnlyList<AuditLogRecord> records, CancellationToken cancellationToken)
    {
        if (records.Count == 0)
        {
            return;
        }

        await using var connection = _factory.Open();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var record in records)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                INSERT INTO audit_log (
                    job_db_id, job_key, action, field_name, old_value, new_value,
                    operator_name, operated_at_utc, notes
                ) VALUES (
                    $job, $job_key, $action, $field, $old, $new, $operator, $operated, $notes
                );
                """;
            command.Parameters.AddWithValue("$job", record.JobDbId);
            command.Parameters.AddWithValue("$job_key", record.JobKey ?? string.Empty);
            command.Parameters.AddWithValue("$action", record.Action ?? string.Empty);
            command.Parameters.AddWithValue("$field", record.FieldName ?? string.Empty);
            command.Parameters.AddWithValue("$old", record.OldValue ?? string.Empty);
            command.Parameters.AddWithValue("$new", record.NewValue ?? string.Empty);
            command.Parameters.AddWithValue("$operator", record.OperatorName ?? string.Empty);
            command.Parameters.AddWithValue("$operated", UtcTime.Format(record.OperatedAtUtc));
            command.Parameters.AddWithValue("$notes", record.Notes ?? string.Empty);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AuditLogRecord>> GetByJobAsync(long jobDbId, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, job_db_id, job_key, action, field_name, old_value, new_value,
                   operator_name, operated_at_utc, notes
            FROM audit_log
            WHERE job_db_id = $job
            ORDER BY operated_at_utc, id;
            """;
        command.Parameters.AddWithValue("$job", jobDbId);
        var result = new List<AuditLogRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new AuditLogRecord
            {
                Id = reader.GetInt64(0),
                JobDbId = reader.GetInt64(1),
                JobKey = reader.GetString(2),
                Action = reader.GetString(3),
                FieldName = reader.GetString(4),
                OldValue = reader.GetString(5),
                NewValue = reader.GetString(6),
                OperatorName = reader.GetString(7),
                OperatedAtUtc = UtcTime.Parse(reader.GetString(8)),
                Notes = reader.GetString(9),
            });
        }

        return result;
    }
}
