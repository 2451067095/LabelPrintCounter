using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using LabelPrintCounter.App.Services;
using LabelPrintCounter.App.Views;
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

namespace LabelPrintCounter.App;

public partial class App : Application
{
    // 单实例/唤醒事件名；测试时可用 LABELPRINTCOUNTER_INSTANCE_SUFFIX 指定独立后缀，避免与正在运行的正式实例互相唤醒。
    private static string InstanceScopeSuffix
    {
        get
        {
            var suffix = Environment.GetEnvironmentVariable("LABELPRINTCOUNTER_INSTANCE_SUFFIX");
            if (string.IsNullOrWhiteSpace(suffix))
            {
                return string.Empty;
            }

            var trimmed = suffix.Trim();
            // 仅允许短 ASCII 标识，避免非法字符导致 Mutex/Event 名称抛异常；生产误设也不会创建出隐蔽并行实例。
            if (trimmed.Length > 32 ||
                !trimmed.All(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                                  (c >= '0' && c <= '9') || c == '_' || c == '-'))
            {
                return string.Empty;
            }

            return "." + trimmed;
        }
    }

    // v1.8.4 起使用新一代单实例名称：旧版 v1.6.x/1.8.3 持有的是旧名称，不能再拦截新版本启动，
    // 避免“双击新版却弹出旧版窗口（旧版界面可能显示更早版本号）”。同代实例之间仍正常唤醒。
    private const string InstanceGenerationSuffix = ".v2";
    private static string InstanceMutexName => @"Local\LabelPrintCounter.SingleInstance" + InstanceGenerationSuffix + InstanceScopeSuffix;
    private static string ShowWindowEventName => @"Local\LabelPrintCounter.ShowMainWindow" + InstanceGenerationSuffix + InstanceScopeSuffix;
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private RegisteredWaitHandle? _showWindowWait;
    private bool _ownsMutex;
    private bool _trayHintShown;

    private volatile bool _showWindowRequested;
    private AppServices? _services;
    private MainWindow? _mainWindow;
    private TrayIconService? _tray;
    private FileLogger? _logger;
    private System.Threading.Timer? _cacheCleanupTimer;
    private OperationalStatsLogger? _statsLogger;
    private OfficeContextTracker? _officeContextTracker;
    private WpsBridgeService? _wpsBridge;

    public bool IsExiting { get; private set; }

    public void MarkExiting() => IsExiting = true;

    public void ExitApplication()
    {
        IsExiting = true;
        Shutdown();
    }

    /// <summary>关闭窗口隐藏到托盘后给出一次明确提示，避免用户找不到托盘图标。</summary>
    public void NotifyMinimizedToTray()
    {
        if (_trayHintShown)
        {
            return;
        }

        _trayHintShown = true;
        _tray?.ShowBalloon(new NotificationMessage
        {
            Title = "标签打印记数仍在后台运行",
            Message = "窗口已隐藏到系统托盘；单击/双击任务栏右下角 ^ 中的图标，或再次打开本软件即可恢复窗口。",
            Severity = NotificationSeverity.Info,
            TimestampUtc = DateTime.UtcNow,
        });
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppPaths? startupPaths = null;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _logger?.Error("未观察到的后台任务异常", args.Exception);
            args.SetObserved();
        };

        try
        {
            var startup = await AdministratorStartup.BeginAsync(e.Args);
            if (startup.Exit)
            {
                Shutdown(startup.Code);
                return;
            }
            var elevatedRelaunch = e.Args.Any(a => string.Equals(a, "--elevated-relaunch", StringComparison.OrdinalIgnoreCase));
            if (!elevatedRelaunch && OlderInstanceIsRunning())
            {
                MessageBox.Show("检测到旧版本正在运行。请等打印结束后从托盘退出旧版，再打开新版。", "标签打印记数",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            var instanceAcquired = TryAcquireSingleInstance(elevatedRelaunch);
            if (!instanceAcquired)
            {
                // 二次启动不再只弹“请去托盘找”：通知已运行的实例恢复窗口（含隐藏到托盘/最小化的情况）。
                if (!elevatedRelaunch && TrySignalExistingInstance())
                {
                    // 旧实例可能在收到唤醒信号前后正在退出；短暂等待接管互斥量，能接管则正常启动，避免“两边都没实例”。
                    instanceAcquired = TryAcquireSingleInstanceFor(TimeSpan.FromSeconds(2));
                    if (!instanceAcquired)
                    {
                        Shutdown();
                        return;
                    }
                }
                else if (!elevatedRelaunch)
                {
                    // 唤醒事件已注销（旧实例已退出/正在退出），但互斥量可能尚未释放；等待接管而不是直接报“已在运行”。
                    instanceAcquired = TryAcquireSingleInstanceFor(TimeSpan.FromSeconds(5));
                }

                if (!instanceAcquired)
                {
                    MessageBox.Show(
                        "标签打印记数已经在运行。\r\n" +
                        "请查看任务栏右下角 ^ 展开区域中的托盘图标（单击或双击可恢复窗口），或再次打开本软件。",
                        "标签打印记数",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    Shutdown();
                    return;
                }
            }

            StartShowWindowListener();

            var customDataDirectory = GetArgumentValue(e.Args, "--data-dir") ??
                                      Environment.GetEnvironmentVariable("LABELPRINTCOUNTER_DATA_DIR");
            startupPaths = AppPaths.ResolveForStartup(customDataDirectory);
            var paths = startupPaths;
            Directory.CreateDirectory(paths.DataDirectory);
            Directory.CreateDirectory(paths.LogDirectory);
            _logger = new FileLogger(Path.Combine(paths.LogDirectory, "app.log"));
            _logger.Info("启动阶段：路径与日志已初始化");
            if (startup.Notice.Length > 0) _logger.Info(startup.Notice);

            if (_showWindowEvent is not null)
            {
                _logger.Info("单实例唤醒事件已注册");
            }
            if (paths.IsFallbackDataDirectory)
            {
                _logger.Info(
                    $"默认数据目录不可用（{paths.DataDirectoryFallbackReason}），已改用便携数据目录：{paths.DataDirectory}；" +
                    $"原默认目录：{paths.RequestedDataDirectory}");
            }

            var factory = new SqliteConnectionFactory(paths.DatabasePath);
            DatabaseInitializer.Initialize(factory);
            _logger.Info("启动阶段：数据库已初始化");

            var jobs = new SqlitePrintJobRepository(factory);
            var events = new SqlitePrintEventRepository(factory);
            var rules = new SqliteCategoryRuleRepository(factory);
            var settingsRepository = new SqliteSettingsRepository(factory);
            var audit = new SqliteAuditLogRepository(factory);
            var printers = new SqlitePrinterRepository(factory);
            var settingsService = new SettingsService(settingsRepository, paths);
            var settings = await settingsService.LoadAsync();
            _logger.Info("启动阶段：设置已加载");

            // 一次性修复历史事件归属错位（JobId 回绕 + 文档名被脱敏为“打印文档”导致旧任务抢走 307/310）。
            // 只读诊断导出不修改数据库；正常启动在监控开始前执行一次，幂等且带标记。
            if (!e.Args.Contains("--export-diagnostics", StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var repair = new EventLinkRepairService(jobs, events, settingsRepository);
                    var repairReport = await repair.RepairOnceAsync();
                    if (repairReport.AlreadyDone)
                    {
                        _logger.Info("事件日志归属修复：已完成（跳过）");
                    }
                    else if (repairReport.MovedEvents > 0 || repairReport.RestoredJobs > 0 || repairReport.RepairedTargetJobs > 0)
                    {
                        _logger.Info(
                            $"事件日志归属修复完成：移动 {repairReport.MovedEvents} 条事件，修复 {repairReport.RepairedTargetJobs} 个任务，" +
                            $"恢复 {repairReport.RestoredJobs} 个历史任务。");
                        foreach (var sample in repairReport.Samples)
                        {
                            _logger.Info("  归属修复：" + sample);
                        }
                    }
                    else
                    {
                        _logger.Info("事件日志归属修复：无需修复");
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error("事件日志归属修复失败（不阻塞启动）", ex);
                }
            }

            var eventLogSource = new PrintServiceEventLogSource();
            PrintLogPolicy.Apply(settings);
            string? logWarning = null;
            if (!e.Args.Contains("--export-diagnostics", StringComparer.OrdinalIgnoreCase))
            {
                var check = await PrintLogPolicy.EnsureAsync(eventLogSource, settings.EventLog, CancellationToken.None);
                _logger.Info(check.Message);
                if (!check.Success) logWarning = check.Message;
            }
            var startHidden = settings.StartMinimized ||
                              e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

            var officeContextTracker = new OfficeContextTracker();
            try
            {
                officeContextTracker.Start();
                _officeContextTracker = officeContextTracker;
                _logger.Info("启动阶段：Excel/WPS 标签模板识别已启动");
            }
            catch (Exception ex)
            {
                _logger.Error("启动 Excel/WPS 标签模板识别失败", ex);
            }

            var wpsBridge = new WpsBridgeService(
                officeContextTracker,
                message => _logger?.Info(message));
            try
            {
                wpsBridge.Start();
                _wpsBridge = wpsBridge;
                _logger.Info("启动阶段：WPS 桥接（内置加载项）已初始化");
            }
            catch (Exception ex)
            {
                _logger.Error("启动 WPS 桥接失败", ex);
            }

            var collector = new WinSpoolPrinterCollector();
            var notifier = new UiNotifier();
            var monitor = new PrintMonitorService(
                collector,
                eventLogSource,
                jobs,
                events,
                printers,
                rules,
                settingsRepository,
                new KeywordCategoryClassifier(),
                notifier,
                new SystemClock(),
                settings,
            new OfficeTemplateResolver(officeContextTracker, _logger.Info));
            await monitor.InitializeAsync();
            _logger.Info("启动阶段：监控服务已初始化");

            var services = new AppServices(
                paths,
                settings,
                settingsService,
                jobs,
                events,
                rules,
                audit,
                printers,
                new PrintExportService(),
                collector,
                eventLogSource,
                monitor,
                notifier,
                new StartupService(paths.UsesPortableDataDirectory ? $"--data-dir \"{paths.DataDirectory}\"" : null),
                _logger,
                officeContextTracker,
                wpsBridge);
            var host = new MonitorHostService(monitor, () => services.Settings, _logger);
            services.Host = host;
            _services = services;

            // 同步开机自启项：使用中文名称/当前 exe 路径，并清理旧版英文启动项。
            try
            {
                if (!services.Startup.TrySetEnabled(settings.AutoStart, out var startupSyncMessage))
                {
                    _logger.Info("开机自启项同步失败：" + startupSyncMessage);
                }
                else
                {
                    _logger.Info("开机自启项同步：" + startupSyncMessage);
                }
            }
            catch (Exception ex)
            {
                _logger.Error("同步开机自启项失败", ex);
            }

            try
            {
                services.RunCacheCleanup();
            }
            catch (Exception ex)
            {
                _logger.Error("启动时自动清理缓存失败", ex);
            }

            _cacheCleanupTimer = new System.Threading.Timer(
                _ => RunScheduledCacheCleanup(),
                null,
                TimeSpan.FromHours(6),
                TimeSpan.FromHours(6));

            // 技术支持/现场排查：--export-diagnostics <zip 路径>，不创建窗口与托盘，导出后退出。
            // 用法：标签打印记数.exe --minimized --export-diagnostics "D:\logs\诊断包.zip"
            var diagnosticsIndex = Array.IndexOf(e.Args, "--export-diagnostics");
            if (diagnosticsIndex >= 0 && diagnosticsIndex + 1 < e.Args.Length)
            {
                var diagnosticsPath = e.Args[diagnosticsIndex + 1];
                try
                {
                    _logger.Info("诊断导出：开始 → " + diagnosticsPath);
                    var exported = new DiagnosticsExportService(services).Export(diagnosticsPath);
                    _logger.Info("诊断导出完成：" + exported);
                }
                catch (Exception ex)
                {
                    _logger.Error("诊断导出失败", ex);
                }

                Shutdown(0);
                return;
            }

            var mainWindow = new MainWindow(services);
            _logger.Info("启动阶段：主窗口已创建");
            _mainWindow = mainWindow;
            MainWindow = mainWindow;
            _tray = new TrayIconService(ShowMainWindow, TogglePause, ExitApplication, () => _services?.Host.IsPaused ?? false);
            _logger.Info("启动阶段：托盘图标已创建");
            notifier.NotificationReceived += OnNotificationReceived;

            host.Start();
            if (logWarning is not null)
                MessageBox.Show(logWarning + "\r\n可在设置中查看读取状态并重试。",
                    "打印日志未就绪", MessageBoxButton.OK, MessageBoxImage.Warning);
            _logger.Info("启动阶段：后台监控已启动");
            _statsLogger = new OperationalStatsLogger(_services);
            _logger.Info("启动阶段：运行统计日志已启动（默认开启，每分钟写入 logs\\stats-YYYYMMDD.log）");
            if (!startHidden || _showWindowRequested)
            {
                _showWindowRequested = false;
                mainWindow.Show();
                var bridgeStatus = wpsBridge.GetStatus();
                if (bridgeStatus.WpsDetected
                    && bridgeStatus.AddinInstalled
                    && bridgeStatus.AddinChanged
                    && bridgeStatus.ContextsReceived == 0)
                {
                    mainWindow.ShowNotification(new NotificationMessage
                    {
                        Title = "WPS 模板识别",
                        Message = "已安装内置 WPS 桥接，请重启 WPS 后生效；首次如提示允许加载项，请选择允许。",
                        Severity = NotificationSeverity.Info,
                        TimestampUtc = DateTime.UtcNow,
                    });
                }
            }

            if (!settings.FirstRunCompleted)
            {
                var setupWindow = new FirstRunSetupWindow(services);
                if (mainWindow.IsVisible)
                {
                    setupWindow.Owner = mainWindow;
                }

                _logger.Info("启动阶段：显示首次运行环境检查");
                setupWindow.ShowDialog();
                _logger.Info("首次运行环境检查已关闭");
            }

            _logger.Info($"启动完成；数据目录={paths.DataDirectory}；隐藏启动={startHidden}");
        }
        catch (Exception ex)
        {
            _logger?.Error("启动失败", ex);
            var dataHint = startupPaths is not null
                ? $"\r\n数据目录：{startupPaths.DataDirectory}"
                : string.Empty;
            var logHint = startupPaths is not null
                ? Path.Combine(startupPaths.LogDirectory, "app.log")
                : @"%LocalAppData%\LabelPrintCounter\logs\app.log";
            MessageBox.Show(
                "标签打印记数启动失败：\r\n" + ex.Message +
                dataHint +
                "\r\n\r\n若提示“拒绝访问”，请检查安全软件是否拦截了本软件写入数据目录，" +
                "也可在快捷方式或命令行中用 --data-dir 指定可写数据目录。\r\n" +
                "日志位置：" + logHint,
                "标签打印记数",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsExiting = true;
        try
        {
            _showWindowWait?.Unregister(null);
        }
        catch
        {
        }

        _showWindowWait = null;
        try
        {
            _showWindowEvent?.Dispose();
        }
        catch
        {
        }

        _showWindowEvent = null;
        try
        {
            _cacheCleanupTimer?.Dispose();
        }
        catch
        {
        }

        _cacheCleanupTimer = null;

        try
        {
            _statsLogger?.Dispose();
        }
        catch
        {
        }

        _statsLogger = null;

        try
        {
            var stopTask = _services?.Host?.StopAsync();
            stopTask?.Wait(4000);
        }
        catch (Exception ex)
        {
            _logger?.Error("退出时停止监控循环失败", ex);
        }

        try
        {
            _tray?.Dispose();
        }
        catch
        {
        }

        _tray = null;
        try
        {
            _wpsBridge?.Dispose();
        }
        catch
        {
        }

        _wpsBridge = null;
        try
        {
            _officeContextTracker?.Dispose();
        }
        catch
        {
        }

        _officeContextTracker = null;
        if (_instanceMutex is not null)
        {
            try
            {
                if (_ownsMutex)
                {
                    _instanceMutex.ReleaseMutex();
                }
            }
            catch
            {
            }

            _instanceMutex.Dispose();
            _instanceMutex = null;
            _ownsMutex = false;
        }

        base.OnExit(e);
    }

    private void RunScheduledCacheCleanup()
    {
        try
        {
            _services?.RunCacheCleanup();
        }
        catch (Exception ex)
        {
            _logger?.Error("定时自动清理缓存失败", ex);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsExiting = true;
        base.OnSessionEnding(e);
    }

    // 管理员进程不应强行结束旧版本及其子进程，避免中断数据库写入或尚未登记的打印任务。
    private static bool OlderInstanceIsRunning()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LABELPRINTCOUNTER_INSTANCE_SUFFIX")))
            return false;
        using var current = Process.GetCurrentProcess();
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        foreach (var name in new[] { "标签打印记数", "LabelPrintCounter" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (process.Id == current.Id || process.SessionId != current.SessionId) continue;
                        var path = process.MainModule?.FileName;
                        if (string.IsNullOrEmpty(path)) continue;
                        var info = FileVersionInfo.GetVersionInfo(path);
                        if (Version.TryParse(info.FileVersion, out var other) && other < version &&
                            (info.ProductName?.Contains("标签打印记数", StringComparison.Ordinal) == true ||
                             path.Contains("LabelPrintCounter", StringComparison.OrdinalIgnoreCase)))
                            return true;
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
                    {
                        // 进程可能已退出，同版本仍由单实例互斥量保护。
                    }
                }
            }
        }
        return false;
    }

    private bool TryAcquireSingleInstance(bool elevatedRelaunch)
    {
        var mutex = new Mutex(initiallyOwned: true, InstanceMutexName, out var createdNew);
        if (createdNew)
        {
            _instanceMutex = mutex;
            _ownsMutex = true;
            return true;
        }

        if (elevatedRelaunch)
        {
            // 旧实例收到管理员重启请求后正在退出；给新实例最多 10 秒时间接管互斥量。
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    if (mutex.WaitOne(200))
                    {
                        _instanceMutex = mutex;
                        _ownsMutex = true;
                        return true;
                    }
                }
                catch (AbandonedMutexException)
                {
                    _instanceMutex = mutex;
                    _ownsMutex = true;
                    return true;
                }
            }
        }

        mutex.Dispose();
        return false;
    }

    /// <summary>在指定时间内反复尝试接管单实例互斥量（用于旧实例正在退出的短暂窗口）。</summary>
    private bool TryAcquireSingleInstanceFor(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        do
        {
            if (TryAcquireSingleInstance(false))
            {
                return true;
            }

            Thread.Sleep(150);
        }
        while (DateTime.UtcNow < deadline);

        return false;
    }

    /// <summary>向已运行的实例发送“恢复主窗口”信号；成功返回 true，二次启动直接退出。</summary>
    private static bool TrySignalExistingInstance()
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var showEvent = EventWaitHandle.OpenExisting(ShowWindowEventName);
                showEvent.Set();
                return true;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // 首实例刚拿到互斥量、尚未创建唤醒事件；短暂重试。
                Thread.Sleep(100);
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>首实例监听唤醒事件，收到后把隐藏/最小化的主窗口恢复到前台。</summary>
    private void StartShowWindowListener()
    {
        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
            _showWindowWait = ThreadPool.RegisterWaitForSingleObject(
                _showWindowEvent,
                (_, timedOut) =>
                {
                    if (timedOut)
                    {
                        return;
                    }

                    _logger?.Info("收到二次启动唤醒请求，准备恢复主窗口");
                    Dispatcher.BeginInvoke(new Action(ShowMainWindow), DispatcherPriority.Normal);
                },
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            _logger?.Error("注册单实例唤醒事件失败", ex);
        }
    }

    private static string? GetArgumentValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }

            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i][(name.Length + 1)..];
            }
        }

        return null;
    }

    private void OnNotificationReceived(NotificationMessage message)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_mainWindow is { IsVisible: true } && _mainWindow.WindowState != WindowState.Minimized)
            {
                _mainWindow.ShowNotification(message);
            }
            else
            {
                _tray?.ShowBalloon(message);
            }
        }));
    }

    private void ShowMainWindow()
    {
        var window = _mainWindow;
        if (window is null)
        {
            _showWindowRequested = true;
            return;
        }

        _logger?.Info("恢复主窗口显示");
        if (!window.IsVisible)
        {
            window.Show();
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    private void TogglePause()
    {
        var host = _services?.Host;
        if (host is null)
        {
            return;
        }

        host.SetPaused(!host.IsPaused);
        _mainWindow?.OnMonitoringStateChanged();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.Error("界面线程未处理异常", e.Exception);
        try
        {
            MessageBox.Show(
                "程序遇到未处理的界面异常，已记录日志，界面可继续使用。\r\n" +
                "错误：" + e.Exception.Message,
                "标签打印记数",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch
        {
        }

        e.Handled = true;
    }
}
