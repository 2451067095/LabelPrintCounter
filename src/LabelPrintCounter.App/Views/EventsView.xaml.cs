using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LabelPrintCounter.App.Services;
using LabelPrintCounter.App.ViewModels;
using LabelPrintCounter.Core.Export;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.App.Views;

public partial class EventsView : UserControl, IRefreshableView
{
    private readonly AppServices _services;
    private bool _activated;
    private bool _loading;
    private List<EventRow> _allRows = new();
    private bool _suppressFilterEvents;

    public EventsView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        EventTypeCombo.ItemsSource = new[] { new EventTypeChoice { Label = "全部事件类型" } }
            .Concat(Enum.GetValues<PrintEventType>().Select(type => new EventTypeChoice
            {
                Value = type,
                Label = DisplayText.EventType(type),
            }))
            .ToList();
        EventTypeCombo.SelectedIndex = 0;
        PrinterCombo.Items.Add("全部打印机");
        PrinterCombo.SelectedIndex = 0;
    }

    public async Task ActivateAsync()
    {
        _activated = true;
        await LoadAsync();
    }

    public Task RefreshAsync()
    {
        return _activated ? LoadAsync() : Task.CompletedTask;
    }

    private async Task LoadAsync()
    {
        if (_loading)
        {
            return;
        }

        _loading = true;
        try
        {
            await RefreshPrinterFilterAsync();
            if (!TryBuildQuery(5000, out var query, out var error))
            {
                FooterStatusText.Text = error;
                return;
            }

            var events = await Task.Run(() => _services.Events.QueryAsync(query, CancellationToken.None));
            var rows = events.Select(evt => new EventRow(evt)).ToList();
            _allRows = rows;
            EventsPager.Configure(rows.Count, resetPage: true);
            RenderPage();
            var anomalyCount = rows.Count(row => row.IsAnomaly);
            FooterCountText.Text = $"异常 {anomalyCount} 条" +
                                   (rows.Count >= 5000 ? "，已达到 5000 条显示上限" : string.Empty);
            FooterStatusText.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _services.Logger.Error("加载异常记录失败", ex);
            FooterStatusText.Text = "加载失败：" + ex.Message;
        }
        finally
        {
            _loading = false;
        }
    }

    private void RenderPage()
    {
        EventsGrid.ItemsSource = EventsPager.Slice(_allRows);
    }

    private void EventsPager_PageChanged(object? sender, EventArgs e)
    {
        RenderPage();
    }

    private async Task RefreshPrinterFilterAsync()
    {
        IReadOnlyList<string> printerNames;
        try
        {
            printerNames = await Task.Run(() => _services.Jobs.GetPrinterNamesAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            _services.Logger.Error("加载打印机筛选项失败", ex);
            return;
        }

        var desired = new List<string> { "全部打印机" };
        desired.AddRange(printerNames);
        var existing = PrinterCombo.Items.Cast<object>().Select(item => item?.ToString() ?? string.Empty).ToList();
        if (existing.SequenceEqual(desired, StringComparer.Ordinal))
        {
            return;
        }

        var current = PrinterCombo.SelectedIndex > 0 ? PrinterCombo.SelectedItem as string : null;
        _suppressFilterEvents = true;
        try
        {
            PrinterCombo.Items.Clear();
            foreach (var item in desired)
            {
                PrinterCombo.Items.Add(item);
            }

            var selectedIndex = 0;
            if (!string.IsNullOrWhiteSpace(current))
            {
                var found = desired.FindIndex(1, value => string.Equals(value, current, StringComparison.OrdinalIgnoreCase));
                if (found > 0)
                {
                    selectedIndex = found;
                }
            }

            PrinterCombo.SelectedIndex = selectedIndex;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private bool TryBuildQuery(int limit, out EventQuery query, out string error)
    {
        error = string.Empty;
        query = new EventQuery
        {
            Limit = limit,
            Search = string.IsNullOrWhiteSpace(SearchBox.Text) ? null : SearchBox.Text.Trim(),
            PrinterName = PrinterCombo.SelectedIndex > 0 ? PrinterCombo.SelectedItem as string : null,
            EventType = (EventTypeCombo.SelectedItem as EventTypeChoice)?.Value,
            OnlyAnomalies = OnlyAnomaliesCheck.IsChecked == true,
        };

        if (FromDate.SelectedDate.HasValue && ToDate.SelectedDate.HasValue &&
            FromDate.SelectedDate.Value.Date > ToDate.SelectedDate.Value.Date)
        {
            error = "开始日期不能晚于结束日期。";
            return false;
        }

        if (FromDate.SelectedDate.HasValue)
        {
            query.FromUtc = LocalDateStartToUtc(FromDate.SelectedDate.Value);
        }

        if (ToDate.SelectedDate.HasValue)
        {
            query.ToUtc = LocalDateStartToUtc(ToDate.SelectedDate.Value.AddDays(1));
        }

        return true;
    }

    private static DateTime LocalDateStartToUtc(DateTime localDate)
    {
        var unspecified = DateTime.SpecifyKind(localDate.Date, DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(unspecified, TimeZoneInfo.Local);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await LoadAsync();
    }

    private async void Query_Click(object sender, RoutedEventArgs e)
    {
        await LoadAsync();
    }

    private async void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_activated || _loading || _suppressFilterEvents)
        {
            return;
        }

        await LoadAsync();
    }

    private async void Filter_CheckChanged(object sender, RoutedEventArgs e)
    {
        if (!_activated || _loading || _suppressFilterEvents)
        {
            return;
        }

        await LoadAsync();
    }

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await LoadAsync();
        }
    }

    private async void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        _suppressFilterEvents = true;
        try
        {
            SearchBox.Text = string.Empty;
            PrinterCombo.SelectedIndex = 0;
            EventTypeCombo.SelectedIndex = 0;
            FromDate.SelectedDate = null;
            ToDate.SelectedDate = null;
            OnlyAnomaliesCheck.IsChecked = true;
        }
        finally
        {
            _suppressFilterEvents = false;
        }

        await LoadAsync();
    }

    private async void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        await ExportAsync(asXlsx: false);
    }

    private async void ExportXlsx_Click(object sender, RoutedEventArgs e)
    {
        await ExportAsync(asXlsx: true);
    }

    private async Task ExportAsync(bool asXlsx)
    {
        if (!TryBuildQuery(100_000, out var query, out var error))
        {
            ViewMessage.Show(Window.GetWindow(this), error, "标签打印记数", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var events = await Task.Run(() => _services.Events.QueryAsync(query, CancellationToken.None));
            if (events.Count == 0)
            {
                ViewMessage.Show(Window.GetWindow(this), "当前筛选条件下没有可导出的事件。", "标签打印记数",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var selectedFields = ExportOptionsWindow.Show(
                Window.GetWindow(this),
                asXlsx ? "导出异常记录（Excel）" : "导出异常记录（CSV）",
                "勾选要导出的列。默认保留事件时间、文档、类型、错误描述与页数；打印机、JobId 等可按需添加。",
                ExportFieldCatalog.EventOptions,
                ExportFieldCatalog.EventPresets,
                _services.Settings.ExportEventFields);
            if (selectedFields is null)
            {
                return;
            }

            await SaveExportSelectionAsync(settings => settings.ExportEventFields = selectedFields.ToList());

            var extension = asXlsx ? "xlsx" : "csv";
            var filePath = FileDialogHelper.Save(
                Window.GetWindow(this),
                _services.Settings.ExportDirectory,
                FileDialogHelper.TimestampedName("打印异常事件", extension),
                extension,
                asXlsx ? "Excel 工作簿 (*.xlsx)|*.xlsx" : "CSV 文件 (*.csv)|*.csv");
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            if (asXlsx)
            {
                _services.Exporter.ExportEventsXlsx(filePath, events, selectedFields);
            }
            else
            {
                _services.Exporter.ExportEventsCsv(filePath, events, selectedFields);
            }

            FooterStatusText.Text = $"已导出 {events.Count} 条：{System.IO.Path.GetFileName(filePath)}";
            ViewMessage.Show(Window.GetWindow(this), $"已导出 {events.Count} 条事件。\n{filePath}", "导出成功",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("导出异常记录失败", ex);
            ViewMessage.Show(Window.GetWindow(this), "导出失败：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task SaveExportSelectionAsync(Action<AppSettings> apply)
    {
        try
        {
            await _services.SaveExportPreferencesAsync(apply, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("保存导出字段选择失败", ex);
        }
    }
}
