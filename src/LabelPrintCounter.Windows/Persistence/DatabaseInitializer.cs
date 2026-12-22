using LabelPrintCounter.Core.Models;
using Microsoft.Data.Sqlite;

namespace LabelPrintCounter.Windows.Persistence;

/// <summary>v3 持久化打印份数和每份页数，支持重启恢复与延迟补录。</summary>
public static class DatabaseInitializer
{
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS printers (
            printer_name TEXT PRIMARY KEY,
            server_name TEXT NOT NULL DEFAULT '',
            port_name TEXT NOT NULL DEFAULT '',
            driver_name TEXT NOT NULL DEFAULT '',
            comment TEXT NOT NULL DEFAULT '',
            status_flags INTEGER NOT NULL DEFAULT 0,
            attributes INTEGER NOT NULL DEFAULT 0,
            is_default INTEGER NOT NULL DEFAULT 0,
            is_offline INTEGER NOT NULL DEFAULT 0,
            is_paper_out INTEGER NOT NULL DEFAULT 0,
            job_count INTEGER NOT NULL DEFAULT 0,
            first_seen_utc TEXT NOT NULL,
            last_seen_utc TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS print_jobs (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            job_key TEXT NOT NULL UNIQUE,
            printer_name TEXT NOT NULL,
            printer_name_norm TEXT NOT NULL,
            job_id INTEGER NOT NULL,
            document_name TEXT NOT NULL DEFAULT '',
            template_name TEXT NOT NULL DEFAULT '',
            user_name TEXT NOT NULL DEFAULT '',
            machine_name TEXT NOT NULL DEFAULT '',
            submitted_at_utc TEXT NULL,
            first_seen_utc TEXT NOT NULL,
            last_updated_utc TEXT NOT NULL,
            disappeared_at_utc TEXT NULL,
            ended_at_utc TEXT NULL,
            total_pages INTEGER NOT NULL DEFAULT 0,
            pages_printed INTEGER NOT NULL DEFAULT 0,
            pages_printed_peak INTEGER NOT NULL DEFAULT 0,
            status TEXT NOT NULL,
            is_terminal INTEGER NOT NULL DEFAULT 0,
            last_job_status_flags INTEGER NOT NULL DEFAULT 0,
            last_printer_status_flags INTEGER NOT NULL DEFAULT 0,
            job_size_bytes INTEGER NOT NULL DEFAULT 0,
            port_name TEXT NOT NULL DEFAULT '',
            driver_name TEXT NOT NULL DEFAULT '',
            comment TEXT NOT NULL DEFAULT '',
            category TEXT NOT NULL DEFAULT '未分类',
            category_source TEXT NOT NULL DEFAULT 'Default',
            registered_quantity INTEGER NOT NULL DEFAULT 0,
            quantity_source TEXT NOT NULL DEFAULT 'Unknown',
            quantity_confidence TEXT NOT NULL DEFAULT 'Pending',
            needs_review INTEGER NOT NULL DEFAULT 0,
            is_reprint INTEGER NOT NULL DEFAULT 0,
            reprint_of_job_id INTEGER NULL REFERENCES print_jobs(id) ON DELETE SET NULL,
            had_interruption INTEGER NOT NULL DEFAULT 0,
            recovered INTEGER NOT NULL DEFAULT 0,
            deleting_seen INTEGER NOT NULL DEFAULT 0,
            error_message TEXT NOT NULL DEFAULT '',
            notes TEXT NOT NULL DEFAULT '',
            source TEXT NOT NULL DEFAULT 'Spooler',
            eventlog_outcome TEXT NOT NULL DEFAULT 'None',
            eventlog_pages INTEGER NULL,
            eventlog_event_time_utc TEXT NULL,
            eventlog_record_id INTEGER NULL
        );

        CREATE INDEX IF NOT EXISTS ix_print_jobs_active
            ON print_jobs(is_terminal, printer_name_norm, job_id);
        CREATE INDEX IF NOT EXISTS ix_print_jobs_first_seen
            ON print_jobs(first_seen_utc);
        CREATE INDEX IF NOT EXISTS ix_print_jobs_status
            ON print_jobs(status);
        CREATE INDEX IF NOT EXISTS ix_print_jobs_reprint
            ON print_jobs(reprint_of_job_id);
        CREATE INDEX IF NOT EXISTS ix_print_jobs_printer
            ON print_jobs(printer_name_norm);
        -- 5 万张/天场景：统计/历史按终态+时间范围扫描；补打查询按打印机+终态+结束时间。
        CREATE INDEX IF NOT EXISTS ix_print_jobs_terminal_first_seen
            ON print_jobs(is_terminal, first_seen_utc);
        CREATE INDEX IF NOT EXISTS ix_print_jobs_terminal_ended
            ON print_jobs(is_terminal, ended_at_utc);
        CREATE INDEX IF NOT EXISTS ix_print_jobs_reprint_lookup
            ON print_jobs(printer_name_norm, is_terminal, ended_at_utc);

        CREATE TABLE IF NOT EXISTS print_events (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            job_db_id INTEGER NULL REFERENCES print_jobs(id) ON DELETE SET NULL,
            job_key TEXT NOT NULL DEFAULT '',
            printer_name TEXT NOT NULL DEFAULT '',
            printer_name_norm TEXT NOT NULL DEFAULT '',
            job_id INTEGER NULL,
            document_name TEXT NOT NULL DEFAULT '',
            event_type TEXT NOT NULL,
            event_time_utc TEXT NOT NULL,
            error_code TEXT NOT NULL DEFAULT '',
            error_description TEXT NOT NULL DEFAULT '',
            pages INTEGER NULL,
            notes TEXT NOT NULL DEFAULT '',
            source TEXT NOT NULL DEFAULT 'Spooler',
            source_event_key TEXT NULL UNIQUE,
            recorded_at_utc TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_print_events_job
            ON print_events(job_db_id);
        CREATE INDEX IF NOT EXISTS ix_print_events_time
            ON print_events(event_time_utc);
        CREATE INDEX IF NOT EXISTS ix_print_events_type
            ON print_events(event_type);
        CREATE INDEX IF NOT EXISTS ix_print_events_printer
            ON print_events(printer_name_norm);

        CREATE TABLE IF NOT EXISTS category_rules (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            category TEXT NOT NULL,
            keyword TEXT NOT NULL,
            priority INTEGER NOT NULL DEFAULT 100,
            enabled INTEGER NOT NULL DEFAULT 1,
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_category_rules_priority
            ON category_rules(enabled, priority, id);

        CREATE TABLE IF NOT EXISTS settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS audit_log (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            job_db_id INTEGER NOT NULL REFERENCES print_jobs(id) ON DELETE CASCADE,
            job_key TEXT NOT NULL DEFAULT '',
            action TEXT NOT NULL,
            field_name TEXT NOT NULL DEFAULT '',
            old_value TEXT NOT NULL DEFAULT '',
            new_value TEXT NOT NULL DEFAULT '',
            operator_name TEXT NOT NULL DEFAULT '',
            operated_at_utc TEXT NOT NULL,
            notes TEXT NOT NULL DEFAULT ''
        );

        CREATE INDEX IF NOT EXISTS ix_audit_log_job
            ON audit_log(job_db_id, operated_at_utc);
        """;

    public static void Initialize(SqliteConnectionFactory factory)
    {
        using var connection = factory.Open();
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL;";
            pragma.ExecuteNonQuery();
        }

        var version = GetUserVersion(connection);
        using var transaction = connection.BeginTransaction();
        using (var schema = connection.CreateCommand())
        {
            schema.Transaction = transaction;
            schema.CommandText = SchemaSql;
            schema.ExecuteNonQuery();
        }

        if (version == 0)
        {
            var now = UtcTime.Format(DateTime.UtcNow);
            using var seed = connection.CreateCommand();
            seed.Transaction = transaction;
            seed.CommandText = """
                INSERT INTO category_rules (category, keyword, priority, enabled, created_at_utc, updated_at_utc)
                VALUES ($category, $keyword, 100, 1, $now, $now);
                """;
            seed.Parameters.AddWithValue("$category", "A品类");
            seed.Parameters.AddWithValue("$keyword", "A标签");
            seed.Parameters.AddWithValue("$now", now);
            seed.ExecuteNonQuery();
        }

        // v1 -> v2：在旧库上补充标签模板列。新库建表时已包含该列，因此按列是否存在判断。
        if (!ColumnExists(connection, transaction, "print_jobs", "template_name"))
        {
            using var migrate = connection.CreateCommand();
            migrate.Transaction = transaction;
            migrate.CommandText = "ALTER TABLE print_jobs ADD COLUMN template_name TEXT NOT NULL DEFAULT '';";
            migrate.ExecuteNonQuery();
        }

        if (!ColumnExists(connection, transaction, "print_jobs", "copies"))
        {
            using var add = connection.CreateCommand();
            add.Transaction = transaction;
            add.CommandText = "ALTER TABLE print_jobs ADD COLUMN copies INTEGER NOT NULL DEFAULT 1;";
            add.ExecuteNonQuery();
        }
        if (!ColumnExists(connection, transaction, "print_jobs", "template_expected_pages"))
        {
            using var add = connection.CreateCommand();
            add.Transaction = transaction;
            add.CommandText = "ALTER TABLE print_jobs ADD COLUMN template_expected_pages INTEGER NOT NULL DEFAULT 0;";
            add.ExecuteNonQuery();
        }

        using (var templateIndex = connection.CreateCommand())
        {
            templateIndex.Transaction = transaction;
            templateIndex.CommandText = """
                CREATE INDEX IF NOT EXISTS ix_print_jobs_template
                    ON print_jobs(template_name);
                """;
            templateIndex.ExecuteNonQuery();
        }

        if (version < 3)
        using (var userVersion = connection.CreateCommand())
        {
            userVersion.Transaction = transaction;
            userVersion.CommandText = "PRAGMA user_version = 3;";
            userVersion.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static long GetUserVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool ColumnExists(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string tableName,
        string columnName)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(1).Equals(columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
