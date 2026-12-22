using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LabelPrintCounter.App.Services;
using LabelPrintCounter.App.ViewModels;
using LabelPrintCounter.Core.Export;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.App.Views;

public partial class HistoryView : UserControl, IRefreshableView
{
    private readonly AppServices _services;
    private readonly Dictionary<long, int> _originalJobIdCache = new();
    private readonly DispatcherTimer _searchDebounceTimer;
    private bool _activated;
    private bool _loading;
    private bool _suppressFilterEvents;
    private List<JobRow> _allRows = new();

    public HistoryView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        StatusCombo.ItemsSource = new[] { new StatusChoice { Label = "全部状态" } }
            .Concat(Enum.GetValues<JobLifecycleState>()
                .Select(state => new StatusChoice { Value = state, Label = DisplayText.State(state) }))
            .ToList();
        StatusCombo.SelectedIndex = 0;
        PrinterCombo.Items.Add("全部打印机");
        PrinterCombo.SelectedIndex = 0;
        CategoryCombo.Items.Add("全部品类");
        CategoryCombo.SelectedIndex = 0;
        EditButton.IsEnabled = false;
        AuditButton.IsEnabled = false;
        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _searchDebounceTimer.Tick += async (_, _) =>
        {
            _searchDebounceTimer.Stop();
            if (!_activated || _loading || _suppressFilterEvents)
            {
                return;
            }

            await LoadAsync();
        };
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

    /// <summary>供顶部“品名快搜”调用：重置筛选并按品名搜索全部相关任务（含进行中）。</summary>
    public async Task ApplyQuickSearchAsync(string keyword)
    {
        for (var i = 0; i < 20 && _loading; i++)
        {
            await Task.Delay(50);
        }

        _suppressFilterEvents = true;
        try
        {
            SearchBox.Text = keyword;
            PrinterCombo.SelectedIndex = 0;
            CategoryCombo.SelectedIndex = 0;
            StatusCombo.SelectedIndex = 0;
            FromDate.SelectedDate = null;
            ToDate.SelectedDate = null;
            NeedsReviewCheck.IsChecked = false;
            IncludeActiveCheck.IsChecked = true;
        }
        finally
        {
            _suppressFilterEvents = false;
        }

        _activated = true;
        _searchDebounceTimer.Stop();
        await LoadAsync();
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
            await RefreshFilterOptionsAsync();
            // 50k 张/天时历史行数增长很快：一次加载 5000 行会阻塞 UI 线程并拖慢筛选。
            // 列表只用于查看/定位，统计总数由“统计分析”页负责；这里收窄到最近 2000 行并提示用筛选缩小范围。
            const int historyLoadLimit = 2000;
            if (!TryBuildQuery(historyLoadLimit, out var query, out var error))
            {
                FooterStatusText.Text = error;
                return;
            }

            var rows = await Task.Run(async () =>
            {
                var jobs = await _services.Jobs.QueryAsync(query, CancellationToken.None);
                var originals = await ResolveOriginalJobIdsAsync(jobs);
                return jobs
                    .Select(job => new JobRow(job, originals.TryGetValue(job.Id, out var originalJobId) ? originalJobId : null))
                    .ToList();
            });
            _allRows = rows;
            HistoryPager.Configure(rows.Count, resetPage: true);
            RenderPage();
            var quantitySum = rows.Sum(row => (long)row.RegisteredQuantity);
            FooterCountText.Text = $"当前列表登记数量合计 {quantitySum:N0}" +
                                   (rows.Count >= historyLoadLimit ? $"（已达到 {historyLoadLimit} 条显示上限，请缩小筛选范围）" : string.Empty);
            FooterStatusText.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
            UpdateSelectionButtons();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _services.Logger.Error("加载历史记录失败", ex);
            FooterStatusText.Text = "加载失败：" + ex.Message;
        }
        finally
        {
            _loading = false;
        }
    }

    private void RenderPage()
    {
        HistoryGrid.ItemsSource = HistoryPager.Slice(_allRows);
        UpdateSelectionButtons();
    }

    private void HistoryPager_PageChanged(object? sender, EventArgs e)
    {
        RenderPage();
    }

    private async Task RefreshFilterOptionsAsync()
    {
        IReadOnlyList<string> printerNames;
        IReadOnlyList<string> categories;
        try
        {
            printerNames = await Task.Run(() => _services.Jobs.GetPrinterNamesAsync(CancellationToken.None));
            categories = (await Task.Run(() => _services.Jobs.GetCategoriesAsync(CancellationToken.None)))
                .Concat(_services.Monitor.GetRulesSnapshot().Select(rule => rule.Category))
                .Append(DisplayText.DefaultCategory)
                .Where(category => !string.IsNullOrWhiteSpace(category))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(category => category, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            _services.Logger.Error("加载筛选选项失败", ex);
            return;
        }

        UpdateComboItems(PrinterCombo, "全部打印机", printerNames);
        UpdateComboItems(CategoryCombo, "全部品类", categories);
    }

    private void UpdateComboItems(ComboBox combo, string allLabel, IReadOnlyList<string> values)
    {
        var desired = new List<string> { allLabel };
        desired.AddRange(values);
        var existing = combo.Items.Cast<object>().Select(item => item?.ToString() ?? string.Empty).ToList();
        if (existing.SequenceEqual(desired, StringComparer.Ordinal))
        {
            return;
        }

        var current = combo.SelectedIndex > 0 ? combo.SelectedItem as string : null;
        _suppressFilterEvents = true;
        try
        {
            combo.Items.Clear();
            foreach (var item in desired)
            {
                combo.Items.Add(item);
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

            combo.SelectedIndex = selectedIndex;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private bool TryBuildQuery(int limit, out JobQuery query, out string error)
    {
        error = string.Empty;
        query = new JobQuery
        {
            Limit = limit,
            Search = string.IsNullOrWhiteSpace(SearchBox.Text) ? null : SearchBox.Text.Trim(),
            PrinterName = PrinterCombo.SelectedIndex > 0 ? PrinterCombo.SelectedItem as string : null,
            Category = CategoryCombo.SelectedIndex > 0 ? CategoryCombo.SelectedItem as string : null,
            Status = (StatusCombo.SelectedItem as StatusChoice)?.Value,
            IncludeActive = IncludeActiveCheck.IsChecked == true,
            OnlyNeedsReview = NeedsReviewCheck.IsChecked == true,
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

    private async Task<IReadOnlyDictionary<long, int>> ResolveOriginalJobIdsAsync(IReadOnlyList<PrintJobRecord> jobs)
    {
        var result = new Dictionary<long, int>();
        var missing = jobs
            .Where(job => job.IsReprint && job.ReprintOfJobId.HasValue)
            .Select(job => job.ReprintOfJobId!.Value)
            .Distinct()
            .Where(id => !_originalJobIdCache.ContainsKey(id))
            .ToList();
        foreach (var id in missing)
        {
            var original = await _services.Jobs.GetByIdAsync(id, CancellationToken.None);
            _originalJobIdCache[id] = original?.JobId ?? 0;
        }

        foreach (var job in jobs.Where(job => job.IsReprint && job.ReprintOfJobId.HasValue))
        {
            if (_originalJobIdCache.TryGetValue(job.ReprintOfJobId!.Value, out var originalJobId) && originalJobId > 0)
            {
                result[job.Id] = originalJobId;
            }
        }

        return result;
    }

    private void UpdateSelectionButtons()
    {
        var hasSelection = HistoryGrid.SelectedItem is JobRow;
        EditButton.IsEnabled = hasSelection;
        AuditButton.IsEnabled = hasSelection;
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
            _searchDebounceTimer.Stop();
            await LoadAsync();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_activated || _loading || _suppressFilterEvents)
        {
            return;
        }

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private async void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        _suppressFilterEvents = true;
        try
        {
            SearchBox.Text = string.Empty;
            PrinterCombo.SelectedIndex = 0;
            CategoryCombo.SelectedIndex = 0;
            StatusCombo.SelectedIndex = 0;
            FromDate.SelectedDate = null;
            ToDate.SelectedDate = null;
            NeedsReviewCheck.IsChecked = false;
            IncludeActiveCheck.IsChecked = false;
        }
        finally
        {
            _suppressFilterEvents = false;
        }

        await LoadAsync();
    }

    private void HistoryGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSelectionButtons();
    }

    private async void HistoryGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            FindAncestor<DataGridRow>(source) is not null &&
            HistoryGrid.SelectedItem is JobRow)
        {
            await EditSelectedAsync();
        }
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        await EditSelectedAsync();
    }

    private async Task EditSelectedAsync()
    {
        if (HistoryGrid.SelectedItem is not JobRow row)
        {
            return;
        }

        if (!row.Record.IsTerminal)
        {
            ViewMessage.Show(
                Window.GetWindow(this),
                "该任务仍在进行中，品类与登记数量由监控自动维护。\n请等待任务结束后再进行人工修正。",
                "标签打印记数",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var current = await _services.Jobs.GetByIdAsync(row.Id, CancellationToken.None);
        if (current is null)
        {
            ViewMessage.Show(Window.GetWindow(this), "找不到该任务记录，请刷新后重试。", "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            await LoadAsync();
            return;
        }

        if (!current.IsTerminal)
        {
            ViewMessage.Show(Window.GetWindow(this), "该任务仍在进行中，请任务结束后再修正。", "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Information);
            await LoadAsync();
            return;
        }

        var dialog = new JobEditWindow(current, _services) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await LoadAsync();
            FooterStatusText.Text = "手工修正已保存，并已记录修改人与修改时间。";
        }
    }

    private void Audit_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryGrid.SelectedItem is not JobRow row)
        {
            return;
        }

        new AuditWindow(row.Record, _services) { Owner = Window.GetWindow(this) }.ShowDialog();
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
            var jobs = await Task.Run(() => _services.Jobs.QueryAsync(query, CancellationToken.None));
            if (jobs.Count == 0)
            {
                ViewMessage.Show(Window.GetWindow(this), "当前筛选条件下没有可导出的记录。", "标签打印记数",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var selectedFields = ExportOptionsWindow.Show(
                Window.GetWindow(this),
                asXlsx ? "导出历史记录（Excel）" : "导出历史记录（CSV）",
                "勾选要导出的列。默认只导出“标签名称 + 登记数量”；JobId、打印机、用户等可按需添加。",
                ExportFieldCatalog.JobOptions,
                ExportFieldCatalog.JobPresets,
                _services.Settings.ExportJobFields);
            if (selectedFields is null)
            {
                return;
            }

            await SaveExportSelectionAsync(settings => settings.ExportJobFields = selectedFields.ToList());

            var extension = asXlsx ? "xlsx" : "csv";
            var filePath = FileDialogHelper.Save(
                Window.GetWindow(this),
                _services.Settings.ExportDirectory,
                FileDialogHelper.TimestampedName("打印登记", extension),
                extension,
                asXlsx ? "Excel 工作簿 (*.xlsx)|*.xlsx" : "CSV 文件 (*.csv)|*.csv");
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            if (asXlsx)
            {
                await Task.Run(() => _services.Exporter.ExportJobsXlsx(filePath, jobs, selectedFields));
            }
            else
            {
                await Task.Run(() => _services.Exporter.ExportJobsCsv(filePath, jobs, selectedFields));
            }

            FooterStatusText.Text = $"已导出 {jobs.Count} 条：{System.IO.Path.GetFileName(filePath)}";
            ViewMessage.Show(Window.GetWindow(this), $"已导出 {jobs.Count} 条记录。\n{filePath}", "导出成功",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("导出历史记录失败", ex);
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

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
            {
                return match;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return null;
    }
}
