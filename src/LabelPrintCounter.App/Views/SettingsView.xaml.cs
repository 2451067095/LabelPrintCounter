using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using LabelPrintCounter.App.Services;
using LabelPrintCounter.App.ViewModels;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Windows.Services;
using Forms = System.Windows.Forms;

namespace LabelPrintCounter.App.Views;

public partial class SettingsView : UserControl, IRefreshableView
{
    private static readonly JsonSerializerOptions ProfileJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly AppServices _services;
    private readonly ObservableCollection<CategoryRuleRow> _ruleRows = new();
    private readonly ObservableCollection<PrinterChoiceRow> _printerChoices = new();
    private bool _loaded;
    private bool _printersLoaded;
    private bool _loadingPrinters;
    private bool _saving;

    public SettingsView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        RenderRulesPage();
        PrinterList.ItemsSource = _printerChoices;
    }

    public async Task ActivateAsync()
    {
        if (!_loaded)
        {
            await LoadAllAsync();
        }
        else
        {
            await UpdateDiagnosticsAsync();
        }
    }

    public Task RefreshAsync()
    {
        return Task.CompletedTask;
    }

    private async Task LoadAllAsync()
    {
        SaveButton.IsEnabled = false;
        ReloadButton.IsEnabled = false;
        try
        {
            LoadSettingsToUi(_services.Settings);
            await LoadRulesAsync();
            await LoadPrintersAsync(preserveCurrentSelections: false);
            await UpdateDiagnosticsAsync();
            _loaded = true;
        }
        catch (Exception ex)
        {
            _services.Logger.Error("加载设置失败", ex);
            DiagnosticsText.Text = "加载设置失败：" + ex.Message;
        }
        finally
        {
            SaveButton.IsEnabled = true;
            ReloadButton.IsEnabled = true;
        }
    }

    private async Task LoadRulesAsync()
    {
        var rules = await _services.Rules.GetAllAsync(CancellationToken.None);
        _ruleRows.Clear();
        foreach (var rule in rules)
        {
            _ruleRows.Add(new CategoryRuleRow
            {
                Id = rule.Id,
                Category = rule.Category,
                Keyword = rule.Keyword,
                PriorityText = rule.Priority.ToString(),
                Enabled = rule.Enabled,
                CreatedAtUtc = rule.CreatedAtUtc,
            });
        }
        RulesPager.Configure(_ruleRows.Count, resetPage: true);
        RenderRulesPage();
    }

    private void RenderRulesPage()
    {
        RulesGrid.ItemsSource = RulesPager.Slice(_ruleRows);
    }

    private void RulesPager_PageChanged(object? sender, EventArgs e)
    {
        RenderRulesPage();
    }

    private void LoadSettingsToUi(AppSettings settings)
    {
        PollIntervalBox.Text = settings.PollIntervalMs.ToString();
        ReprintLookbackBox.Text = settings.ReprintLookbackHours.ToString();
        AutoCleanCacheCheck.IsChecked = settings.AutoCleanCacheEnabled;
        CacheRetentionBox.Text = settings.CacheRetentionDays.ToString();
        AutoCleanBusinessCheck.IsChecked = settings.AutoCleanBusinessEnabled;
        BackupBeforeCleanupCheck.IsChecked = settings.BackupBeforeCleanup;
        CleanHistoryCheck.IsChecked = settings.CleanHistoryEnabled;
        CleanEventsCheck.IsChecked = settings.CleanEventsEnabled;
        CleanAuditCheck.IsChecked = settings.CleanAuditEnabled;
        DataRetentionBox.Text = settings.DataRetentionDays.ToString();
        CacheCleanupStatusText.Text = string.Empty;
        ExportDirectoryBox.Text = settings.ExportDirectory;
        NameSourceAutoRadio.IsChecked = settings.LabelNameSource == LabelNameSource.Auto;
        NameSourceSingleFileRadio.IsChecked = settings.LabelNameSource == LabelNameSource.SingleSheetFileName;
        NameSourceFileFirstRadio.IsChecked = settings.LabelNameSource == LabelNameSource.FileNameFirst;
        MonitorAllRadio.IsChecked = settings.MonitorAllPrinters;
        MonitorSelectedRadio.IsChecked = !settings.MonitorAllPrinters;
        PrinterList.IsEnabled = !settings.MonitorAllPrinters;
        EventLogEnabledCheck.IsChecked = settings.EventLogEnabled;
        EventLogPollIntervalBox.Text = settings.EventLogPollIntervalMs.ToString();
        EventLogLookbackBox.Text = settings.EventLogLookbackMinutes.ToString();
        EventProfileBox.Text = JsonSerializer.Serialize(settings.EventLog ?? new EventLogProfile(), ProfileJsonOptions);
        AutoStartCheck.IsChecked = settings.AutoStart;
        MinimizeTrayCheck.IsChecked = settings.MinimizeToTrayOnClose;
        MinimizeOnMinimizeCheck.IsChecked = settings.MinimizeToTrayOnMinimize;
        StartMinimizedCheck.IsChecked = settings.StartMinimized;
        NotificationsCheck.IsChecked = settings.NotificationsEnabled;
    }

    private async Task LoadPrintersAsync(bool preserveCurrentSelections)
    {
        if (_loadingPrinters)
        {
            return;
        }

        _loadingPrinters = true;
        PrintersStatusText.Text = "正在读取打印机列表…";
        try
        {
            var selectedNames = preserveCurrentSelections && _printersLoaded
                ? _printerChoices.Where(choice => choice.IsSelected)
                    .Select(choice => choice.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(_services.Settings.MonitoredPrinters, StringComparer.OrdinalIgnoreCase);

            var result = await _services.Collector.DiscoverAsync(CancellationToken.None);
            if (!result.SpoolerReachable)
            {
                PrintersStatusText.Text = "读取打印机列表失败：" + result.ErrorMessage;
                return;
            }

            _printerChoices.Clear();
            foreach (var printer in result.Printers
                         .OrderBy(printer => printer.PrinterName, StringComparer.CurrentCultureIgnoreCase))
            {
                _printerChoices.Add(new PrinterChoiceRow
                {
                    Name = printer.PrinterName,
                    PortName = printer.PortName,
                    StatusSummary = printer.StatusSummary,
                    IsDefault = printer.IsDefault,
                    IsSelected = selectedNames.Contains(printer.PrinterName),
                });
            }

            foreach (var missing in selectedNames
                         .Where(name => !result.Printers.Any(printer =>
                             string.Equals(printer.PrinterName, name, StringComparison.OrdinalIgnoreCase)))
                         .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase))
            {
                _printerChoices.Add(new PrinterChoiceRow
                {
                    Name = missing,
                    IsPendingMissing = true,
                    IsSelected = true,
                    StatusSummary = "当前未发现（可能离线或已删除）",
                });
            }

            _printersLoaded = true;
            PrintersStatusText.Text = $"发现 {result.Printers.Count} 台打印机" +
                                      (result.Failures.Count > 0 ? $"（{result.Failures.Count} 个错误）" : string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _services.Logger.Error("读取打印机列表失败", ex);
            PrintersStatusText.Text = "读取打印机列表失败：" + ex.Message;
        }
        finally
        {
            _loadingPrinters = false;
        }
    }

    private async Task UpdateDiagnosticsAsync()
    {
        try
        {
            var health = _services.Monitor.GetHealthSnapshot();
            IReadOnlyList<EventLogHealth> logs;
            string logError = string.Empty;
            try
            {
                logs = await _services.EventLogSource.GetHealthAsync(_services.Settings.EventLog, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logs = Array.Empty<EventLogHealth>();
                logError = ex.Message;
            }

            var builder = new StringBuilder();
            var admin = logs.FirstOrDefault()?.IsAdministrator;
            builder.AppendLine($"管理员权限：{(admin.HasValue ? (admin.Value ? "是" : "否（启用日志等操作需要管理员）") : "未知")}");
            builder.AppendLine($"打印队列访问：{(health.QueueAccessOk ? "正常" : "失败")}" +
                               (string.IsNullOrWhiteSpace(health.QueueError) ? string.Empty : "　" + health.QueueError));
            builder.AppendLine($"监控循环：{(_services.Host.IsPaused ? "已暂停" : _services.Host.IsRunning ? "运行中" : "未启动")}" +
                               $"　运行中断/异常：{(string.IsNullOrWhiteSpace(_services.Host.LastError) ? "无" : _services.Host.LastError)}");
            builder.AppendLine($"上次采集：{FormatLocal(health.LastCycleAtUtc)}　活动任务：{health.ActiveJobCount}　监控打印机：{health.MonitoredPrinterCount}");
            builder.AppendLine($"操作日志最近成功轮询：{FormatLocal(health.LastOperationalReadUtc)}　上次事件：{FormatLocal(health.LastEventConsumedAtUtc)}");
            builder.AppendLine($"本次运行收到 307 完成 {health.CompletedLogCount} 条，805 渲染 {health.RenderingLogCount} 条，372 失败 {health.FailedLogCount} 条。事件数不等于出纸数。");
            if (!string.IsNullOrWhiteSpace(health.LastError))
            {
                builder.AppendLine($"最近错误：{health.LastError}");
            }

            if (logs.Count == 0)
            {
                builder.AppendLine("事件日志：未能读取事件日志状态" +
                                   (string.IsNullOrWhiteSpace(logError) ? string.Empty : "：" + logError));
            }
            else
            {
                builder.AppendLine("事件日志：");
                foreach (var log in logs)
                {
                    var readable = PrintLogPolicy.Readable(log);
                    builder.AppendLine($"  · {log.LogName}：存在={YesNo(log.Exists)}，已启用={YesNo(log.Enabled)}，" +
                                       $"可读取={YesNo(readable)}，文档名策略={YesNo(log.PolicyAllowsJobTitles)}");
                    if (!string.IsNullOrWhiteSpace(log.ReadError))
                    {
                        builder.AppendLine($"    读取错误：{log.ReadError}");
                    }
                }
            }

            builder.AppendLine($"数据目录：{_services.Paths.DataDirectory}");
            if (_services.Paths.IsFallbackDataDirectory)
            {
                builder.AppendLine("数据目录模式：便携回退（默认数据目录不可写，可能被安全软件拦截）");
            }
            builder.AppendLine($"数据库：{_services.Paths.DatabasePath}");
            builder.AppendLine($"监控写入节流：轮询 {_services.Monitor.CycleCount:N0} 次；活动任务写库 {_services.Monitor.ActivePersistCount:N0} 次；打印机状态写库 {_services.Monitor.PrinterPersistCount:N0} 次");
            if (_services.Paths.DataDirectory.Contains("OneDrive", StringComparison.OrdinalIgnoreCase))
            {
                builder.AppendLine("性能提示：数据目录位于 OneDrive 同步目录；SQLite 高频写入可能被同步/安全软件拖慢并造成卡顿，建议把运行目录/数据目录移出同步盘（或暂停同步该目录）。");
            }

            var logMetrics = LogCacheMetricsCollector.Collect(_services.Paths);
            builder.AppendLine(
                $"日志/缓存默认统计：日志总计 {logMetrics.LogsTotalMb:F2} MB（app.log {logMetrics.AppLogMb:F2} MB，" +
                $"stats.log {logMetrics.StatsLogMb:F2} MB，归档 {logMetrics.ArchiveCount} 个）；" +
                $"数据库 {logMetrics.DatabaseMb:F2} MB；WAL {logMetrics.WalMb:F2} MB；诊断临时 {logMetrics.DiagnosticsTempMb:F2} MB");
            if (!string.IsNullOrWhiteSpace(logMetrics.LastStatsLine))
            {
                builder.AppendLine("最近运行统计：" + logMetrics.LastStatsLine);
            }
            var cacheRetention = _services.Settings.CacheRetentionDays;
            var dataRetention = _services.Settings.DataRetentionDays;
            var cleanScopes = new List<string>();
            if (_services.Settings.CleanHistoryEnabled) cleanScopes.Add("历史/统计分析");
            if (_services.Settings.CleanEventsEnabled) cleanScopes.Add("异常记录");
            if (_services.Settings.CleanAuditEnabled) cleanScopes.Add("审核记录");
            builder.AppendLine(_services.Settings.AutoCleanCacheEnabled
                ? $"自动清理日志/缓存：已开启（保留 {cacheRetention} 天）"
                : "自动清理日志/缓存：已关闭（仍可“立即清理所选”）");
            builder.AppendLine($"自动清理业务数据：{(_services.Settings.AutoCleanBusinessEnabled ? "已开启" : "已关闭")}；" +
                $"业务数据保留 {dataRetention} 天；" +
                (cleanScopes.Count > 0 ? "业务范围：" + string.Join("、", cleanScopes) : "未勾选业务范围（不清理业务数据）") +
                $"；清理前备份：{(_services.Settings.BackupBeforeCleanup ? "开启（保留最近 5 份）" : "关闭")}");
            var officeStatus = _services.OfficeContext.GetStatus();
            var latestContext = officeStatus.RecentSnapshots.LastOrDefault();
            if (latestContext is null)
            {
                builder.AppendLine("标签模板识别：尚未捕获活动工作表（需在 Excel/WPS 中打开工作簿；WPS 需加载桥接）");
            }
            else
            {
                var source = latestContext.ProgramId switch
                {
                    "WPS-Bridge" => "WPS 桥接",
                    "Excel.UIAutomation" => "Excel 界面识别",
                    "Excel.NativeWindow" => "Excel 原生接口",
                    _ => "COM",
                };
                builder.AppendLine($"标签模板识别（{source}）：最近捕获 {FormatLocal(latestContext.ObservedAtUtc)}　" +
                                   $"{latestContext.WorkbookName} / {latestContext.ActiveSheetName}");
            }

            if (!string.IsNullOrWhiteSpace(officeStatus.LastError))
            {
                builder.AppendLine($"模板识别最近错误：{officeStatus.LastError}");
            }

            if (health.Issues.Count == 0)
            {
                builder.AppendLine("当前没有检测到问题。");
            }
            else
            {
                builder.AppendLine("当前问题：");
                foreach (var issue in health.Issues.OrderByDescending(issue => issue.Severity))
                {
                    builder.AppendLine($"  [{IssueSeverity(issue.Severity)}] {issue.Title}：{issue.Detail}");
                    if (!string.IsNullOrWhiteSpace(issue.SuggestedAction))
                    {
                        builder.AppendLine($"    建议：{issue.SuggestedAction}");
                    }
                }
            }

            DiagnosticsText.Text = builder.ToString().TrimEnd();
            WpsBridgeStatusText.Text = BuildWpsBridgeStatus();
        }
        catch (Exception ex)
        {
            _services.Logger.Error("刷新诊断信息失败", ex);
            DiagnosticsText.Text = "刷新诊断信息失败：" + ex.Message;
        }
    }

    private static string YesNo(bool value) => value ? "是" : "否";

    private string BuildWpsBridgeStatus()
    {
        var status = _services.WpsBridge.GetStatus();
        if (!string.IsNullOrWhiteSpace(status.ServerError))
        {
            return "桥接未运行：" + status.ServerError;
        }

        if (!status.WpsDetected)
        {
            return "未检测到 WPS；安装 WPS 后会自动安装内置桥接加载项。";
        }

        if (!status.AddinInstalled)
        {
            return "内置 WPS 桥接尚未安装完成：" +
                   (string.IsNullOrWhiteSpace(status.AddinMessage) ? "请点击下方按钮重试。" : status.AddinMessage);
        }

        if (status.ContextsReceived > 0 && status.LastContextAtUtc.HasValue)
        {
            return $"已连接（本机端口 {status.Port}）；最近 {FormatLocal(status.LastContextAtUtc)} " +
                   $"{status.LastWorkbookName} / {status.LastSheetName}，已接收 {status.ContextsReceived} 次。";
        }

        if (status.AddinChanged)
        {
            return $"已安装/更新（本机端口 {status.Port}）。请重启 WPS，首次加载弹出“是否信任”时点“确定”；" +
                   "打开工作簿后会自动上报。";
        }

        return $"已安装（本机端口 {status.Port}）。打开 WPS 工作簿后会自动上报；" +
               "如尚未重启 WPS 或首次加载提示未允许，请重启并在提示中点“确定”。";
    }

    private static string IssueSeverity(MonitorIssueSeverity severity) => severity switch
    {
        MonitorIssueSeverity.Error => "错误",
        MonitorIssueSeverity.Warning => "警告",
        _ => "提示",
    };

    private static string FormatLocal(DateTime? utc)
    {
        if (!utc.HasValue)
        {
            return "—";
        }

        return DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    }

    private void MonitorScope_Changed(object sender, RoutedEventArgs e)
    {
        if (PrinterList is not null)
        {
            PrinterList.IsEnabled = MonitorSelectedRadio.IsChecked == true;
        }
    }

    private async void RefreshPrinters_Click(object sender, RoutedEventArgs e)
    {
        await LoadPrintersAsync(preserveCurrentSelections: true);
    }

    private async void RefreshDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        await UpdateDiagnosticsAsync();
    }

    private Window? OwnerWindow => Window.GetWindow(this) ?? Application.Current?.MainWindow;

    /// <summary>owner 可能为空（窗口已隐藏/正在关闭）；WPF 的 MessageBox.Show(owner,...) 在 owner=null 时会抛异常。</summary>
    private static MessageBoxResult ShowMessage(
        Window? owner,
        string text,
        string caption,
        MessageBoxButton button,
        MessageBoxImage image)
    {
        return owner is not null
            ? MessageBox.Show(owner, text, caption, button, image)
            : MessageBox.Show(text, caption, button, image);
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = _services.Paths.LogDirectory;
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _services.Logger.Error("打开日志目录失败", ex);
            ShowMessage(OwnerWindow, "无法打开日志目录：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await UpdateDiagnosticsAsync();
            var diagnosticsDirectory = Path.Combine(_services.Paths.DataDirectory, "diagnostics");
            Directory.CreateDirectory(diagnosticsDirectory);
            var destination = FileDialogHelper.Save(
                Window.GetWindow(this),
                diagnosticsDirectory,
                FileDialogHelper.TimestampedName("标签打印记数_诊断包", "zip"),
                "zip",
                "诊断包 (*.zip)|*.zip");
            if (string.IsNullOrWhiteSpace(destination))
            {
                return;
            }

            var diagnosticsText = DiagnosticsText.Text;
            var wpsBridgeStatus = WpsBridgeStatusText.Text;
            var exported = await Task.Run(() => new DiagnosticsExportService(_services)
                .Export(destination, diagnosticsText, wpsBridgeStatus));
            _services.Logger.Info("已导出诊断包：" + exported);
            ShowMessage(
                OwnerWindow,
                "诊断包已导出：\r\n" + exported + "\r\n\r\n" +
                "包含运行日志、数据库快照、近期任务/异常 CSV、模板识别与开机自启状态，可直接发给技术支持。",
                "导出诊断包",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{exported}\"")
                {
                    UseShellExecute = true,
                });
            }
            catch
            {
            }
        }
        catch (Exception ex)
        {
            _services.Logger.Error("导出诊断包失败", ex);
            ShowMessage(OwnerWindow, "导出诊断包失败：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void EnableLog_Click(object sender, RoutedEventArgs e)
    {
        EnableLogButton.IsEnabled = false;
        try
        {
            var result = await _services.EventLogSource.TryEnableOperationalLogAsync(
                _services.Settings.EventLog, CancellationToken.None);
            ShowMessage(
                OwnerWindow,
                result.Message,
                result.Success ? "打印操作日志" : "无法启用打印操作日志",
                MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            if (result.Success)
            {
                await _services.Monitor.UpdateSettingsAsync(_services.Settings, CancellationToken.None);
                _services.Host.Wake();
                await UpdateDiagnosticsAsync();
            }
        }
        catch (Exception ex)
        {
            _services.Logger.Error("启用打印操作日志失败", ex);
            ShowMessage(OwnerWindow, "启用失败：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EnableLogButton.IsEnabled = true;
        }
    }

    private void RestartAdmin_Click(object sender, RoutedEventArgs e)
    {
        var confirm = ShowMessage(
            OwnerWindow,
            "将以管理员身份重新启动“标签打印记数”。\r\n当前程序会退出，正在进行的界面操作需要在新窗口中继续。\r\n是否继续？",
            "以管理员身份重新启动",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        if (_services.TryRestartAsAdministrator(out var error))
        {
            var app = Application.Current as App;
            app?.MarkExiting();
            if (app is not null)
            {
                app.ExitApplication();
            }
            else
            {
                Application.Current?.Shutdown();
            }
        }
        else
        {
            ShowMessage(OwnerWindow, error, "标签打印记数", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ClearRuntimeCache_Click(object sender, RoutedEventArgs e)
    {
        var confirm = ShowMessage(
            OwnerWindow,
            "将立即清除：\r\n" +
            "· 已归档日志 app-*.log、stats-*.log\r\n" +
            "· 旧单文件解压缓存、诊断临时目录\r\n" +
            "· 打印机列表/Office 快照/模板批次等内存缓存\r\n" +
            "· 无活动任务时压缩 SQLite WAL\r\n\r\n" +
            "不会删除：当前 app.log/stats.log、历史任务/异常/审核记录、设置和导出文件。\r\n是否继续？",
            "清除运行缓存（保留业务数据）",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        ClearRuntimeCacheButton.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => _services.ClearRuntimeCaches(), CancellationToken.None);
            var metrics = LogCacheMetricsCollector.Collect(_services.Paths);
            CacheCleanupStatusText.Text =
                $"已清除运行缓存：归档日志 {result.Cache.LogFilesDeleted} 个、缓存/临时目录 {result.Cache.CacheDirectoriesDeleted} 个，" +
                $"释放 {FormatBytes(result.Cache.BytesFreed)}；{result.DatabaseMessage}；" +
                $"WAL {FormatBytes(result.WalBytesBefore)} → {FormatBytes(result.WalBytesAfter)}；业务数据未改动。";
            await UpdateDiagnosticsAsync();
            ShowMessage(
                OwnerWindow,
                $"运行缓存已清除：\r\n" +
                $"· 归档日志 {result.Cache.LogFilesDeleted} 个、缓存/临时目录 {result.Cache.CacheDirectoriesDeleted} 个，释放 {FormatBytes(result.Cache.BytesFreed)}\r\n" +
                $"· {result.DatabaseMessage}（WAL {FormatBytes(result.WalBytesBefore)} → {FormatBytes(result.WalBytesAfter)}）\r\n" +
                $"· 当前统计：日志 {metrics.LogsTotalMb:F2} MB、数据库 {metrics.DatabaseMb:F2} MB、WAL {metrics.WalMb:F2} MB\r\n" +
                (result.Cache.Errors > 0 ? $"· {result.Cache.Errors} 项因占用/权限未清除，详见日志\r\n" : string.Empty) +
                "历史任务、异常、审核记录和设置均未改动。",
                "清除运行缓存完成",
                MessageBoxButton.OK,
                result.Cache.Errors > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("清除运行缓存失败", ex);
            ShowMessage(OwnerWindow, "清除运行缓存失败：" + ex.Message, "标签打印记数", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ClearRuntimeCacheButton.IsEnabled = true;
        }
    }

    private async void CleanCacheNow_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseInt(CacheRetentionBox, "缓存保留天数", 1, 365, out var retentionDays) ||
            !TryParseInt(DataRetentionBox, "业务数据保留天数", 1, 3650, out var dataRetentionDays))
        {
            return;
        }

        var dataOptions = new DataCleanupOptions
        {
            CleanHistory = CleanHistoryCheck.IsChecked == true,
            CleanEvents = CleanEventsCheck.IsChecked == true,
            CleanAudit = CleanAuditCheck.IsChecked == true,
            RetentionDays = dataRetentionDays,
        };
        var backupBeforeCleanup = BackupBeforeCleanupCheck.IsChecked == true;

        CleanCacheButton.IsEnabled = false;
        try
        {
            if (dataOptions.AnySelected)
            {
                var preview = await Task.Run(() => _services.PreviewDataCleanup(dataOptions), CancellationToken.None);
                if (preview.TotalRecords > 0)
                {
                    var cutoffLocal = preview.CutoffUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    var confirmText =
                        $"将永久删除早于 {cutoffLocal} 的业务数据：\r\n\r\n" +
                        $"· 历史任务（含统计分析）：{preview.TerminalJobs} 条\r\n" +
                        $"· 异常记录：{preview.Events} 条\r\n" +
                        $"· 审核/修改记录：{preview.AuditLogs} 条（含随历史任务级联删除的部分）\r\n" +
                        $"· 进行中任务：{preview.ActiveJobsKept} 条（不会删除）\r\n\r\n" +
                        (BackupBeforeCleanupCheck.IsChecked == true
                            ? "清理前将先用 SQLite 在线备份数据库（保留最近 5 份，备份失败则取消此次清理）；\r\n"
                            : "当前已关闭清理前备份；\r\n") +
                        "删除后不可恢复；历史任务清理会使统计分析同步减少，异常/审核清理不改变统计数据。是否继续？";
                    var choice = MessageBox.Show(
                        Window.GetWindow(this),
                        confirmText,
                        "确认清理业务数据",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);
                    if (choice != MessageBoxResult.Yes)
                    {
                        return;
                    }
                }
            }

            var result = await Task.Run(
                () => _services.CleanupCacheNow(retentionDays, dataOptions, backupBeforeCleanup),
                CancellationToken.None);
            var parts = new List<string>();
            if (result.Cache.LogFilesDeleted > 0 || result.Cache.CacheDirectoriesDeleted > 0)
            {
                parts.Add($"日志归档 {result.Cache.LogFilesDeleted} 个、旧解压缓存 {result.Cache.CacheDirectoriesDeleted} 个" +
                          $"（释放 {FormatBytes(result.Cache.BytesFreed)}）");
            }

            if (dataOptions.AnySelected)
            {
                if (result.Data.Errors > 0)
                {
                    parts.Add("业务数据清理失败，详情见日志");
                }
                else if (result.Data.TotalRecordsDeleted > 0)
                {
                    parts.Add($"历史任务 {result.Data.TerminalJobsDeleted} 条（统计分析同步减少）、" +
                              $"异常记录 {result.Data.EventsDeleted} 条、审核记录 {result.Data.AuditLogsDeleted} 条");
                }
            }

            string message;
            if (parts.Count > 0)
            {
                message = "已清理：" + string.Join("；", parts);
                if (dataOptions.AnySelected && result.Data.Errors == 0 && result.Data.TotalRecordsDeleted == 0)
                {
                    message += $"（没有超过 {dataRetentionDays} 天的业务数据）";
                }
            }
            else if (dataOptions.AnySelected && result.Data.Errors == 0)
            {
                message = $"没有超过 {retentionDays} 天的缓存，也没有超过 {dataRetentionDays} 天的业务数据需要清理";
            }
            else
            {
                message = $"没有超过 {retentionDays} 天的缓存需要清理";
            }

            if (result.Errors > 0)
            {
                message += $"（{result.Errors} 项因占用、权限或数据库错误未清理，详见日志）";
            }

            if (!string.IsNullOrEmpty(result.BackupPath))
            {
                message += $"；清理前已备份数据库：{result.BackupPath}";
            }

            CacheCleanupStatusText.Text = message;
            await UpdateDiagnosticsAsync();
        }
        catch (Exception ex)
        {
            _services.Logger.Error("手动清理缓存失败", ex);
            CacheCleanupStatusText.Text = "清理失败：" + ex.Message;
        }
        finally
        {
            CleanCacheButton.IsEnabled = true;
        }
    }

    private async void RepairWpsBridge_Click(object sender, RoutedEventArgs e)
    {
        RepairWpsBridgeButton.IsEnabled = false;
        try
        {
            var result = _services.WpsBridge.ReinstallAddin();
            await UpdateDiagnosticsAsync();
            ShowMessage(
                OwnerWindow,
                result.Message + (result.Success ? "\r\n重启 WPS 后生效；如 WPS 弹出加载项提示，请选择允许。" : string.Empty),
                "WPS 模板识别桥接",
                MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("安装/修复 WPS 桥接失败", ex);
            ShowMessage(OwnerWindow, "安装/修复 WPS 桥接失败：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            RepairWpsBridgeButton.IsEnabled = true;
        }
    }

    private async void EnvironmentCheck_Click(object sender, RoutedEventArgs e)
    {
        var window = new FirstRunSetupWindow(_services)
        {
            Owner = Window.GetWindow(this),
        };
        window.ShowDialog();
        LoadSettingsToUi(_services.Settings);
        await UpdateDiagnosticsAsync();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "选择导出目录",
            ShowNewFolderButton = true,
            SelectedPath = Directory.Exists(ExportDirectoryBox.Text.Trim())
                ? ExportDirectoryBox.Text.Trim()
                : _services.Paths.DefaultExportDirectory,
        };
        if (dialog.ShowDialog() == Forms.DialogResult.OK)
        {
            ExportDirectoryBox.Text = dialog.SelectedPath;
        }
    }

    private void AddRule_Click(object sender, RoutedEventArgs e)
    {
        var maxPriority = _ruleRows
            .Select(row => int.TryParse(row.PriorityText, out var parsed) ? parsed : 0)
            .DefaultIfEmpty(0)
            .Max();
        var row = new CategoryRuleRow
        {
            Category = string.Empty,
            Keyword = string.Empty,
            PriorityText = (maxPriority + 10).ToString(),
            Enabled = true,
        };
        _ruleRows.Add(row);
        RulesPager.Configure(_ruleRows.Count, resetPage: false);
        RulesPager.GoToPage((_ruleRows.Count - 1) / RulesPager.PageSize + 1);
        RulesGrid.SelectedItem = row;
        RulesGrid.ScrollIntoView(row);
    }

    private void DeleteRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CategoryRuleRow row })
        {
            _ruleRows.Remove(row);
            RulesPager.Configure(_ruleRows.Count, resetPage: false);
            RenderRulesPage();
        }
    }

    private void DeleteSelectedRule_Click(object sender, RoutedEventArgs e)
    {
        if (RulesGrid.SelectedItem is CategoryRuleRow row)
        {
            _ruleRows.Remove(row);
            RulesPager.Configure(_ruleRows.Count, resetPage: false);
            RenderRulesPage();
        }
    }

    private void ResetEventProfile_Click(object sender, RoutedEventArgs e)
    {
        EventProfileBox.Text = JsonSerializer.Serialize(new EventLogProfile(), ProfileJsonOptions);
    }

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        await LoadAllAsync();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving)
        {
            return;
        }

        if (!_loaded)
        {
            ViewMessage.Show(Window.GetWindow(this), "设置尚未加载完成，请稍候再保存。", "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!TryParseInt(PollIntervalBox, "轮询间隔", 100, 60_000, out var pollInterval) ||
            !TryParseInt(ReprintLookbackBox, "补打识别回溯小时", 1, 720, out var reprintLookback) ||
            !TryParseInt(CacheRetentionBox, "缓存保留天数", 1, 365, out var cacheRetentionDays) ||
            !TryParseInt(DataRetentionBox, "业务数据保留天数", 1, 3650, out var dataRetentionDays) ||
            !TryParseInt(EventLogPollIntervalBox, "事件日志轮询间隔", 1000, 300_000, out var eventPollInterval) ||
            !TryParseInt(EventLogLookbackBox, "事件日志回看分钟数", 1, 1440, out var eventLookback))
        {
            return;
        }

        var exportDirectory = ExportDirectoryBox.Text.Trim();
        if (exportDirectory.Length == 0)
        {
            exportDirectory = _services.Paths.DefaultExportDirectory;
        }

        try
        {
            exportDirectory = Path.GetFullPath(exportDirectory);
            Directory.CreateDirectory(exportDirectory);
            ExportDirectoryBox.Text = exportDirectory;
        }
        catch (Exception ex)
        {
            ViewMessage.Show(Window.GetWindow(this), "导出目录无效或无法创建：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        EventLogProfile profile;
        try
        {
            profile = JsonSerializer.Deserialize<EventLogProfile>(EventProfileBox.Text, ProfileJsonOptions)
                      ?? throw new JsonException("配置为空");
            PrintLogPolicy.Apply(profile);
            if (string.IsNullOrWhiteSpace(profile.OperationalLogName))
            {
                throw new JsonException("OperationalLogName 不能为空");
            }

            EventProfileBox.Text = JsonSerializer.Serialize(profile, ProfileJsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            ViewMessage.Show(Window.GetWindow(this),
                "高级事件 ID 配置不是有效的 JSON：\r\n" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var rules = new List<CategoryRule>();
        var seenRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var now = DateTime.UtcNow;
        for (var i = 0; i < _ruleRows.Count; i++)
        {
            var row = _ruleRows[i];
            var category = (row.Category ?? string.Empty).Trim();
            var keyword = (row.Keyword ?? string.Empty).Trim();
            if (category.Length == 0 && keyword.Length == 0)
            {
                continue;
            }

            if (category.Length == 0 || keyword.Length == 0)
            {
                ViewMessage.Show(Window.GetWindow(this),
                    $"第 {i + 1} 行规则需要同时填写“品类”和“关键词”。", "标签打印记数",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!int.TryParse((row.PriorityText ?? string.Empty).Trim(), out var priority) ||
                priority < 1 || priority > 100_000)
            {
                ViewMessage.Show(Window.GetWindow(this),
                    $"第 {i + 1} 行规则的优先级必须是 1–100000 的整数。", "标签打印记数",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!seenRules.Add(category + "\u001F" + keyword))
            {
                ViewMessage.Show(Window.GetWindow(this),
                    $"规则“{category} ← {keyword}”重复，请删除重复项。", "标签打印记数",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            rules.Add(new CategoryRule
            {
                Id = row.Id,
                Category = category,
                Keyword = keyword,
                Priority = priority,
                Enabled = row.Enabled,
                CreatedAtUtc = row.CreatedAtUtc == default ? now : row.CreatedAtUtc,
                UpdatedAtUtc = now,
            });
        }

        var settings = _services.Settings.Clone();
        settings.PollIntervalMs = pollInterval;
        settings.ReprintLookbackHours = reprintLookback;
        settings.AutoCleanCacheEnabled = AutoCleanCacheCheck.IsChecked == true;
        settings.CacheRetentionDays = cacheRetentionDays;
        settings.AutoCleanBusinessEnabled = AutoCleanBusinessCheck.IsChecked == true;
        settings.BackupBeforeCleanup = BackupBeforeCleanupCheck.IsChecked == true;
        settings.CleanHistoryEnabled = CleanHistoryCheck.IsChecked == true;
        settings.CleanEventsEnabled = CleanEventsCheck.IsChecked == true;
        settings.CleanAuditEnabled = CleanAuditCheck.IsChecked == true;
        settings.DataRetentionDays = dataRetentionDays;
        settings.EventLogPollIntervalMs = eventPollInterval;
        settings.EventLogLookbackMinutes = eventLookback;
        settings.EventLogEnabled = true;
        settings.EventLog = profile;
        settings.ExportDirectory = exportDirectory;
        settings.LabelNameSource = NameSourceFileFirstRadio.IsChecked == true
            ? LabelNameSource.FileNameFirst
            : NameSourceSingleFileRadio.IsChecked == true
                ? LabelNameSource.SingleSheetFileName
                : LabelNameSource.Auto;
        settings.MonitorAllPrinters = MonitorAllRadio.IsChecked == true;
        settings.AutoStart = AutoStartCheck.IsChecked == true;
        settings.MinimizeToTrayOnClose = MinimizeTrayCheck.IsChecked == true;
        settings.MinimizeToTrayOnMinimize = MinimizeOnMinimizeCheck.IsChecked == true;
        settings.StartMinimized = StartMinimizedCheck.IsChecked == true;
        settings.NotificationsEnabled = NotificationsCheck.IsChecked == true;
        // 用户在设置页明确配置过关闭行为，之后关闭窗口不再重复询问。
        settings.CloseActionChosen = true;

        if (_printersLoaded)
        {
            settings.MonitoredPrinters = _printerChoices
                .Where(choice => choice.IsSelected)
                .Select(choice => choice.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (!settings.MonitorAllPrinters && settings.MonitoredPrinters.Count == 0)
            {
                ViewMessage.Show(Window.GetWindow(this),
                    "选择了“仅监控以下打印机”，但没有勾选任何打印机。请至少选择一台，或改为监控全部打印机。",
                    "标签打印记数", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        // 只有“首次启用业务清理范围/开启自动清理/缩短业务保留期”这类更激进的变化才弹确认；
        // 保存本身仍不会立即删除业务数据（延后到启动/定时或手动清理），这里提前让用户确认未来会自动删什么。
        var previousSettings = _services.Settings;
        var businessScopesSelected =
            settings.CleanHistoryEnabled || settings.CleanEventsEnabled || settings.CleanAuditEnabled;
        var newlyEnabledScope =
            (settings.CleanHistoryEnabled && !previousSettings.CleanHistoryEnabled) ||
            (settings.CleanEventsEnabled && !previousSettings.CleanEventsEnabled) ||
            (settings.CleanAuditEnabled && !previousSettings.CleanAuditEnabled);
        var shortenedRetention = settings.DataRetentionDays < previousSettings.DataRetentionDays;
        var newlyEnabledAuto = settings.AutoCleanBusinessEnabled && !previousSettings.AutoCleanBusinessEnabled;
        if (settings.AutoCleanBusinessEnabled && businessScopesSelected &&
            (newlyEnabledScope || shortenedRetention || newlyEnabledAuto))
        {
            var confirmOptions = new DataCleanupOptions
            {
                CleanHistory = settings.CleanHistoryEnabled,
                CleanEvents = settings.CleanEventsEnabled,
                CleanAudit = settings.CleanAuditEnabled,
                RetentionDays = settings.DataRetentionDays,
            };
            var preview = await Task.Run(() => _services.PreviewDataCleanup(confirmOptions), CancellationToken.None);
            if (preview.TotalRecords > 0)
            {
                var cutoffLocal = preview.CutoffUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                var confirmText =
                    "保存后，自动清理将在下次启动或每 6 小时按新设置执行，预计会永久删除：\r\n\r\n" +
                    $"· 历史任务（含统计分析）：{preview.TerminalJobs} 条\r\n" +
                    $"· 异常记录：{preview.Events} 条\r\n" +
                    $"· 审核/修改记录：{preview.AuditLogs} 条（含随历史任务级联删除的部分）\r\n" +
                    $"· 截止时间：{cutoffLocal}（业务数据保留 {settings.DataRetentionDays} 天）\r\n" +
                    $"· 进行中任务：{preview.ActiveJobsKept} 条（不会删除）\r\n\r\n" +
                    (settings.BackupBeforeCleanup
                        ? "· 清理前会先备份数据库到数据目录 backups\\（保留最近 5 份；备份失败则取消清理）\r\n\r\n"
                        : "· 当前已关闭清理前备份\r\n\r\n") +
                    "保存设置本身不会立即删除业务数据；上述记录将在后续自动清理时删除，也可用“立即清理所选”先预览确认后执行。\r\n" +
                    "是否保存该清理设置？";
                var confirm = MessageBox.Show(
                    Window.GetWindow(this),
                    confirmText,
                    "确认启用业务数据清理",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes)
                {
                    return;
                }
            }
        }

        _saving = true;
        SaveButton.IsEnabled = false;
        var warnings = new List<string>();
        try
        {
            await _services.SaveSettingsAndRulesAsync(settings, rules, CancellationToken.None);
            if (!_services.Startup.TrySetEnabled(settings.AutoStart, out var startupMessage) && settings.AutoStart)
            {
                warnings.Add(startupMessage);
            }

            var reclassified = 0;
            try
            {
                reclassified = await _services.ReclassifyAutoCategoriesAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _services.Logger.Error("重新识别品类失败", ex);
                warnings.Add("规则已保存，但重新识别历史品类失败：" + ex.Message);
            }

            MaintenanceCleanupResult? cleanup = null;
            try
            {
                // 保存设置不立即删除业务数据（避免普通保存造成不可恢复的误删）；只立即清理日志/缓存。
                // 业务数据仍由启动时/每 6 小时自动清理（已勾选范围）或“立即清理所选”执行。
                cleanup = await Task.Run(() => _services.RunCacheCleanup(includeBusinessData: false), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _services.Logger.Error("保存设置后自动清理缓存失败", ex);
                warnings.Add("设置已保存，但自动清理缓存失败：" + ex.Message);
            }

            LoadSettingsToUi(_services.Settings);
            await UpdateDiagnosticsAsync();

            var message = new StringBuilder();
            message.AppendLine("设置已保存并已生效。");
            message.AppendLine($"已保存 {rules.Count} 条品类规则，重新识别了 {reclassified} 个未人工指定品类的任务。");
            if (cleanup is not null)
            {
                if (!cleanup.CacheAutoCleanupEnabled)
                {
                    message.AppendLine("自动清理日志/缓存已关闭（仍可点击“立即清理所选”手动清理）。");
                }
                else if (cleanup.Cache.TotalItemsDeleted > 0)
                {
                    message.AppendLine($"自动清理日志/缓存：日志归档 {cleanup.Cache.LogFilesDeleted} 个、" +
                                       $"临时解压缓存目录 {cleanup.Cache.CacheDirectoriesDeleted} 个。");
                }
                else
                {
                    message.AppendLine($"自动清理日志/缓存已启用（保留 {cleanup.CacheRetentionDays} 天），本次没有过期项。");
                }

                if (cleanup.Errors > 0)
                {
                    warnings.Add($"{cleanup.Errors} 项清理因占用、权限或数据库错误未完成，程序将在之后重试。");
                }
            }

            var deferredScopes = new List<string>();
            if (settings.CleanHistoryEnabled) deferredScopes.Add("历史记录/统计分析");
            if (settings.CleanEventsEnabled) deferredScopes.Add("异常记录");
            if (settings.CleanAuditEnabled) deferredScopes.Add("审核/修改记录");
            if (deferredScopes.Count > 0)
            {
                if (settings.AutoCleanBusinessEnabled)
                {
                    message.AppendLine(
                        $"业务数据清理范围已保存（{string.Join("、", deferredScopes)}，保留 {settings.DataRetentionDays} 天）；" +
                        "保存设置时不会立即删除业务数据，将在下次启动或每 6 小时自动清理" +
                        (settings.BackupBeforeCleanup ? "（清理前先备份数据库）" : string.Empty) +
                        "，也可点击“立即清理所选”立即执行（先预览确认）。");
                }
                else
                {
                    message.AppendLine(
                        $"业务数据清理范围已保存（{string.Join("、", deferredScopes)}，保留 {settings.DataRetentionDays} 天），" +
                        "但“自动清理业务数据”已关闭：自动清理不会删除业务数据，仅“立即清理所选”手动执行。");
                }
            }
            else if (settings.AutoCleanBusinessEnabled)
            {
                message.AppendLine("自动清理业务数据已开启，但未勾选任何业务范围，不会删除历史、异常或审核数据。");
            }

            message.AppendLine("打印日志采集始终开启，保留 307、805、372 和标准打印服务通道。");

            foreach (var warning in warnings)
            {
                message.AppendLine("提示：" + warning);
            }

            ViewMessage.Show(Window.GetWindow(this), message.ToString().TrimEnd(), "保存成功",
                MessageBoxButton.OK, warnings.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("保存设置失败", ex);
            ViewMessage.Show(Window.GetWindow(this), "保存失败：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _saving = false;
            SaveButton.IsEnabled = true;
        }
    }

    private bool TryParseInt(TextBox box, string fieldName, int min, int max, out int value)
    {
        if (!int.TryParse(box.Text.Trim(), out value) || value < min || value > max)
        {
            ViewMessage.Show(Window.GetWindow(this),
                $"{fieldName}必须是 {min}–{max} 之间的整数。", "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            box.Focus();
            return false;
        }

        return true;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes + " B";
        }

        if (bytes < 1024 * 1024)
        {
            return (bytes / 1024.0).ToString("0.0") + " KB";
        }

        return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
    }
}
