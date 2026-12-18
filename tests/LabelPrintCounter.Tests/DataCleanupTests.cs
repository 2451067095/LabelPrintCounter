using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Services;
using Microsoft.Data.Sqlite;

namespace LabelPrintCounter.Tests;

public sealed class DataCleanupTests
{
    [Fact]
    public void Preview_AllScopes_CountsExpiredTerminalJobsEventsAudits_AndKeepsActiveJobs()
    {
        using var db = TestDatabase.Create();
        var now = new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);
        Seed(db, now);

        var service = new DataCleanupService(db.Factory);
        var preview = service.Preview(new DataCleanupOptions
        {
            CleanHistory = true,
            CleanEvents = true,
            CleanAudit = true,
            RetentionDays = 180,
        }, now);

        Assert.Equal(180, preview.RetentionDays);
        Assert.Equal(2, preview.TerminalJobs);   // J1、J4 过期终态；J2 未过期、J3 进行中
        Assert.Equal(1, preview.Events);         // E1 过期且关联终态；E3 关联进行中不清理；E2/E4 未过期
        Assert.Equal(2, preview.AuditLogs);      // A1（随 J1 级联/过期）、A4（过期且终态）；A2 未过期、A3 关联进行中
        Assert.Equal(1, preview.ActiveJobsKept);
        Assert.Equal(5, preview.TotalRecords);
    }

    [Fact]
    public void Cleanup_AllScopes_DeletesOnlyExpired_AndKeepsActiveRecent()
    {
        using var db = TestDatabase.Create();
        var now = new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);
        Seed(db, now);

        var service = new DataCleanupService(db.Factory);
        var result = service.Cleanup(new DataCleanupOptions
        {
            CleanHistory = true,
            CleanEvents = true,
            CleanAudit = true,
            RetentionDays = 180,
        }, now);

        Assert.Equal(0, result.Errors);
        Assert.Equal(2, result.TerminalJobsDeleted);
        Assert.Equal(1, result.EventsDeleted);
        Assert.Equal(2, result.AuditLogsDeleted);
        Assert.Equal(5, result.TotalRecordsDeleted);

        // 过期的终态任务 J1/J4 被删除；未过期 J2 与进行中 J3 保留。
        Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM print_jobs WHERE id IN (1, 4)"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM print_jobs WHERE id = 2"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM print_jobs WHERE id = 3"));

        // E1 被清理；E2/E3/E4 保留；E4 原关联 J1，J1 删除后按外键解除关联。
        Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM print_events WHERE id = 1"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM print_events WHERE id = 2"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM print_events WHERE id = 3"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM print_events WHERE id = 4 AND job_db_id IS NULL"));

        // A1 随 J1 级联删除；A4 过期清理；A2 未过期、A3 关联进行中保留。
        Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM audit_log WHERE id IN (1, 4)"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM audit_log WHERE id = 2"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM audit_log WHERE id = 3"));
    }

    [Fact]
    public void Cleanup_HistoryOnly_CascadesAudit_DetachesEvents_AndNoScopesDeletesNothing()
    {
        using var db = TestDatabase.Create();
        var now = new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);
        Seed(db, now);

        var service = new DataCleanupService(db.Factory);
        var noScope = service.Cleanup(new DataCleanupOptions { RetentionDays = 180 }, now);
        Assert.Equal(0, noScope.TotalRecordsDeleted);
        Assert.Equal(4, Count(db, "SELECT COUNT(*) FROM print_jobs"));
        Assert.Equal(4, Count(db, "SELECT COUNT(*) FROM print_events"));
        Assert.Equal(4, Count(db, "SELECT COUNT(*) FROM audit_log"));

        var preview = service.Preview(new DataCleanupOptions { CleanHistory = true, RetentionDays = 180 }, now);
        Assert.Equal(2, preview.TerminalJobs);
        Assert.Equal(0, preview.Events);
        Assert.Equal(1, preview.AuditLogs); // 只统计随过期历史任务级联删除的 A1

        var result = service.Cleanup(new DataCleanupOptions { CleanHistory = true, RetentionDays = 180 }, now);
        Assert.Equal(0, result.Errors);
        Assert.Equal(2, result.TerminalJobsDeleted);
        Assert.Equal(0, result.EventsDeleted);
        Assert.Equal(1, result.AuditLogsDeleted);

        // 只清历史：异常事件全部保留，但关联被删任务的 E1/E4 解除关联；审核 A1 级联删除，其余保留。
        Assert.Equal(4, Count(db, "SELECT COUNT(*) FROM print_events"));
        Assert.Equal(2, Count(db, "SELECT COUNT(*) FROM print_events WHERE job_db_id IS NULL"));
        Assert.Equal(3, Count(db, "SELECT COUNT(*) FROM audit_log"));
        Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM audit_log WHERE id = 1"));
        Assert.Equal(2, Count(db, "SELECT COUNT(*) FROM print_jobs"));
    }

    [Fact]
    public void Cleanup_RecentlyEditedTerminalJob_IsKeptEvenIfEndedLongAgo()
    {
        using var db = TestDatabase.Create();
        var now = new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);
        var old = UtcTime.Format(now.AddDays(-200));
        var recent = UtcTime.Format(now.AddDays(-10));
        InsertJob(db, 1, "edited-old", old, old, isTerminal: 1);
        using (var connection = db.Factory.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE print_jobs SET last_updated_utc = $recent WHERE id = 1;";
            command.Parameters.AddWithValue("$recent", recent);
            command.ExecuteNonQuery();
        }

        // 最近刚人工修正/确认过的旧任务：新审核在保留期内，任务不能因旧 ended_at 被清理。
        InsertAudit(db, 1, 1, "edited-audit", recent);

        var service = new DataCleanupService(db.Factory);
        var options = new DataCleanupOptions
        {
            CleanHistory = true,
            CleanEvents = true,
            CleanAudit = true,
            RetentionDays = 180,
        };
        var preview = service.Preview(options, now);
        Assert.Equal(0, preview.TerminalJobs);
        Assert.Equal(0, preview.AuditLogs);

        var result = service.Cleanup(options, now);
        Assert.Equal(0, result.Errors);
        Assert.Equal(0, result.TotalRecordsDeleted);
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM print_jobs WHERE id = 1"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM audit_log WHERE id = 1"));
    }

    [Fact]
    public void BackupDatabase_CreatesReadableCopy_ThatSurvivesSubsequentCleanup()
    {
        using var db = TestDatabase.Create();
        var now = new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);
        Seed(db, now);
        var service = new DataCleanupService(db.Factory);
        var backup = Path.Combine(db.DirectoryPath, "backups", "cleanup-test.db");

        service.BackupDatabase(backup);

        Assert.True(File.Exists(backup));
        Assert.Equal(4, CountInFile(backup, "SELECT COUNT(*) FROM print_jobs"));
        Assert.Equal(4, CountInFile(backup, "SELECT COUNT(*) FROM audit_log"));

        var result = service.Cleanup(new DataCleanupOptions
        {
            CleanHistory = true,
            CleanEvents = true,
            CleanAudit = true,
            RetentionDays = 180,
        }, now);
        Assert.Equal(0, result.Errors);

        // 备份是独立副本：原库清理后，备份中仍保留清理前全部记录。
        Assert.Equal(2, Count(db, "SELECT COUNT(*) FROM print_jobs"));
        Assert.Equal(4, CountInFile(backup, "SELECT COUNT(*) FROM print_jobs"));
        Assert.Equal(4, CountInFile(backup, "SELECT COUNT(*) FROM audit_log"));
    }

    private static long CountInFile(string databasePath, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void Seed(TestDatabase db, DateTime nowUtc)
    {
        var old = UtcTime.Format(nowUtc.AddDays(-200));
        var recent = UtcTime.Format(nowUtc.AddDays(-10));

        // J1/J4：过期终态；J2：未过期终态；J3：过期但仍在进行中。
        InsertJob(db, 1, "j1", old, old, isTerminal: 1);
        InsertJob(db, 2, "j2", recent, recent, isTerminal: 1);
        InsertJob(db, 3, "j3", old, null, isTerminal: 0);
        InsertJob(db, 4, "j4", old, old, isTerminal: 1);

        // E1 过期且关联终态 J1；E2 未过期；E3 过期但关联进行中 J3；E4 未过期但关联即将被删的 J1。
        InsertEvent(db, 1, 1, "e1", old);
        InsertEvent(db, 2, 2, "e2", recent);
        InsertEvent(db, 3, 3, "e3", old);
        InsertEvent(db, 4, 1, "e4", recent);

        // A1 关联过期终态 J1 且过期；A2 未过期；A3 过期但关联进行中 J3；A4 过期且关联未过期终态 J2。
        InsertAudit(db, 1, 1, "a1", old);
        InsertAudit(db, 2, 2, "a2", recent);
        InsertAudit(db, 3, 3, "a3", old);
        InsertAudit(db, 4, 2, "a4", old);
    }

    private static void InsertJob(TestDatabase db, long id, string key, string timestamp, string? endedAt, int isTerminal)
    {
        using var connection = db.Factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO print_jobs (
                id, job_key, printer_name, printer_name_norm, job_id, document_name, template_name,
                first_seen_utc, last_updated_utc, ended_at_utc, status, is_terminal, category
            ) VALUES (
                $id, $key, 'TestPrinter', 'testprinter', $job_id, '测试标签', '测试标签',
                $ts, $ts, $ended, $status, $terminal, '未分类'
            );
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$job_id", 100 + id);
        command.Parameters.AddWithValue("$ts", timestamp);
        command.Parameters.AddWithValue("$ended", (object?)endedAt ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", isTerminal == 1 ? "Completed" : "Printing");
        command.Parameters.AddWithValue("$terminal", isTerminal);
        command.ExecuteNonQuery();
    }

    private static void InsertEvent(TestDatabase db, long id, long jobDbId, string key, string eventTime)
    {
        using var connection = db.Factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO print_events (
                id, job_db_id, job_key, printer_name, printer_name_norm, job_id, document_name,
                event_type, event_time_utc, error_description, source, source_event_key, recorded_at_utc
            ) VALUES (
                $id, $job, $key, 'TestPrinter', 'testprinter', $job_id, '测试标签',
                'Offline', $ts, '测试事件', 'Spooler', $source_key, $ts
            );
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$job", jobDbId);
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$job_id", 100 + jobDbId);
        command.Parameters.AddWithValue("$ts", eventTime);
        command.Parameters.AddWithValue("$source_key", "evt-" + key);
        command.ExecuteNonQuery();
    }

    private static void InsertAudit(TestDatabase db, long id, long jobDbId, string key, string operatedAt)
    {
        using var connection = db.Factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO audit_log (
                id, job_db_id, job_key, action, field_name, old_value, new_value,
                operator_name, operated_at_utc, notes
            ) VALUES (
                $id, $job, $key, 'Edit', 'RegisteredQuantity', '1', '2', 'tester', $ts, ''
            );
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$job", jobDbId);
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$ts", operatedAt);
        command.ExecuteNonQuery();
    }

    private static int Count(TestDatabase db, string sql)
    {
        using var connection = db.Factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar());
    }
}
