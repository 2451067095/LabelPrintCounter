using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LabelPrintCounter.App.Services;
using LabelPrintCounter.App.Views;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.App;

public partial class MainWindow : Window
{
    private readonly AppServices _services;
    private readonly DispatcherTimer _headerTimer;
    private readonly DispatcherTimer _snackbarTimer;
    private readonly Dictionary<string, FrameworkElement> _views;
    private readonly Dictionary<string, RadioButton> _navButtons;
    private IRefreshableView? _activeView;
    private string _activeKey = "live";
    private bool _ready;
    private bool _refreshing;
    private bool _suppressNav;

    private static readonly Brush GreenDot = CreateBrush(0x22, 0xC5, 0x5E);
    private static readonly Brush AmberDot = CreateBrush(0xF5, 0x9E, 0x0B);
    private static readonly Brush RedDot = CreateBrush(0xDC, 0x26, 0x26);
    private static readonly Brush GrayDot = CreateBrush(0x94, 0xA3, 0xB8);

    public MainWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();

        // 适配 100%/125%/150% 等 DPI 缩放：初始尺寸不超过当前工作区，避免标题栏或底部被挤出屏幕。
        var workArea = SystemParameters.WorkArea;
        var targetWidth = Math.Min(Width, workArea.Width);
        var targetHeight = Math.Min(Height, workArea.Height);
        MinWidth = Math.Min(MinWidth, targetWidth);
        MinHeight = Math.Min(MinHeight, targetHeight);
        Width = targetWidth;
        Height = targetHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = workArea.Left + Math.Max(0, (workArea.Width - Width) / 2);
        Top = workArea.Top + Math.Max(0, (workArea.Height - Height) / 2);

        _views = new Dictionary<string, FrameworkElement>
        {
            ["live"] = new LiveJobsView(services),
            ["history"] = new HistoryView(services),
            ["events"] = new EventsView(services),
            ["stats"] = new StatisticsView(services),
            ["settings"] = new SettingsView(services),
        };
        _navButtons = new Dictionary<string, RadioButton>
        {
            ["live"] = NavLive,
            ["history"] = NavHistory,
            ["events"] = NavEvents,
            ["stats"] = NavStats,
            ["settings"] = NavSettings,
        };

        _snackbarTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _snackbarTimer.Tick += (_, _) =>
        {
            _snackbarTimer.Stop();
            Snackbar.Visibility = Visibility.Collapsed;
        };
        _headerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _headerTimer.Tick += HeaderTimer_Tick;
        _headerTimer.Start();

        _ready = true;
        _ = NavigateAsync("live");
        UpdateHeader();
    }

    public void OnMonitoringStateChanged()
    {
        UpdateHeader();
        if (!_services.Host.IsPaused)
        {
            _services.Host.Wake();
        }
    }

    public void ShowNotification(NotificationMessage message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => ShowNotification(message)));
            return;
        }

        SnackbarText.Text = $"{message.Title}：{message.Message}";
        Snackbar.Background = message.Severity switch
        {
            NotificationSeverity.Error => CreateBrush(0x7F, 0x1D, 0x1D),
            NotificationSeverity.Warning => CreateBrush(0x7C, 0x2D, 0x12),
            _ => CreateBrush(0x1B, 0x2C, 0x48),
        };
        Snackbar.Visibility = Visibility.Visible;
        _snackbarTimer.Stop();
        _snackbarTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _headerTimer.Stop();
        _snackbarTimer.Stop();
        base.OnClosed(e);
    }

    private async void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressNav)
        {
            return;
        }

        if (sender is RadioButton { Tag: string key })
        {
            await NavigateAsync(key);
        }
    }

    private async Task NavigateAsync(string key)
    {
        if (!_views.TryGetValue(key, out var view))
        {
            return;
        }

        _activeKey = key;
        _activeView = view as IRefreshableView;
        ContentHost.Content = view;
        if (_activeView is not null)
        {
            await _activeView.ActivateAsync();
        }

        UpdateHeader();
    }

    /// <summary>以编程方式切换导航（不重复触发 Nav_Checked）。</summary>
    private async Task NavigateToAsync(string key)
    {
        if (_navButtons.TryGetValue(key, out var button) && button.IsChecked != true)
        {
            _suppressNav = true;
            try
            {
                button.IsChecked = true;
            }
            finally
            {
                _suppressNav = false;
            }
        }

        await NavigateAsync(key);
    }

    private async void HeaderTimer_Tick(object? sender, EventArgs e)
    {
        // 窗口隐藏到托盘时不刷实时任务界面，避免 5 万张/天打印时后台无谓地每 2 秒查库、占用 UI 线程。
        if (!IsVisible)
        {
            return;
        }

        UpdateHeader();
        if (_activeKey != "live" || _activeView is null || _refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            await _activeView.RefreshAsync();
        }
        catch (Exception ex)
        {
            _services.Logger.Error("刷新实时任务界面失败", ex);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void UpdateHeader()
    {
        var host = _services.Host;
        var health = _services.Monitor.GetHealthSnapshot();
        if (host.IsPaused)
        {
            StatusText.Text = "监控已暂停";
            StatusDot.Fill = AmberDot;
        }
        else if (!health.IsInitialized)
        {
            StatusText.Text = "正在初始化";
            StatusDot.Fill = GrayDot;
        }
        else
        {
            StatusText.Text = "监控运行中";
            StatusDot.Fill = health.Issues.Any(i => i.Severity == MonitorIssueSeverity.Error)
                ? RedDot
                : health.Issues.Any(i => i.Severity == MonitorIssueSeverity.Warning)
                    ? AmberDot
                    : GreenDot;
        }

        PauseButton.Content = host.IsPaused ? "继续监控" : "暂停监控";

        if (health.Issues.Count > 0)
        {
            var ordered = health.Issues.OrderByDescending(i => i.Severity).ToList();
            var top = ordered[0];
            var suffix = ordered.Count > 1 ? $"（另有 {ordered.Count - 1} 项，详见设置页）" : string.Empty;
            BannerText.Text = $"{top.Title}：{top.Detail}{suffix}";
            switch (top.Severity)
            {
                case MonitorIssueSeverity.Error:
                    IssueBanner.Background = CreateBrush(0xFE, 0xE2, 0xE2);
                    IssueBanner.BorderBrush = CreateBrush(0xFC, 0xA5, 0xA5);
                    BannerText.Foreground = CreateBrush(0x99, 0x1B, 0x1B);
                    break;
                case MonitorIssueSeverity.Warning:
                    IssueBanner.Background = CreateBrush(0xFF, 0xF7, 0xE6);
                    IssueBanner.BorderBrush = CreateBrush(0xF4, 0xD3, 0x9B);
                    BannerText.Foreground = CreateBrush(0x8A, 0x5A, 0x12);
                    break;
                default:
                    IssueBanner.Background = CreateBrush(0xEF, 0xF6, 0xFF);
                    IssueBanner.BorderBrush = CreateBrush(0xBF, 0xDB, 0xFE);
                    BannerText.Foreground = CreateBrush(0x1D, 0x4E, 0xD8);
                    break;
            }

            IssueBanner.Visibility = Visibility.Visible;
        }
        else
        {
            IssueBanner.Visibility = Visibility.Collapsed;
        }
    }

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        _services.Host.SetPaused(!_services.Host.IsPaused);
        UpdateHeader();
        if (!_services.Host.IsPaused && _activeView is not null)
        {
            await _activeView.RefreshAsync();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _services.Host.Wake();
        if (_activeView is not null)
        {
            await _activeView.RefreshAsync();
        }

        UpdateHeader();
    }

    private async void BannerSettings_Click(object sender, RoutedEventArgs e)
    {
        if (NavSettings.IsChecked == true)
        {
            await NavigateAsync("settings");
        }
        else
        {
            NavSettings.IsChecked = true;
        }
    }

    private async void QuickSearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            await RunQuickSearchAsync();
        }
    }

    private async void QuickSearch_Click(object sender, RoutedEventArgs e)
    {
        await RunQuickSearchAsync();
    }

    private async Task RunQuickSearchAsync()
    {
        var keyword = QuickSearchBox.Text.Trim();
        if (keyword.Length == 0)
        {
            QuickSearchBox.Focus();
            return;
        }

        await NavigateToAsync("history");
        if (_views["history"] is HistoryView history)
        {
            await history.ApplyQuickSearchAsync(keyword);
        }

        UpdateHeader();
    }

    /// <summary>从统计页“标签/文档汇总”双击进入历史记录，并按该标签/文档名查询单次任务。</summary>
    public async Task ShowLabelDetailsAsync(string labelName)
    {
        if (string.IsNullOrWhiteSpace(labelName))
        {
            return;
        }

        await NavigateToAsync("history");
        if (_views["history"] is HistoryView history)
        {
            await history.ApplyQuickSearchAsync(labelName.Trim());
        }

        UpdateHeader();
    }

    private bool _closePromptOpen;

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        var app = (App)Application.Current;
        if (app.IsExiting)
        {
            return;
        }

        // 首次关闭时询问一次：继续托盘监控还是退出程序；选择会记住，之后可在设置页修改。
        // 即使旧配置里“关闭窗口时最小化到托盘”为未勾选，也先询问一次，避免用户以为还在监控。
        if (!_services.Settings.CloseActionChosen)
        {
            e.Cancel = true;
            if (_closePromptOpen)
            {
                return;
            }

            _closePromptOpen = true;
            try
            {
                var choice = MessageBox.Show(
                    this,
                    "关闭窗口后是否继续在托盘中监控？\r\n\r\n" +
                    "是(Y)：最小化到托盘，继续监控并记录打印任务\r\n" +
                    "否(N)：退出程序，不再监控\r\n" +
                    "取消：返回窗口\r\n\r\n" +
                    "此选择会记住，之后可在“设置 → 监控与启动”中修改。",
                    "关闭标签打印记数",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question,
                    MessageBoxResult.Yes);
                if (choice == MessageBoxResult.Cancel)
                {
                    return;
                }

                _services.Settings.MinimizeToTrayOnClose = choice == MessageBoxResult.Yes;
                _services.Settings.CloseActionChosen = true;
                try
                {
                    await _services.SettingsService.SaveAsync(_services.Settings, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _services.Logger.Error("保存关闭行为设置失败", ex);
                }

                if (choice == MessageBoxResult.Yes)
                {
                    Hide();
                    app.NotifyMinimizedToTray();
                }
                else
                {
                    app.MarkExiting();
                    _ = Dispatcher.BeginInvoke(new Action(app.ExitApplication), DispatcherPriority.Background);
                }
            }
            finally
            {
                _closePromptOpen = false;
            }

            return;
        }

        if (_services.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            ((App)Application.Current).NotifyMinimizedToTray();
            return;
        }

        // 旧配置可能已勾选“关闭即退出”（CloseActionChosen=true 且 MinimizeToTrayOnClose=false）。
        // 关闭前再确认一次，避免监控软件被无意关掉后漏记打印任务。
        e.Cancel = true;
        if (_closePromptOpen)
        {
            return;
        }

        _closePromptOpen = true;
        try
        {
            var exitChoice = MessageBox.Show(
                this,
                "当前设置为“关闭窗口即退出”，退出后将停止监控，期间打印的标签不会被记录。\r\n\r\n" +
                "是(Y)：改为最小化到托盘，继续监控并记录打印任务\r\n" +
                "否(N)：退出程序，不再监控\r\n" +
                "取消：返回窗口\r\n\r\n" +
                "之后可在“设置 → 监控与启动”中修改此行为。",
                "关闭标签打印记数",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning,
                MessageBoxResult.Yes);
            if (exitChoice == MessageBoxResult.Cancel)
            {
                return;
            }

            if (exitChoice == MessageBoxResult.Yes)
            {
                _services.Settings.MinimizeToTrayOnClose = true;
                _services.Settings.CloseActionChosen = true;
                try
                {
                    await _services.SettingsService.SaveAsync(_services.Settings, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _services.Logger.Error("保存关闭行为设置失败", ex);
                }

                Hide();
                app.NotifyMinimizedToTray();
                return;
            }

            e.Cancel = false;
            app.MarkExiting();
            _ = Dispatcher.BeginInvoke(new Action(app.ExitApplication), DispatcherPriority.Background);
        }
        finally
        {
            _closePromptOpen = false;
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _services.Settings.MinimizeToTrayOnMinimize)
        {
            Hide();
        }
    }

    private static Brush CreateBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static string LocalTime(DateTime? utc)
    {
        if (!utc.HasValue)
        {
            return "—";
        }

        return DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss");
    }
}
