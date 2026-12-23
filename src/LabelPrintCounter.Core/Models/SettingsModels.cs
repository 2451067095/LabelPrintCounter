using System.Text.Json.Serialization;

namespace LabelPrintCounter.Core.Models;

/// <summary>
/// 标签名称来源（历史、导出、统计、分类显示的名称）：
/// Auto 保持原规则“工作表名优先、取不到用文件名”；
/// SingleSheetFileName 仅在本次只选中/只有一张工作表时用文件名（单表 Excel 子表名常是默认名）；
/// FileNameFirst 始终用文件名，多工作表批次合并为一条按总数量登记。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LabelNameSource
{
    Auto = 0,
    SingleSheetFileName = 1,
    FileNameFirst = 2,
}

/// <summary>
/// 标签打印记数的全部可配置项。整体以 JSON 存入 settings 表 app.settings 键。
/// </summary>
public sealed class AppSettings
{
    /// <summary>队列轮询间隔（毫秒），默认 200ms；可按现场性能在设置中调整（最低 100ms）。</summary>
    public int PollIntervalMs { get; set; } = 200;
    public bool MonitorAllPrinters { get; set; } = true;
    public List<string> MonitoredPrinters { get; set; } = new();
    public bool EventLogEnabled { get; set; } = true;
    /// <summary>事件日志轮询间隔（毫秒），默认 1000ms，尽快补齐 307/372 证据。</summary>
    public int EventLogPollIntervalMs { get; set; } = 1000;
    public int EventLogLookbackMinutes { get; set; } = 10;
    public EventLogProfile EventLog { get; set; } = new();
    public string ExportDirectory { get; set; } = string.Empty;
    /// <summary>
    /// 标签名称来源，默认 Auto（工作表名优先）。员工使用单表 Excel 且子表名为默认名时，
    /// 可改为 SingleSheetFileName（单表用文件名）或 FileNameFirst（始终用文件名）。
    /// 仅影响保存设置之后的新任务，历史记录保留打印当时的名称。
    /// </summary>
    public LabelNameSource LabelNameSource { get; set; } = LabelNameSource.Auto;
    /// <summary>历史记录导出最近一次勾选的字段（空表示使用“标签名称+登记数量”推荐预设）。</summary>
    public List<string> ExportJobFields { get; set; } = new();
    /// <summary>异常事件导出最近一次勾选的字段（空表示使用“常用字段”预设）。</summary>
    public List<string> ExportEventFields { get; set; } = new();
    /// <summary>标签汇总导出/统计 Excel 标签工作表最近一次勾选的字段（空表示“标签名称+登记数量”）。</summary>
    public List<string> ExportLabelFields { get; set; } = new();
    /// <summary>品类统计 CSV 最近一次勾选的字段（空表示“品类+登记数量”）。</summary>
    public List<string> ExportCategoryFields { get; set; } = new();
    /// <summary>打印机统计 CSV 最近一次勾选的字段（空表示“打印机+登记数量”）。</summary>
    public List<string> ExportPrinterFields { get; set; } = new();
    /// <summary>统计 Excel 最近一次勾选的工作表（含 sheet: 前缀；空表示仅“标签/文档汇总”）。</summary>
    public List<string> ExportStatisticsSheets { get; set; } = new();
    public bool AutoStart { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool MinimizeToTrayOnMinimize { get; set; }
    public bool StartMinimized { get; set; }
    /// <summary>首次关闭窗口时是否已询问过“最小化到托盘/退出程序”；false 时首次关闭会询问一次。</summary>
    public bool CloseActionChosen { get; set; }
    public bool NotificationsEnabled { get; set; } = true;
    public int ReprintLookbackHours { get; set; } = 72;
    /// <summary>首次运行环境检查是否已完成；false 时启动会显示环境检查向导。</summary>
    public bool FirstRunCompleted { get; set; }
    /// <summary>是否自动清理运行日志归档和单文件临时解压缓存（默认开启）。</summary>
    public bool AutoCleanCacheEnabled { get; set; } = true;
    /// <summary>自动清理保留天数，默认 7 天；历史版本中 0 表示关闭。</summary>
    public int CacheRetentionDays { get; set; } = 7;
    /// <summary>是否自动清理已勾选的业务数据范围（启动/每 6 小时）；与日志/缓存自动清理独立，默认开启。</summary>
    public bool AutoCleanBusinessEnabled { get; set; } = true;
    /// <summary>清理业务数据前是否先备份数据库到 backups 目录（保留最近 5 份），默认开启。</summary>
    public bool BackupBeforeCleanup { get; set; } = true;
    /// <summary>是否自动/手动清理早于业务数据保留期的终态历史任务（统计分析随之减少）。默认开启。</summary>
    public bool CleanHistoryEnabled { get; set; } = true;
    /// <summary>是否清理早于业务数据保留期的异常事件记录。默认开启。</summary>
    public bool CleanEventsEnabled { get; set; } = true;
    /// <summary>是否清理早于业务数据保留期的人工审核/修改记录。默认开启。</summary>
    public bool CleanAuditEnabled { get; set; } = true;
    /// <summary>业务数据保留天数，默认 30 天（1–3650）；普通打印任务无需长期保留统计。仅在勾选对应清理范围时生效。</summary>
    public int DataRetentionDays { get; set; } = 30;
    /// <summary>
    /// 清理默认值迁移版本：旧版 JSON 无此字段（读为 0），首次加载时一次性改为
    /// “业务范围全开 + 30 天 + 自动清理 + 清理前备份”；v1.8.10 起保存为 2，用户后续自定义不再被覆盖。
    /// </summary>
    public int CleanupDefaultsVersion { get; set; }

    public AppSettings Clone()
    {
        return new AppSettings
        {
            PollIntervalMs = PollIntervalMs,
            MonitorAllPrinters = MonitorAllPrinters,
            MonitoredPrinters = new List<string>(MonitoredPrinters ?? new List<string>()),
            EventLogEnabled = EventLogEnabled,
            EventLogPollIntervalMs = EventLogPollIntervalMs,
            EventLogLookbackMinutes = EventLogLookbackMinutes,
            EventLog = (EventLog ?? new EventLogProfile()).Clone(),
            ExportDirectory = ExportDirectory,
            LabelNameSource = LabelNameSource,
            ExportJobFields = new List<string>(ExportJobFields ?? new List<string>()),
            ExportEventFields = new List<string>(ExportEventFields ?? new List<string>()),
            ExportLabelFields = new List<string>(ExportLabelFields ?? new List<string>()),
            ExportCategoryFields = new List<string>(ExportCategoryFields ?? new List<string>()),
            ExportPrinterFields = new List<string>(ExportPrinterFields ?? new List<string>()),
            ExportStatisticsSheets = new List<string>(ExportStatisticsSheets ?? new List<string>()),
            AutoStart = AutoStart,
            MinimizeToTrayOnClose = MinimizeToTrayOnClose,
            MinimizeToTrayOnMinimize = MinimizeToTrayOnMinimize,
            StartMinimized = StartMinimized,
            CloseActionChosen = CloseActionChosen,
            NotificationsEnabled = NotificationsEnabled,
            ReprintLookbackHours = ReprintLookbackHours,
            FirstRunCompleted = FirstRunCompleted,
            AutoCleanCacheEnabled = AutoCleanCacheEnabled,
            CacheRetentionDays = CacheRetentionDays,
            AutoCleanBusinessEnabled = AutoCleanBusinessEnabled,
            BackupBeforeCleanup = BackupBeforeCleanup,
            CleanHistoryEnabled = CleanHistoryEnabled,
            CleanEventsEnabled = CleanEventsEnabled,
            CleanAuditEnabled = CleanAuditEnabled,
            DataRetentionDays = DataRetentionDays,
            CleanupDefaultsVersion = CleanupDefaultsVersion,
        };
    }

    public void Normalize()
    {
        PollIntervalMs = Math.Clamp(PollIntervalMs, 100, 60_000);
        EventLogPollIntervalMs = Math.Clamp(EventLogPollIntervalMs, 1000, 300_000);
        EventLogLookbackMinutes = Math.Clamp(EventLogLookbackMinutes, 1, 1440);
        ReprintLookbackHours = Math.Clamp(ReprintLookbackHours, 1, 24 * 30);
        if (CacheRetentionDays <= 0)
        {
            // 兼容 v1.0.1 的“0=关闭自动清理”设置：迁移为关闭开关、保留 7 天默认值。
            AutoCleanCacheEnabled = false;
            CacheRetentionDays = 7;
        }
        else
        {
            CacheRetentionDays = Math.Clamp(CacheRetentionDays, 1, 365);
        }
        DataRetentionDays = Math.Clamp(DataRetentionDays, 1, 3650);
        MonitoredPrinters = (MonitoredPrinters ?? new List<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        EventLog ??= new EventLogProfile();
        EventLog.Normalize();
        ExportDirectory ??= string.Empty;
        if (!Enum.IsDefined(typeof(LabelNameSource), LabelNameSource))
        {
            LabelNameSource = LabelNameSource.Auto;
        }
        ExportJobFields = CleanExportKeys(ExportJobFields);
        ExportEventFields = CleanExportKeys(ExportEventFields);
        ExportLabelFields = CleanExportKeys(ExportLabelFields);
        ExportCategoryFields = CleanExportKeys(ExportCategoryFields);
        ExportPrinterFields = CleanExportKeys(ExportPrinterFields);
        ExportStatisticsSheets = CleanExportKeys(ExportStatisticsSheets);
    }

    private static List<string> CleanExportKeys(List<string>? keys) =>
        (keys ?? new List<string>())
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToList();
}

/// <summary>
/// PrintService 日志事件 ID 配置。默认值已在 Windows 10/11 中文版的 PrintService
/// 提供程序清单上核对；不同系统版本可能不同，设置页/README 说明了如何验证。
/// </summary>
public sealed class EventLogProfile
{
    public string OperationalLogName { get; set; } = "Microsoft-Windows-PrintService/Operational";
    public string FailureLogName { get; set; } = "Microsoft-Windows-PrintService/Admin";
    public List<int> CompletedEventIds { get; set; } = new() { 307 };
    public List<int> PausedEventIds { get; set; } = new() { 308 };
    public List<int> ResumedEventIds { get; set; } = new() { 309 };
    public List<int> DeletedEventIds { get; set; } = new() { 310 };
    public List<int> DeletingEventIds { get; set; } = new() { 802 };
    public List<int> SpoolingEventIds { get; set; } = new() { 800 };
    public List<int> PrintingEventIds { get; set; } = new() { 801 };
    public List<int> RenderingEventIds { get; set; } = new() { 805 };
    public List<int> FailedEventIds { get; set; } = new() { 372 };
    public bool ReadFailureLog { get; set; } = true;

    public EventLogProfile Clone()
    {
        return new EventLogProfile
        {
            OperationalLogName = OperationalLogName,
            FailureLogName = FailureLogName,
            CompletedEventIds = new List<int>(CompletedEventIds ?? new List<int>()),
            PausedEventIds = new List<int>(PausedEventIds ?? new List<int>()),
            ResumedEventIds = new List<int>(ResumedEventIds ?? new List<int>()),
            DeletedEventIds = new List<int>(DeletedEventIds ?? new List<int>()),
            DeletingEventIds = new List<int>(DeletingEventIds ?? new List<int>()),
            SpoolingEventIds = new List<int>(SpoolingEventIds ?? new List<int>()),
            PrintingEventIds = new List<int>(PrintingEventIds ?? new List<int>()),
            RenderingEventIds = new List<int>(RenderingEventIds ?? new List<int>()),
            FailedEventIds = new List<int>(FailedEventIds ?? new List<int>()),
            ReadFailureLog = ReadFailureLog,
        };
    }

    public void Normalize()
    {
        OperationalLogName = string.IsNullOrWhiteSpace(OperationalLogName)
            ? "Microsoft-Windows-PrintService/Operational"
            : OperationalLogName.Trim();
        FailureLogName = string.IsNullOrWhiteSpace(FailureLogName)
            ? "Microsoft-Windows-PrintService/Admin"
            : FailureLogName.Trim();
        CompletedEventIds = Clean(CompletedEventIds);
        PausedEventIds = Clean(PausedEventIds);
        ResumedEventIds = Clean(ResumedEventIds);
        DeletedEventIds = Clean(DeletedEventIds);
        DeletingEventIds = Clean(DeletingEventIds);
        SpoolingEventIds = Clean(SpoolingEventIds);
        PrintingEventIds = Clean(PrintingEventIds);
        RenderingEventIds = Clean(RenderingEventIds);
        FailedEventIds = Clean(FailedEventIds);
    }

    private static List<int> Clean(IEnumerable<int>? ids) =>
        (ids ?? Array.Empty<int>()).Where(id => id > 0).Distinct().OrderBy(id => id).ToList();

    /// <summary>返回日志名到“事件 ID → 角色”的映射，重复 ID 以先出现的角色为准。</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, IReadOnlyDictionary<int, PrintLogEventRole>> Bindings
    {
        get
        {
            var operational = new Dictionary<int, PrintLogEventRole>();
            Add(operational, CompletedEventIds, PrintLogEventRole.Completed);
            Add(operational, PausedEventIds, PrintLogEventRole.Paused);
            Add(operational, ResumedEventIds, PrintLogEventRole.Resumed);
            Add(operational, DeletedEventIds, PrintLogEventRole.Deleted);
            Add(operational, DeletingEventIds, PrintLogEventRole.Deleting);
            Add(operational, SpoolingEventIds, PrintLogEventRole.Spooling);
            Add(operational, PrintingEventIds, PrintLogEventRole.Printing);
            Add(operational, RenderingEventIds, PrintLogEventRole.Rendering);

            var admin = new Dictionary<int, PrintLogEventRole>();
            if (ReadFailureLog)
            {
                Add(admin, FailedEventIds, PrintLogEventRole.Failed);
            }

            var result = new Dictionary<string, IReadOnlyDictionary<int, PrintLogEventRole>>(StringComparer.OrdinalIgnoreCase)
            {
                [OperationalLogName] = operational,
            };
            if (ReadFailureLog && !string.IsNullOrWhiteSpace(FailureLogName) &&
                !string.Equals(FailureLogName, OperationalLogName, StringComparison.OrdinalIgnoreCase))
            {
                result[FailureLogName] = admin;
            }

            return result;
        }
    }

    private static void Add(Dictionary<int, PrintLogEventRole> map, IEnumerable<int>? ids, PrintLogEventRole role)
    {
        foreach (var id in ids ?? Array.Empty<int>())
        {
            map.TryAdd(id, role);
        }
    }
}

public sealed class EventLogWatermark
{
    public string LogName { get; set; } = string.Empty;
    public long LastRecordId { get; set; }
    public DateTime? LastEventTimeUtc { get; set; }
    public DateTime? LastCheckedAtUtc { get; set; }
}

public sealed record RenderingCopyHint(int JobId, int Copies, string PrinterName, DateTime TimeUtc);

public sealed class EventLogWatermarkState
{
    public Dictionary<string, EventLogWatermark> Logs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<RenderingCopyHint> PendingCopies { get; set; } = new();
}

public static class SettingsKeys
{
    public const string AppSettings = "app.settings";
    public const string EventLogWatermarks = "eventlog.watermarks";
    public const string PrinterSeedDone = "seed.printers.v1";
}
