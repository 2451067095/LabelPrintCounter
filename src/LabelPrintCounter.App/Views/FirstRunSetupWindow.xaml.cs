using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using LabelPrintCounter.App.Services;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Office;
using Microsoft.Win32;

namespace LabelPrintCounter.App.Views;

/// <summary>
/// 首次使用/运行环境检查：确认 WPS 桥接、Microsoft Excel、打印队列、打印日志、启动与缓存设置。
/// 仅安装本程序自带的 WPS 桥接加载项；WPS/Office 外部软件缺失时提供下载与配置引导。
/// </summary>
public partial class FirstRunSetupWindow : Window
{
    private const string JobTitlePolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Printers";
    private const string JobTitlePolicyValue = "ShowJobTitleInEventLogs";

    private static readonly Brush OkBrush = CreateBrush(0x16, 0xA3, 0x4A);
    private static readonly Brush WarningBrush = CreateBrush(0xD9, 0x77, 0x06);
    private static readonly Brush ErrorBrush = CreateBrush(0xDC, 0x26, 0x26);
    private static readonly Brush InfoBrush = CreateBrush(0x64, 0x72, 0x8A);

    private readonly AppServices _services;
    private readonly bool _firstRun;
    private readonly List<string> _pendingItems = new();
    private bool _checking;
    private bool _busy;
    private bool _lastWpsInstalled;
    private bool _logCanEnable;
    private bool _isAdmin;
    private OfficeInstallationInfo? _office;

    public FirstRunSetupWindow(AppServices services)
    {
        _services = services;
        _firstRun = !services.Settings.FirstRunCompleted;
        InitializeComponent();

        AutoStartCheck.IsChecked = _firstRun || services.Settings.AutoStart;
        AutoCleanCacheCheck.IsChecked = services.Settings.AutoCleanCacheEnabled;
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.8.4";
        var fallbackNote = services.Paths.IsFallbackDataDirectory
            ? "（默认数据目录不可写，已改用便携目录）"
            : string.Empty;
        SetupInfoText.Text = $"当前版本 v{version} · 数据目录：{services.Paths.DataDirectory}{fallbackNote}";
        ApplyButtonStates();
        Loaded += async (_, _) => await RefreshChecksAsync();
    }

    private async Task RefreshChecksAsync()
    {
        if (_checking)
        {
            return;
        }

        _checking = true;
        try
        {
            _pendingItems.Clear();
            var office = OfficeInstallationProbe.Detect();
            _office = office;
            var bridge = _services.WpsBridge.GetStatus();
            var officeContext = _services.OfficeContext.GetStatus();
            var wpsRunning = IsProcessRunning("wps") || IsProcessRunning("et");
            var wpsReady = UpdateWpsStatus(office, bridge, officeContext, wpsRunning);
            UpdateExcelStatus(office);

            if (!office.WpsInstalled && !office.ExcelInstalled)
            {
                _pendingItems.Add("未检测到 WPS 或 Microsoft Excel");
            }
            else if (office.WpsInstalled && !wpsReady)
            {
                _pendingItems.Add("WPS 标签识别未就绪");
            }

            await RefreshPrinterAsync();
            await RefreshLogAsync();
            UpdateOverallStatus();
        }
        catch (Exception ex)
        {
            _services.Logger.Error("运行环境检查失败", ex);
            OverallStatusText.Text = "检查失败：" + ex.Message;
        }
        finally
        {
            _checking = false;
            ApplyButtonStates();
        }
    }

    private bool UpdateWpsStatus(
        OfficeInstallationInfo office,
        LabelPrintCounter.Windows.WpsBridge.WpsBridgeStatus bridge,
        OfficeContextStatus officeContext,
        bool wpsRunning)
    {
        _lastWpsInstalled = office.WpsInstalled;
        var recent = officeContext.RecentSnapshots;
        var bridgeSnapshot = recent.LastOrDefault(snapshot =>
            string.Equals(snapshot.ProgramId, "WPS-Bridge", StringComparison.OrdinalIgnoreCase));
        var comSnapshot = recent.LastOrDefault(snapshot =>
            snapshot.ProgramId.StartsWith("KET", StringComparison.OrdinalIgnoreCase));
        var connected = bridge.ContextsReceived > 0 || bridgeSnapshot is not null || comSnapshot is not null;
        var latest = bridgeSnapshot ?? comSnapshot;

        WpsRepairButton.Visibility = office.WpsInstalled ? Visibility.Visible : Visibility.Collapsed;
        WpsLaunchButton.Visibility = office.WpsInstalled ? Visibility.Visible : Visibility.Collapsed;
        WpsDownloadButton.Visibility = office.WpsInstalled ? Visibility.Collapsed : Visibility.Visible;

        if (!office.WpsInstalled)
        {
            if (office.ExcelInstalled)
            {
                SetStatus(WpsDot, InfoBrush);
                WpsStatusText.Text = "未安装 WPS（当前使用 Microsoft Excel）";
                WpsDetailText.Text = "已检测到 Microsoft Excel，标签识别将使用 Excel COM；无需安装 WPS。如希望改用 WPS，可点击“下载 WPS”。";
            }
            else
            {
                SetStatus(WpsDot, WarningBrush);
                WpsStatusText.Text = "未检测到 WPS";
                WpsDetailText.Text = "标签模板识别需要 WPS 或 Microsoft Excel。请安装 WPS（推荐）或 Microsoft Excel，安装完成后点击“重新检测”。";
            }

            return false;
        }

        if (!bridge.AddinInstalled)
        {
            SetStatus(WpsDot, ErrorBrush);
            WpsStatusText.Text = "WPS 已安装，但内置桥接加载项未安装";
            var message = string.IsNullOrWhiteSpace(bridge.AddinMessage)
                ? "请点击“安装 / 修复桥接”重试。"
                : bridge.AddinMessage;
            WpsDetailText.Text = message + " 如仍失败，请检查当前用户对 %APPDATA%\\kingsoft\\wps 的写入权限。";
            return false;
        }

        if (connected)
        {
            SetStatus(WpsDot, OkBrush);
            WpsStatusText.Text = "WPS 标签识别正常";
            var source = bridgeSnapshot is not null || bridge.ContextsReceived > 0 ? "内置桥接" : "COM 备用通道";
            var latestWorkbook = latest?.WorkbookName ?? bridge.LastWorkbookName;
            var latestSheet = latest?.ActiveSheetName ?? bridge.LastSheetName;
            var latestAt = latest?.ObservedAtUtc ?? bridge.LastContextAtUtc;
            WpsDetailText.Text = string.IsNullOrWhiteSpace(latestWorkbook)
                ? $"已收到 WPS 活动工作表上报（{source}）。"
                : $"已收到 WPS 活动工作表上报（{source}）：{latestWorkbook} / {latestSheet}（{FormatLocal(latestAt)}）。";
            return true;
        }

        if (bridge.AddinChanged)
        {
            SetStatus(WpsDot, WarningBrush);
            WpsStatusText.Text = "桥接加载项已安装/更新，需要重启 WPS 生效";
            WpsDetailText.Text = "请保存 WPS 文档并完全退出 WPS（包括托盘图标）后重新打开；首次加载弹出“是否信任”时点“确定”；" +
                                 "再打开标签工作簿并点击“重新检测”。";
            return false;
        }

        if (wpsRunning)
        {
            SetStatus(WpsDot, WarningBrush);
            WpsStatusText.Text = "检测到 WPS 正在运行，但尚未收到活动工作表";
            WpsDetailText.Text = "请在 WPS 中打开标签工作簿；首次加载如弹出“是否信任”请点“确定”。" +
                                 "若没有上报，请保存文档后重启 WPS，再点击“重新检测”。";
            return false;
        }

        SetStatus(WpsDot, WarningBrush);
        WpsStatusText.Text = "桥接加载项已安装，等待启动 WPS";
        WpsDetailText.Text = "点击“启动 WPS”，在 WPS 中打开标签工作簿；首次加载弹出“是否信任”时点“确定”；然后点击“重新检测”。";
        return false;
    }

    private void UpdateExcelStatus(OfficeInstallationInfo office)
    {
        ExcelDownloadButton.Visibility = !office.ExcelInstalled && !office.WpsInstalled
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (office.ExcelInstalled)
        {
            SetStatus(ExcelDot, OkBrush);
            ExcelStatusText.Text = "Microsoft Excel 已安装";
            var version = string.IsNullOrWhiteSpace(office.ExcelVersion) ? string.Empty : $"（{office.ExcelVersion}）";
            ExcelDetailText.Text = $"{office.ExcelExecutablePath}{version}。打开工作簿后可通过 Excel.Application 自动识别标签模板，无需安装 Office 加载项。";
        }
        else if (office.WpsInstalled)
        {
            SetStatus(ExcelDot, InfoBrush);
            ExcelStatusText.Text = "未安装 Microsoft Excel（当前使用 WPS）";
            ExcelDetailText.Text = "已检测到 WPS，模板识别使用 WPS 内置桥接，不需要额外安装 Microsoft Office。";
        }
        else
        {
            SetStatus(ExcelDot, WarningBrush);
            ExcelStatusText.Text = "未检测到 Microsoft Excel";
            ExcelDetailText.Text = "请安装 Microsoft Excel 或 WPS；安装后点击“重新检测”。";
        }
    }

    private async Task RefreshPrinterAsync()
    {
        try
        {
            var result = await _services.Collector.DiscoverAsync(CancellationToken.None);
            if (!result.SpoolerReachable)
            {
                SetStatus(PrinterDot, ErrorBrush);
                PrinterStatusText.Text = "打印队列访问失败";
                PrinterDetailText.Text = (string.IsNullOrWhiteSpace(result.ErrorMessage)
                                             ? "无法访问 Windows 打印队列。"
                                             : result.ErrorMessage) +
                                         " 请点击“以管理员身份重新启动”，并确认 Print Spooler 服务正在运行。";
                _pendingItems.Add("打印队列访问失败");
                return;
            }

            if (result.Printers.Count == 0)
            {
                SetStatus(PrinterDot, WarningBrush);
                PrinterStatusText.Text = "打印队列可访问，但未发现打印机";
                PrinterDetailText.Text = "请点击“打开打印机设置”添加标签打印机；安装驱动后再点击“重新检测”。";
                _pendingItems.Add("未发现打印机");
                return;
            }

            SetStatus(PrinterDot, OkBrush);
            PrinterStatusText.Text = $"打印队列正常（发现 {result.Printers.Count} 台打印机）";
            var failures = result.Failures.Count > 0
                ? $"，其中 {result.Failures.Count} 台读取状态失败（详见设置页诊断）"
                : string.Empty;
            PrinterDetailText.Text = $"已发现 {result.Printers.Count} 台打印机{failures}。打印任务将由监控循环自动采集。";
        }
        catch (Exception ex)
        {
            SetStatus(PrinterDot, ErrorBrush);
            PrinterStatusText.Text = "打印队列检查失败";
            PrinterDetailText.Text = ex.Message + " 请以管理员身份重启或检查 Print Spooler 服务。";
            _pendingItems.Add("打印队列检查失败");
        }
    }

    private async Task RefreshLogAsync()
    {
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

        _logCanEnable = false;
        _isAdmin = logs.Any(log => log.IsAdministrator);
        RestartAdminButton.Visibility = _isAdmin ? Visibility.Collapsed : Visibility.Visible;
        EnablePolicyButton.Visibility = Visibility.Collapsed;

        var operational = logs.FirstOrDefault(log =>
                              string.Equals(log.LogName, _services.Settings.EventLog.OperationalLogName, StringComparison.OrdinalIgnoreCase))
                          ?? logs.FirstOrDefault();
        if (operational is null)
        {
            SetStatus(LogDot, WarningBrush);
            LogStatusText.Text = "未能读取打印操作日志状态";
            LogDetailText.Text = (string.IsNullOrWhiteSpace(logError) ? "无法读取打印服务事件日志状态。" : logError) +
                                 " 仍可仅依赖打印队列轮询；如需启用日志，请以管理员身份重新启动后重试。";
            _pendingItems.Add("打印操作日志状态未知");
            return;
        }

        var adminText = _isAdmin ? "当前为管理员权限。" : "当前为标准用户权限。";
        if (!string.IsNullOrWhiteSpace(operational.ReadError))
        {
            SetStatus(LogDot, WarningBrush);
            LogStatusText.Text = "打印操作日志试读失败";
            LogDetailText.Text = operational.ReadError;
            _pendingItems.Add("操作日志试读失败");
            return;
        }
        if (!operational.Exists || !operational.Accessible)
        {
            SetStatus(LogDot, WarningBrush);
            LogStatusText.Text = "打印操作日志不可用";
            LogDetailText.Text = (string.IsNullOrWhiteSpace(operational.ReadError) ? operational.Message : operational.ReadError) +
                                 " " + adminText + "请以管理员身份重新启动后重试。";
            _pendingItems.Add("打印操作日志不可用");
            return;
        }

        if (!operational.Enabled)
        {
            SetStatus(LogDot, WarningBrush);
            LogStatusText.Text = "打印操作日志未启用";
            _logCanEnable = true;
            LogDetailText.Text = _isAdmin
                ? "点击“启用打印操作日志”即可启用；用于补录轮询间隙消失的任务。文档名策略可在日志启用后开启。"
                : "启用需要管理员权限：请点击“以管理员身份重新启动”，在管理员窗口中继续本检查。";
            _pendingItems.Add("打印操作日志未启用");
            return;
        }

        if (!operational.PolicyAllowsJobTitles)
        {
            SetStatus(LogDot, WarningBrush);
            LogStatusText.Text = "打印操作日志已启用，但文档名策略未开启";
            LogDetailText.Text = "打印事件中的文档名可能被系统隐藏为“打印文档”。" +
                                 (_isAdmin
                                     ? "点击“开启文档名策略”可写入本机策略 ShowJobTitleInEventLogs=1；也可由管理员通过组策略统一部署。"
                                     : "请点击“以管理员身份重新启动”，然后在管理员窗口中开启文档名策略。");
            if (_isAdmin)
            {
                EnablePolicyButton.Visibility = Visibility.Visible;
            }

            _pendingItems.Add("打印文档名策略未开启");
            return;
        }

        SetStatus(LogDot, OkBrush);
        LogStatusText.Text = "打印操作日志与文档名策略正常";
        LogDetailText.Text = "操作日志已通过试读。失败日志状态请查看设置中的诊断信息。" + adminText;
    }

    private void UpdateOverallStatus()
    {
        if (_pendingItems.Count == 0)
        {
            OverallStatusText.Text = "环境检查通过，可以开始使用。";
            return;
        }

        OverallStatusText.Text = $"还有 {_pendingItems.Count} 项需要处理，请按上方提示操作，或点击“一键配置并检查”。";
    }

    private void ApplyButtonStates()
    {
        OneClickButton.IsEnabled = !_busy;
        RecheckButton.IsEnabled = !_busy;
        CompleteButton.IsEnabled = !_busy;
        LaterButton.IsEnabled = !_busy;
        WpsRepairButton.IsEnabled = !_busy && _lastWpsInstalled;
        WpsLaunchButton.IsEnabled = !_busy && _lastWpsInstalled;
        WpsDownloadButton.IsEnabled = !_busy;
        ExcelDownloadButton.IsEnabled = !_busy;
        EnableLogButton.IsEnabled = !_busy && _logCanEnable;
        EnablePolicyButton.IsEnabled = !_busy;
        RestartAdminButton.IsEnabled = !_busy;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ApplyButtonStates();
    }

    private async void Recheck_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        try
        {
            await RefreshChecksAsync();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void RepairBridge_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        try
        {
            var result = _services.WpsBridge.ReinstallAddin();
            await RefreshChecksAsync();
            MessageBox.Show(
                this,
                result.Message + (result.Success ? "\r\n请重启 WPS；首次加载弹出“是否信任”时点“确定”，然后重新检测。" : string.Empty),
                "WPS 模板识别桥接",
                MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "安装/修复 WPS 桥接失败：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void LaunchWps_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        try
        {
            var path = _office?.WpsExecutablePath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path!) { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo("wps.exe") { UseShellExecute = true });
            }

            await Task.Delay(1500);
            await RefreshChecksAsync();
            OverallStatusText.Text = "已启动 WPS；请打开标签工作簿，首次如提示信任请点“确定”，然后点击“重新检测”。";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "启动 WPS 失败：" + ex.Message + "\r\n请手动打开 WPS 后重试。", "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void DownloadWps_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl("https://www.wps.cn/");
        OverallStatusText.Text = "已打开 WPS 下载页面；安装完成后请回到这里点击“重新检测”。";
    }

    private void DownloadOffice_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl("https://www.office.com/");
        OverallStatusText.Text = "已打开 Office 下载页面；安装完成后请回到这里点击“重新检测”。";
    }

    private void OpenPrinterSettings_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl("ms-settings:printers");
    }

    private async void EnableLog_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        try
        {
            var result = await _services.EventLogSource.TryEnableOperationalLogAsync(
                _services.Settings.EventLog, CancellationToken.None);
            MessageBox.Show(this, result.Message, result.Success ? "打印操作日志" : "无法启用打印操作日志",
                MessageBoxButton.OK, result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            if (result.Success)
            {
                await _services.Monitor.UpdateSettingsAsync(_services.Settings, CancellationToken.None);
                _services.Host.Wake();
            }

            await RefreshChecksAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "启用打印操作日志失败：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void EnablePolicy_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        var confirm = MessageBox.Show(
            this,
            "将设置本机策略：允许在打印事件日志中记录作业名称（ShowJobTitleInEventLogs=1）。\r\n" +
            "这能避免事件日志里的文档名变成“打印文档”，需要管理员权限。是否继续？",
            "开启打印文档名策略",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        SetBusy(true);
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(JobTitlePolicyKey);
            key.SetValue(JobTitlePolicyValue, 1, RegistryValueKind.DWord);
            MessageBox.Show(this, "已开启文档名策略。下一次打印事件的文档名将更完整。", "打印文档名策略",
                MessageBoxButton.OK, MessageBoxImage.Information);
            await RefreshChecksAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "开启文档名策略失败：" + ex.Message + "\r\n请以管理员身份重新启动后再试，或由管理员通过组策略设置。",
                "标签打印记数", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void RestartAdmin_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        var confirm = MessageBox.Show(
            this,
            "将以管理员身份重新启动“标签打印记数”。\r\n当前程序会退出，首次环境检查会重新出现，请继续完成剩余配置。\r\n是否继续？",
            "以管理员身份重新启动",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        var app = Application.Current as App;
        if (_services.TryRestartAsAdministrator(out var error))
        {
            // 新实例已在启动并等待单实例互斥量；关闭本窗口会结束当前模态对话框。
            // 把退出延后到当前点击事件处理完成之后，避免在关闭模态窗口的同一调用栈里重入 Application 生命周期。
            IsEnabled = false;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                app?.MarkExiting();
                Close();
                if (app is not null)
                {
                    app.ExitApplication();
                }
                else
                {
                    Application.Current?.Shutdown();
                }
            }), System.Windows.Threading.DispatcherPriority.Background);
        }
        else
        {
            MessageBox.Show(this, error, "标签打印记数", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OneClick_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        var failures = new List<string>();
        try
        {
            OverallStatusText.Text = "正在应用启动/缓存设置并检查环境…";
            var settings = _services.Settings.Clone();
            settings.AutoStart = AutoStartCheck.IsChecked == true;
            settings.AutoCleanCacheEnabled = AutoCleanCacheCheck.IsChecked == true;
            await _services.SaveSettingsAndRulesAsync(settings, null);
            if (!_services.Startup.TrySetEnabled(settings.AutoStart, out var startupMessage) && settings.AutoStart)
            {
                failures.Add(startupMessage);
            }

            if (_office?.WpsInstalled == true)
            {
                var install = _services.WpsBridge.ReinstallAddin();
                if (!install.Success)
                {
                    failures.Add("WPS 桥接加载项安装失败：" + install.Message);
                }
            }

            if (_isAdmin && _logCanEnable)
            {
                var enable = await _services.EventLogSource.TryEnableOperationalLogAsync(
                    _services.Settings.EventLog, CancellationToken.None);
                if (!enable.Success)
                {
                    failures.Add("打印操作日志启用失败：" + enable.Message);
                }
                else
                {
                    await _services.Monitor.UpdateSettingsAsync(_services.Settings, CancellationToken.None);
                    _services.Host.Wake();
                }
            }

            await RefreshChecksAsync();
            OverallStatusText.Text = failures.Count > 0
                ? "配置已保存，但部分步骤失败：" + string.Join("；", failures)
                : _pendingItems.Count > 0
                    ? "配置已应用；请按上方提示重启 WPS 或处理剩余 " + _pendingItems.Count + " 项，然后点击“完成并进入”。"
                    : "配置已应用，环境检查通过，可以点击“完成并进入”。";
        }
        catch (Exception ex)
        {
            _services.Logger.Error("一键配置运行环境失败", ex);
            OverallStatusText.Text = "一键配置失败：" + ex.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void Complete_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        if (_pendingItems.Count > 0)
        {
            var confirm = MessageBox.Show(
                this,
                "以下项目尚未就绪：\r\n" + string.Join("\r\n", _pendingItems.Select(item => "· " + item)) +
                "\r\n\r\n仍要完成并进入吗？之后可在“设置 → 高级 → 运行环境检查”重新检查。",
                "环境检查尚未全部通过",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }
        }

        SetBusy(true);
        try
        {
            var settings = _services.Settings.Clone();
            settings.AutoStart = AutoStartCheck.IsChecked == true;
            settings.AutoCleanCacheEnabled = AutoCleanCacheCheck.IsChecked == true;
            settings.FirstRunCompleted = true;
            await _services.SaveSettingsAndRulesAsync(settings, null);
            if (!_services.Startup.TrySetEnabled(settings.AutoStart, out var startupMessage) && settings.AutoStart)
            {
                MessageBox.Show(this, startupMessage, "开机自启设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            _services.Logger.Error("保存首次环境检查设置失败", ex);
            MessageBox.Show(this, "保存环境检查设置失败：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void Later_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        DialogResult = false;
        Close();
    }

    private static bool IsProcessRunning(string processName)
    {
        try
        {
            return Process.GetProcessesByName(processName).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private static void SetStatus(Ellipse dot, Brush brush)
    {
        dot.Fill = brush;
    }

    private static Brush CreateBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private static string FormatLocal(DateTime? utc)
    {
        if (!utc.HasValue)
        {
            return "—";
        }

        return DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss");
    }
}
