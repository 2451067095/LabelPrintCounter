using System.IO;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Persistence;
using Microsoft.Data.Sqlite;

namespace LabelPrintCounter.Windows.Services;

/// <summary>业务数据清理范围与保留期。各范围互相独立，均只清理早于保留期的终态记录。</summary>
public sealed class DataCleanupOptions
{
    public bool CleanHistory { get; set; }
    public bool CleanEvents { get; set; }
    public bool CleanAudit { get; set; }
    public int RetentionDays { get; set; } = 180;

    public bool AnySelected => CleanHistory || CleanEvents || CleanAudit;
}

/// <summary>清理前的数量预估；用于“立即清理”确认框，避免用户误删。</summary>
public sealed class DataCleanupPreview
{
    public int RetentionDays { get; init; }
    public DateTime CutoffUtc { get; init; }
    public int TerminalJobs { get; init; }
    public int Events { get; init; }
    public int AuditLogs { get; init; }
    public int ActiveJobsKept { get; init; }
    public int TotalRecords => TerminalJobs + Events + AuditLogs;
}

public sealed class DataCleanupResult
{
    public int RetentionDays { get; init; }
    public int TerminalJobsDeleted { get; init; }
    public int EventsDeleted { get; init; }
    public int AuditLogsDeleted { get; init; }
    public int Errors { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
    public int TotalRecordsDeleted => TerminalJobsDeleted + EventsDeleted + AuditLogsDeleted;
}

/// <summary>
/// 按可选的保留策略清理业务历史：
/// - 历史任务：只删终态任务（is_terminal=1 且结束/更新时间早于保留期），进行中任务永不删除；
/// - 异常事件：只删早于保留期且不关联进行中任务的事件；
/// - 审核记录：只删早于保留期且不关联进行中任务的审核记录；删除历史任务时关联审核记录按外键级联删除；
/// - 统计分析由 print_jobs / print_events 实时汇总，没有单独缓存；历史任务清理后统计同步减少。
/// </summary>
public sealed class DataCleanupService
{
    private readonly SqliteConnectionFactory _factory;

    public DataCleanupService(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    /// <summary>
    /// 清除运行缓存时顺带压缩 WAL 并刷新 SQLite 查询规划统计；不删除任何业务记录。
    /// 活跃连接仍可正常读写，TRUNCATE 在忙时可能只做部分截断，不影响数据一致性。
    /// </summary>
    public string CheckpointAndOptimize()
    {
        using var connection = _factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA optimize;";
        command.ExecuteNonQuery();
        return "SQLite WAL 已压缩并优化查询统计";
    }

    /// <summary>
    /// 使用 SQLite 在线备份把当前数据库完整复制到指定文件（包括 WAL 中尚未 checkpoint 的内容）。
    /// 目标文件必须不存在或为空；失败时抛出异常，由调用方决定是否中止清理。
    /// </summary>
    public void BackupDatabase(string destinationPath)
    {
        var destination = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var source = _factory.Open();
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = destination,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        using var target = new SqliteConnection(builder.ToString());
        target.Open();
        source.BackupDatabase(target);
    }

    public DataCleanupService(string databasePath)
        : this(new SqliteConnectionFactory(databasePath))
    {
    }

    public DataCleanupPreview Preview(DataCleanupOptions options, DateTime? nowUtc = null)
    {
        var (days, cutoff) = Prepare(options, nowUtc);
        if (!options.AnySelected)
        {
            return new DataCleanupPreview
            {
                RetentionDays = days,
                CutoffUtc = cutoff,
                ActiveJobsKept = CountActiveJobs(),
            };
        }

        var cutoffText = UtcTime.Format(cutoff);
        using var connection = _factory.Open();
        int terminalJobs = 0;
        int events = 0;
        int audits = 0;
        if (options.CleanHistory)
        {
            terminalJobs = Count(connection, null, $"SELECT COUNT(*) FROM print_jobs WHERE {OldTerminalJobsWhere}", cutoffText);
        }

        if (options.CleanEvents)
        {
            events = Count(connection, null, $"SELECT COUNT(*) FROM print_events WHERE {OldEventsWhere}", cutoffText);
        }

        if (options.CleanHistory || options.CleanAudit)
        {
            audits = Count(connection, null, $"SELECT COUNT(*) FROM audit_log WHERE {BuildAuditWhere(options)}", cutoffText);
        }

        return new DataCleanupPreview
        {
            RetentionDays = days,
            CutoffUtc = cutoff,
            TerminalJobs = terminalJobs,
            Events = events,
            AuditLogs = audits,
            ActiveJobsKept = CountActiveJobs(connection),
        };
    }

    public DataCleanupResult Cleanup(DataCleanupOptions options, DateTime? nowUtc = null)
    {
        var (days, cutoff) = Prepare(options, nowUtc);
        if (!options.AnySelected)
        {
            return new DataCleanupResult { RetentionDays = days };
        }

        var cutoffText = UtcTime.Format(cutoff);
        try
        {
            using var connection = _factory.Open();
            using var transaction = connection.BeginTransaction();
            int auditBefore = Count(connection, transaction, "SELECT COUNT(*) FROM audit_log", cutoffText);
            int jobsDeleted = 0;
            int eventsDeleted = 0;

            if (options.CleanEvents)
            {
                eventsDeleted = ExecuteDelete(
                    connection,
                    transaction,
                    $"DELETE FROM print_events WHERE {OldEventsWhere}",
                    cutoffText);
            }

            if (options.CleanHistory)
            {
                jobsDeleted = ExecuteDelete(
                    connection,
                    transaction,
                    $"DELETE FROM print_jobs WHERE {OldTerminalJobsWhere}",
                    cutoffText);
            }

            if (options.CleanAudit)
            {
                ExecuteDelete(
                    connection,
                    transaction,
                    $"DELETE FROM audit_log WHERE {BuildAuditWhere(options)}",
                    cutoffText);
            }

            int auditAfter = Count(connection, transaction, "SELECT COUNT(*) FROM audit_log", cutoffText);
            transaction.Commit();
            return new DataCleanupResult
            {
                RetentionDays = days,
                TerminalJobsDeleted = jobsDeleted,
                EventsDeleted = eventsDeleted,
                AuditLogsDeleted = Math.Max(0, auditBefore - auditAfter),
            };
        }
        catch (Exception ex)
        {
            return new DataCleanupResult { RetentionDays = days, Errors = 1, ErrorMessage = ex.Message };
        }
    }

    private static (int Days, DateTime CutoffUtc) Prepare(DataCleanupOptions options, DateTime? nowUtc)
    {
        var days = Math.Clamp(options.RetentionDays, 1, 3650);
        var now = nowUtc ?? DateTime.UtcNow;
        if (now.Kind == DateTimeKind.Local)
        {
            now = now.ToUniversalTime();
        }

        return (days, now.AddDays(-days));
    }

    // 取“结束时间”和“最后更新时间”的较晚者：人工修正会更新 last_updated 并新增审核，
    // 刚修正过的旧任务不应因旧 ended_at 被清理，否则新审核会被一并级联删除。
    private const string OldTerminalJobsWhere =
        "is_terminal=1 AND MAX(COALESCE(ended_at_utc, last_updated_utc, first_seen_utc), last_updated_utc) < $cutoff";

    // 关联进行中任务的事件不清理，避免丢失暂停/错误恢复等现场证据。
    private const string OldEventsWhere =
        "COALESCE(NULLIF(event_time_utc,''), recorded_at_utc) < $cutoff " +
        "AND (job_db_id IS NULL OR job_db_id IN (SELECT id FROM print_jobs WHERE is_terminal=1))";

    private static string BuildAuditWhere(DataCleanupOptions options)
    {
        if (options.CleanHistory && options.CleanAudit)
        {
            return $"(operated_at_utc < $cutoff AND job_db_id IN (SELECT id FROM print_jobs WHERE is_terminal=1)) " +
                   $"OR job_db_id IN (SELECT id FROM print_jobs WHERE {OldTerminalJobsWhere})";
        }

        if (options.CleanHistory)
        {
            return $"job_db_id IN (SELECT id FROM print_jobs WHERE {OldTerminalJobsWhere})";
        }

        return "operated_at_utc < $cutoff AND job_db_id IN (SELECT id FROM print_jobs WHERE is_terminal=1)";
    }

    private int CountActiveJobs()
    {
        using var connection = _factory.Open();
        return CountActiveJobs(connection);
    }

    private static int CountActiveJobs(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM print_jobs WHERE is_terminal=0";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static int Count(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        string cutoffText)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$cutoff", cutoffText);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static int ExecuteDelete(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        string cutoffText)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$cutoff", cutoffText);
        return command.ExecuteNonQuery();
    }
}
