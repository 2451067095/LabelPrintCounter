using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Export;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.EventLog;
using LabelPrintCounter.Windows.Office;
using LabelPrintCounter.Windows.Persistence;
using LabelPrintCounter.Windows.Printing;
using LabelPrintCounter.Windows.Services;
using LabelPrintCounter.Windows.WpsBridge;

namespace LabelPrintCounter.App.Services;

/// <summary>应用级服务集合（组合根）。</summary>
public sealed class AppServices
{
    private readonly object _cacheCleanupGate = new();

    public AppServices(
        AppPaths paths,
        AppSettings settings,
        SettingsService settingsService,
        SqlitePrintJobRepository jobs,
        SqlitePrintEventRepository events,
        SqliteCategoryRuleRepository rules,
        SqliteAuditLogRepository audit,
        SqlitePrinterRepository printers,
        PrintExportService exporter,
        IPrinterCollector collector,
        IPrintEventLogSource eventLogSource,
        PrintMonitorService monitor,
        UiNotifier notifier,
        StartupService startup,
        FileLogger logger,
        OfficeContextTracker officeContext,
        WpsBridgeService wpsBridge)
    {
        Paths = paths;
        Settings = settings;
        SettingsService = settingsService;
        Jobs = jobs;
        Events = events;
        Rules = rules;
        Audit = audit;
        Printers = printers;
        Exporter = exporter;
        Collector = collector;
        EventLogSource = eventLogSource;
        Monitor = monitor;
        Notifier = notifier;
        Startup = startup;
        Logger = logger;
        OfficeContext = officeContext;
        WpsBridge = wpsBridge;
        CacheCleanup = new CacheCleanupService(paths.LogDirectory);
        DataCleanup = new DataCleanupService(paths.DatabasePath);
        Host = null!;
    }

    public AppPaths Paths { get; }
    public AppSettings Settings { get; set; }
    public SettingsService SettingsService { get; }
    public SqlitePrintJobRepository Jobs { get; }
    public SqlitePrintEventRepository Events { get; }
    public SqliteCategoryRuleRepository Rules { get; }
    public SqliteAuditLogRepository Audit { get; }
    public SqlitePrinterRepository Printers { get; }
    public PrintExportService Exporter { get; }
    public IPrinterCollector Collector { get; }
    public IPrintEventLogSource EventLogSource { get; }
    public PrintMonitorService Monitor { get; }
    public UiNotifier Notifier { get; }
    public StartupService Startup { get; }
    public FileLogger Logger { get; }
    public OfficeContextTracker OfficeContext { get; }
    public WpsBridgeService WpsBridge { get; }
    public CacheCleanupService CacheCleanup { get; }
    public DataCleanupService DataCleanup { get; }
    public MonitorHostService Host { get; set; }

    /// <summary>保存设置与规则，更新监控服务并唤醒轮询。</summary>
    public async Task SaveSettingsAndRulesAsync(
        AppSettings settings,
        IReadOnlyList<CategoryRule>? rules,
        CancellationToken cancellationToken = default)
    {
        await SettingsService.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
        if (rules is not null)
        {
            await Rules.ReplaceAllAsync(rules, cancellationToken).ConfigureAwait(false);
        }

        settings.Normalize();
        if (string.IsNullOrWhiteSpace(settings.ExportDirectory))
        {
            settings.ExportDirectory = Paths.DefaultExportDirectory;
        }

        Settings = settings;
        await Monitor.UpdateSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
        Host.Wake();
    }

    public async Task<int> ReclassifyAutoCategoriesAsync(CancellationToken cancellationToken = default)
    {
        return await Monitor.ReclassifyAutoCategoriesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>保存导出字段/工作表选择；只更新导出偏好，不触发监控重载或业务清理。</summary>
    public async Task SaveExportPreferencesAsync(Action<AppSettings> apply, CancellationToken cancellationToken = default)
    {
        // 只持久化导出偏好：先从存储读取当前设置再应用，避免把设置页尚未保存的其它编辑一并写入。
        var stored = await SettingsService.LoadAsync(cancellationToken).ConfigureAwait(false);
        apply(stored);
        await SettingsService.SaveAsync(stored, cancellationToken).ConfigureAwait(false);
        Settings.ExportJobFields = new List<string>(stored.ExportJobFields);
        Settings.ExportEventFields = new List<string>(stored.ExportEventFields);
        Settings.ExportLabelFields = new List<string>(stored.ExportLabelFields);
        Settings.ExportCategoryFields = new List<string>(stored.ExportCategoryFields);
        Settings.ExportPrinterFields = new List<string>(stored.ExportPrinterFields);
        Settings.ExportStatisticsSheets = new List<string>(stored.ExportStatisticsSheets);
    }

    /// <summary>
    /// 按当前设置清理过期运行日志/缓存；若开启自动清理且勾选了业务数据范围，同时清理过期历史任务/异常记录/审核记录。
    /// 线程安全；启动、定时器以及保存设置后调用。
    /// </summary>
    public MaintenanceCleanupResult RunCacheCleanup(bool includeBusinessData = true)
    {
        lock (_cacheCleanupGate)
        {
            var cacheEnabled = Settings.AutoCleanCacheEnabled;
            var businessAutoEnabled = Settings.AutoCleanBusinessEnabled && includeBusinessData;
            var dataOptions = businessAutoEnabled
                ? BuildAutoDataCleanupOptions()
                : new DataCleanupOptions { RetentionDays = Settings.DataRetentionDays };
            var businessWillRun = dataOptions.AnySelected;

            if (!cacheEnabled && !businessWillRun)
            {
                return new MaintenanceCleanupResult
                {
                    AutoCleanupDisabled = true,
                    CacheAutoCleanupEnabled = cacheEnabled,
                    BusinessAutoCleanupEnabled = businessAutoEnabled,
                    CacheRetentionDays = Settings.CacheRetentionDays,
                    DataRetentionDays = Settings.DataRetentionDays,
                    BusinessDataCleanupIncluded = false,
                };
            }

            var retentionDays = Settings.CacheRetentionDays;
            var cacheResult = cacheEnabled
                ? CacheCleanup.Cleanup(retentionDays)
                : new CacheCleanupResult { RetentionDays = 0 };
            string? backupPath = null;
            var dataResult = businessWillRun
                ? CleanupBusinessWithBackup(dataOptions, Settings.BackupBeforeCleanup, out backupPath)
                : new DataCleanupResult { RetentionDays = Settings.DataRetentionDays };
            var result = new MaintenanceCleanupResult
            {
                CacheAutoCleanupEnabled = cacheEnabled,
                BusinessAutoCleanupEnabled = businessAutoEnabled,
                CacheRetentionDays = retentionDays,
                DataRetentionDays = Settings.DataRetentionDays,
                BusinessDataCleanupIncluded = businessWillRun,
                BackupPath = backupPath,
                Cache = cacheResult,
                Data = dataResult,
            };
            if ((cacheEnabled && cacheResult.TotalItemsDeleted > 0) ||
                dataResult.TotalRecordsDeleted > 0 ||
                result.Errors > 0)
            {
                var cacheText = cacheEnabled
                    ? $"日志/缓存保留 {retentionDays} 天，删除过期日志归档 {cacheResult.LogFilesDeleted} 个、" +
                      $"临时解压缓存目录 {cacheResult.CacheDirectoriesDeleted} 个，释放 {cacheResult.BytesFreed} 字节"
                    : "日志/缓存自动清理已关闭";
                var dataText = businessWillRun
                    ? $"业务数据保留 {Settings.DataRetentionDays} 天，删除终态历史任务 {dataResult.TerminalJobsDeleted} 条、" +
                      $"异常记录 {dataResult.EventsDeleted} 条、审核记录 {dataResult.AuditLogsDeleted} 条"
                    : includeBusinessData
                        ? "业务数据自动清理未启用或未勾选任何范围"
                        : "本次仅保存设置、不立即删除业务数据（下次启动/定时清理或手动清理时执行）";
                Logger.Info(
                    $"自动清理：{cacheText}；{dataText}" +
                    (backupPath is null ? string.Empty : $"，清理前备份：{backupPath}") +
                    (result.Errors > 0 ? $"，{result.Errors} 项因占用/权限/数据库错误跳过" : string.Empty) +
                    (dataResult.Errors > 0 && !string.IsNullOrWhiteSpace(dataResult.ErrorMessage)
                        ? "；业务数据错误：" + dataResult.ErrorMessage
                        : string.Empty) + "。");
                WriteMaintenanceLog("auto", retentionDays, cacheResult, businessWillRun ? Settings.DataRetentionDays : 0, dataResult, result.Errors, backupPath);
            }

            return result;
        }
    }

    /// <summary>
    /// 用户点击“立即清理所选”时按界面填写的保留天数和勾选范围清理一次；不受自动清理开关影响。
    /// 业务数据范围可为空（此时只清理日志/缓存）；业务数据删除由调用方先做预览确认。
    /// </summary>
    public MaintenanceCleanupResult CleanupCacheNow(int retentionDays, DataCleanupOptions dataOptions, bool? backupBeforeCleanup = null)
    {
        lock (_cacheCleanupGate)
        {
            var days = Math.Clamp(retentionDays, 1, 365);
            var cacheResult = CacheCleanup.Cleanup(days);
            string? backupPath = null;
            var dataResult = dataOptions.AnySelected
                ? CleanupBusinessWithBackup(dataOptions, backupBeforeCleanup ?? Settings.BackupBeforeCleanup, out backupPath)
                : new DataCleanupResult { RetentionDays = dataOptions.RetentionDays };
            var result = new MaintenanceCleanupResult
            {
                CacheAutoCleanupEnabled = true,
                BusinessAutoCleanupEnabled = Settings.AutoCleanBusinessEnabled,
                CacheRetentionDays = days,
                DataRetentionDays = dataOptions.RetentionDays,
                BusinessDataCleanupIncluded = dataOptions.AnySelected,
                BackupPath = backupPath,
                Cache = cacheResult,
                Data = dataResult,
            };
            Logger.Info(
                $"手动清理：日志/缓存保留 {days} 天，删除过期日志归档 {cacheResult.LogFilesDeleted} 个、" +
                $"临时解压缓存目录 {cacheResult.CacheDirectoriesDeleted} 个，释放 {cacheResult.BytesFreed} 字节；" +
                $"业务数据保留 {dataOptions.RetentionDays} 天，删除终态历史任务 {dataResult.TerminalJobsDeleted} 条、" +
                $"异常记录 {dataResult.EventsDeleted} 条、审核记录 {dataResult.AuditLogsDeleted} 条" +
                (backupPath is null ? string.Empty : $"，清理前备份：{backupPath}") +
                (result.Errors > 0 ? $"，{result.Errors} 项因占用/权限/数据库错误跳过" : string.Empty) +
                (dataResult.Errors > 0 && !string.IsNullOrWhiteSpace(dataResult.ErrorMessage)
                    ? "；业务数据错误：" + dataResult.ErrorMessage
                    : string.Empty) + "。");
            WriteMaintenanceLog("manual", days, cacheResult, dataOptions.RetentionDays, dataResult, result.Errors, backupPath);
            return result;
        }
    }

    public DataCleanupPreview PreviewDataCleanup(DataCleanupOptions options)
    {
        return DataCleanup.Preview(options);
    }

    /// <summary>
    /// “清除运行缓存（保留业务数据）”：立即删除日志归档/旧解压缓存/诊断临时目录，
    /// 压缩 SQLite WAL，并清理内存缓存；不删除 print_jobs / print_events / audit_log、设置或当前活动日志。
    /// </summary>
    public RuntimeCacheClearResult ClearRuntimeCaches()
    {
        lock (_cacheCleanupGate)
        {
            var walPath = Paths.DatabasePath + "-wal";
            var walBefore = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            var cache = CacheCleanup.ClearAllArchives();
            var databaseMessage = "SQLite WAL 压缩跳过";
            try
            {
                databaseMessage = Monitor.HasActiveJobs
                    ? "打印任务进行中，跳过 SQLite WAL 压缩"
                    : DataCleanup.CheckpointAndOptimize();
            }
            catch (Exception ex)
            {
                databaseMessage = "SQLite WAL 压缩失败：" + ex.Message;
                Logger.Error("清除运行缓存时压缩 SQLite WAL 失败", ex);
            }

            Monitor.ClearRuntimeCaches();
            if (!Monitor.HasActiveJobs)
            {
                OfficeContext.ClearHistory();
            }

            Host?.Wake();
            var walAfter = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            Logger.Info(
                $"清除运行缓存：删除日志归档 {cache.LogFilesDeleted} 个、缓存/临时目录 {cache.CacheDirectoriesDeleted} 个，" +
                $"释放 {cache.BytesFreed} 字节；{databaseMessage}；WAL {walBefore} -> {walAfter} 字节；业务数据未改动。");
            return new RuntimeCacheClearResult(cache, databaseMessage, walBefore, walAfter);
        }
    }

    /// <summary>
    /// 执行一次业务数据清理；若开启“清理前备份”且确实有记录将删除，先做 SQLite 在线备份（保留最近 5 份）。
    /// 备份失败时中止此次业务清理并返回错误，避免在没有安全网的情况下删除不可恢复的数据。
    /// </summary>
    private DataCleanupResult CleanupBusinessWithBackup(DataCleanupOptions options, bool backupBeforeCleanup, out string? backupPath)
    {
        backupPath = null;
        if (!options.AnySelected)
        {
            return new DataCleanupResult { RetentionDays = options.RetentionDays };
        }

        if (backupBeforeCleanup)
        {
            try
            {
                var preview = DataCleanup.Preview(options);
                if (preview.TotalRecords > 0)
                {
                    var directory = Path.Combine(Paths.DataDirectory, "backups");
                    Directory.CreateDirectory(directory);
                    var latest = Directory.GetFiles(directory, "cleanup-*.db")
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .FirstOrDefault();
                    var name = latest is null
                        ? $"cleanup-{DateTime.Now:yyyyMMdd-HHmmss}.db"
                        : $"cleanup-{DateTime.Now:yyyyMMdd-HHmmss-fff}.db";
                    var path = Path.Combine(directory, name);
                    if (File.Exists(path))
                    {
                        path = Path.Combine(directory, $"cleanup-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.db");
                    }

                    DataCleanup.BackupDatabase(path);
                    backupPath = path;
                    PruneBackups(directory, 5);
                    Logger.Info("清理前数据库备份完成：" + path);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("清理前备份数据库失败，已取消业务数据清理", ex);
                return new DataCleanupResult
                {
                    RetentionDays = options.RetentionDays,
                    Errors = 1,
                    ErrorMessage = "清理前备份数据库失败（详情见日志），已取消此次业务数据清理",
                };
            }
        }

        return DataCleanup.Cleanup(options);
    }

    private static void PruneBackups(string directory, int keep)
    {
        try
        {
            foreach (var file in Directory.GetFiles(directory, "cleanup-*.db")
                         .OrderByDescending(File.GetLastWriteTimeUtc)
                         .Skip(keep))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private DataCleanupOptions BuildAutoDataCleanupOptions()
    {
        return new DataCleanupOptions
        {
            CleanHistory = Settings.CleanHistoryEnabled,
            CleanEvents = Settings.CleanEventsEnabled,
            CleanAudit = Settings.CleanAuditEnabled,
            RetentionDays = Settings.DataRetentionDays,
        };
    }

    /// <summary>
    /// 清理留痕：写入 logs\maintenance.log（不参与 app-*.log 自动清理），记录模式、操作者、保留期、
    /// 截止/删除数量与错误信息，便于事后追溯；写入失败不影响清理结果。
    /// </summary>
    private void WriteMaintenanceLog(
        string mode,
        int cacheDays,
        CacheCleanupResult cache,
        int dataDays,
        DataCleanupResult data,
        int errors,
        string? backupPath = null)
    {
        try
        {
            Directory.CreateDirectory(Paths.LogDirectory);
            var line =
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\tmode={mode}\tuser={Environment.UserName}\t" +
                $"cacheDays={cacheDays}\tcacheLogs={cache.LogFilesDeleted}\tcacheDirs={cache.CacheDirectoriesDeleted}\tcacheBytes={cache.BytesFreed}\t" +
                $"dataDays={dataDays}\tjobs={data.TerminalJobsDeleted}\tevents={data.EventsDeleted}\taudits={data.AuditLogsDeleted}\terrors={errors}" +
                (backupPath is null ? string.Empty : "\tbackup=" + backupPath) +
                (data.Errors > 0 && !string.IsNullOrWhiteSpace(data.ErrorMessage) ? "\terror=" + data.ErrorMessage.Replace('\t', ' ') : string.Empty);
            File.AppendAllText(
                Path.Combine(Paths.LogDirectory, "maintenance.log"),
                line + Environment.NewLine,
                System.Text.Encoding.UTF8);
        }
        catch
        {
        }
    }

    public bool TryRestartAsAdministrator(out string message)
    {
        message = string.Empty;
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                message = "无法确定当前程序路径。";
                return false;
            }

            var arguments = "--elevated-relaunch";
            if (Paths.UsesPortableDataDirectory)
            {
                arguments += $" --data-dir \"{Paths.DataDirectory}\"";
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
            });
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            message = "已取消管理员授权。";
            return false;
        }
        catch (Exception ex)
        {
            message = "以管理员身份启动失败：" + ex.Message;
            return false;
        }
    }
}

public sealed record RuntimeCacheClearResult(
    CacheCleanupResult Cache,
    string DatabaseMessage,
    long WalBytesBefore,
    long WalBytesAfter);
