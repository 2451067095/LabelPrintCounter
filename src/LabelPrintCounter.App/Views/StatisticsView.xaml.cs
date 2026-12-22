using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LabelPrintCounter.App.Services;
using LabelPrintCounter.Core.Export;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.App.Views;

public partial class StatisticsView : UserControl, IRefreshableView
{
    private readonly AppServices _services;
    private readonly DispatcherTimer _filterDebounceTimer;
    private bool _activated;
    private bool _loading;
    private bool _hasLoaded;
    private bool _suppressPrinterFilterEvents;
    private bool _printerOptionsBuilt;
    private bool _printerFilterExpanded;
    private List<string>? _installedPrinterCache;
    private DateTime _installedPrinterCacheAtUtc;
    private bool _installedPrintersKnown;
    private string _printerOptionsSignature = string.Empty;
    private bool _filterDirty;
    private IReadOnlyList<string> _printerNames = Array.Empty<string>();
    private JobStatisticsSummary _todaySummary = new();
    private JobStatisticsSummary _rangeSummary = new();
    private IReadOnlyList<CategoryStat> _categories = Array.Empty<CategoryStat>();
    private IReadOnlyList<PrinterStat> _printers = Array.Empty<PrinterStat>();
    private IReadOnlyList<LabelStat> _labels = Array.Empty<LabelStat>();
    private List<LabelStatRow> _labelRows = new();
    private DateTime _rangeFromLocal;
    private DateTime _rangeEndLocalExclusive;
    private string _rangeLabel = string.Empty;
    private string _rangeLabelShort = string.Empty;
    private string _printerFilterLabel = "全部打印机";

    public StatisticsView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        var today = DateTime.Today;
        FromDate.SelectedDate = today.AddDays(-29);
        ToDate.SelectedDate = today;
        FromDate.SelectedDateChanged += (_, _) => OnDateRangeChanged();
        ToDate.SelectedDateChanged += (_, _) => OnDateRangeChanged();
        UpdateRangeVisuals();
        _filterDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _filterDebounceTimer.Tick += async (_, _) =>
        {
            _filterDebounceTimer.Stop();
            if (!_activated)
            {
                return;
            }

            if (_loading)
            {
                _filterDirty = true;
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

    private async Task LoadAsync()
    {
        if (_loading)
        {
            return;
        }

        _loading = true;
        _hasLoaded = false;
        try
        {
            var today = DateTime.Today;
            var todayFromUtc = LocalMidnightToUtc(today);
            var todayToUtc = LocalMidnightToUtc(today.AddDays(1));
            var from = FromDate.SelectedDate?.Date ?? new DateTime(2000, 1, 1);
            var to = ToDate.SelectedDate?.Date ?? today;
            if (from > to)
            {
                FooterStatusText.Text = "开始日期不能晚于结束日期。";
                return;
            }

            var rangeFromUtc = LocalMidnightToUtc(from);
            var rangeEndUtc = LocalMidnightToUtc(to.AddDays(1));

            await EnsurePrinterOptionsAsync();
            var selectedPrinters = GetSelectedPrinterNamesOrNull();
            var groupByTemplate = GroupByCombo.SelectedIndex == 1;
            var printerFilterLabel = selectedPrinters is null
                ? "全部打印机"
                : string.Join("、", selectedPrinters);

            var (todaySummary, rangeSummary, categories, printers, labels, labelRows) = await Task.Run(async () =>
            {
                var todaySummary = await _services.Jobs.GetSummaryAsync(
                    todayFromUtc, todayToUtc, CancellationToken.None, selectedPrinters);
                var rangeSummary = await _services.Jobs.GetSummaryAsync(
                    rangeFromUtc, rangeEndUtc, CancellationToken.None, selectedPrinters);
                var categories = await _services.Jobs.GetCategoryStatsAsync(
                    rangeFromUtc, rangeEndUtc, CancellationToken.None, selectedPrinters);
                var printers = await _services.Jobs.GetPrinterStatsAsync(
                    rangeFromUtc, rangeEndUtc, CancellationToken.None, selectedPrinters);
                var labels = await _services.Jobs.GetLabelStatsAsync(
                    rangeFromUtc, rangeEndUtc, CancellationToken.None, groupByTemplate, selectedPrinters);
                return (todaySummary, rangeSummary, categories, printers, labels, labels.Select(LabelStatRow.From).ToList());
            });

            _todaySummary = todaySummary;
            _rangeSummary = rangeSummary;
            _categories = categories;
            _printers = printers;
            _labels = labels;
            _printerFilterLabel = printerFilterLabel;
            _rangeFromLocal = from;
            _rangeEndLocalExclusive = to.AddDays(1);
            _rangeLabelShort = $"{from:yyyy-MM-dd} 至 {to:yyyy-MM-dd}";
            _rangeLabel = from == new DateTime(2000, 1, 1) && to == today
                ? "范围：全部时间"
                : $"范围：{_rangeLabelShort}";

            TodayQtyText.Text = todaySummary.RegisteredQuantity.ToString("N0");
            TodayJobCountText.Text = todaySummary.JobCount.ToString("N0");
            TodayCompletedText.Text = todaySummary.CompletedLikeCount.ToString("N0");
            TodayAbnormalText.Text = todaySummary.AbnormalCount.ToString("N0");
            RangeQtyText.Text = rangeSummary.RegisteredQuantity.ToString("N0");
            RangeJobCountText.Text = rangeSummary.JobCount.ToString("N0");
            RangeCompletedText.Text = rangeSummary.CompletedLikeCount.ToString("N0");
            RangeAbnormalText.Text = rangeSummary.AbnormalCount.ToString("N0");
            RangeNeedsReviewText.Text = rangeSummary.NeedsReviewCount.ToString("N0");
            _labelRows = labelRows;
            LabelPager.Configure(_labelRows.Count, resetPage: true);
            RenderLabelPage();
            CategoryPager.Configure(categories.Count, resetPage: true);
            RenderCategoryPage();
            PrinterPager.Configure(printers.Count, resetPage: true);
            RenderPrinterPage();
            LabelEmptyText.Visibility = labels.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CategoryEmptyText.Visibility = categories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            PrinterEmptyText.Visibility = printers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdatePrinterFilterHeader(selectedPrinters);
            RangeLabel.Text = _rangeLabel;
            FooterStatusText.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
            _hasLoaded = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _services.Logger.Error("加载统计失败", ex);
            FooterStatusText.Text = "加载失败：" + ex.Message;
        }
        finally
        {
            _loading = false;
            if (_filterDirty)
            {
                _filterDirty = false;
                StartFilterDebounce();
            }
        }
    }

    private void RenderLabelPage()
    {
        LabelGrid.ItemsSource = LabelPager.Slice(_labelRows);
    }

    private void RenderCategoryPage()
    {
        CategoryGrid.ItemsSource = CategoryPager.Slice(_categories);
    }

    private void RenderPrinterPage()
    {
        PrinterGrid.ItemsSource = PrinterPager.Slice(_printers);
    }

    private void LabelPager_PageChanged(object? sender, EventArgs e)
    {
        RenderLabelPage();
    }

    private void CategoryPager_PageChanged(object? sender, EventArgs e)
    {
        RenderCategoryPage();
    }

    private void PrinterPager_PageChanged(object? sender, EventArgs e)
    {
        RenderPrinterPage();
    }

    private async Task EnsurePrinterOptionsAsync()
    {
        var historical = new List<string>();
        try
        {
            historical = (await Task.Run(() => _services.Jobs.GetPrinterNamesAsync(CancellationToken.None)))
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            _services.Logger.Error("加载历史打印机列表失败，统计筛选仅显示电脑当前设备", ex);
        }

        var installed = await GetInstalledPrinterNamesAsync();
        var installedSet = new HashSet<string>(installed, StringComparer.OrdinalIgnoreCase);
        var historicalSet = new HashSet<string>(historical, StringComparer.OrdinalIgnoreCase);
        var names = installed
            .Concat(historical
                .Where(name => !installedSet.Contains(name))
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                )
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var signature =
            (_installedPrintersKnown ? "K" : "U") + "|" +
            string.Join("\u001f", installed) + "|" +
            string.Join("\u001f", historical);
        var selected = GetSelectedPrinterNames();
        if (_printerOptionsBuilt &&
            string.Equals(signature, _printerOptionsSignature, StringComparison.Ordinal))
        {
            _printerNames = names;
            UpdatePrinterFilterCounts();
            ApplyPrinterFilterSearch();
            return;
        }

        _printerNames = names;
        _printerOptionsSignature = signature;
        _printerOptionsBuilt = true;
        UpdatePrinterFilterToggleText();
        _suppressPrinterFilterEvents = true;
        try
        {
            PrinterFilterPanel.Children.Clear();
            if (names.Count == 0)
            {
                PrinterFilterPanel.Children.Add(new TextBlock
                {
                    Text = "未发现打印机设备或历史记录",
                    Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
                    Margin = new Thickness(2, 6, 0, 6),
                });
            }
            else
            {
                foreach (var name in names)
                {
                    var historicalOnly = _installedPrintersKnown && !installedSet.Contains(name);
                    var noHistory = _installedPrintersKnown && installedSet.Contains(name) && !historicalSet.Contains(name);
                    var tags = new List<string>();
                    if (historicalOnly) tags.Add("历史");
                    else if (noHistory) tags.Add("无历史");
                    if (IsVirtualPrinterName(name)) tags.Add("虚拟");
                    var suffix = tags.Count == 0 ? string.Empty : "（" + string.Join("·", tags) + "）";
                    var label = new TextBlock
                    {
                        Text = name + suffix,
                        ToolTip = name,
                        FontSize = 12,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var checkBox = new CheckBox
                    {
                        Content = label,
                        Tag = name,
                        IsChecked = selected.Contains(name, StringComparer.OrdinalIgnoreCase),
                        Margin = new Thickness(0, 0, 0, 5),
                        FontSize = 12,
                        ToolTip = name,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        VerticalContentAlignment = VerticalAlignment.Center,
                    };
                    checkBox.Checked += PrinterFilterCheck_Changed;
                    checkBox.Unchecked += PrinterFilterCheck_Changed;
                    PrinterFilterPanel.Children.Add(checkBox);
                }
            }
        }
        finally
        {
            _suppressPrinterFilterEvents = false;
        }

        UpdatePrinterFilterHeader();
        UpdatePrinterFilterCounts();
        ApplyPrinterFilterSearch();
    }

    /// <summary>
    /// 实时枚举电脑当前打印机（与设置页“刷新打印机列表”同源），失败时回退到数据库快照。
    /// 结果短时缓存，避免每次筛选/翻页都枚举 Spooler；枚举失败时不把历史设备误标为“（历史）”。
    /// </summary>
    private async Task<List<string>> GetInstalledPrinterNamesAsync()
    {
        if (_installedPrinterCache is not null &&
            DateTime.UtcNow - _installedPrinterCacheAtUtc < TimeSpan.FromSeconds(20))
        {
            return _installedPrinterCache;
        }

        var installed = new List<string>();
        var known = false;
        try
        {
            var discovered = await _services.Collector.DiscoverAsync(CancellationToken.None);
            if (discovered.SpoolerReachable)
            {
                installed = discovered.Printers
                    .Select(printer => printer.PrinterName)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                known = true;
            }
            else
            {
                _services.Logger.Info("实时枚举电脑打印机失败：" + discovered.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            _services.Logger.Error("实时枚举电脑打印机失败，回退数据库快照", ex);
        }

        if (!known)
        {
            try
            {
                var snapshots = await _services.Printers.GetAllAsync(CancellationToken.None);
                installed = snapshots
                    .Select(snapshot => snapshot.PrinterName)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                known = installed.Count > 0;
            }
            catch (Exception ex)
            {
                _services.Logger.Error("加载数据库打印机快照失败", ex);
            }
        }

        _installedPrinterCache = installed;
        _installedPrinterCacheAtUtc = DateTime.UtcNow;
        _installedPrintersKnown = known;
        return installed;
    }

    private static bool IsVirtualPrinterName(string name)
    {
        return name.Contains("Microsoft Print to PDF", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Microsoft XPS Document Writer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("OneNote", StringComparison.OrdinalIgnoreCase)
            || name.Contains("WPS PDF", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Adobe PDF", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Fax", StringComparison.OrdinalIgnoreCase);
    }

    private List<string> GetSelectedPrinterNames()
    {
        return PrinterFilterPanel.Children
            .OfType<CheckBox>()
            .Where(checkBox => checkBox.IsChecked == true && checkBox.Tag is string)
            .Select(checkBox => (string)checkBox.Tag)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private IReadOnlyCollection<string>? GetSelectedPrinterNamesOrNull()
    {
        var selected = GetSelectedPrinterNames();
        return selected.Count == 0 ? null : selected;
    }

    private void PrinterFilterCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressPrinterFilterEvents || !_activated)
        {
            return;
        }

        UpdatePrinterFilterHeader();
        UpdatePrinterFilterCounts();

        if (_loading)
        {
            _filterDirty = true;
            return;
        }

        StartFilterDebounce();
    }

    private void GroupByCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_activated || _loading)
        {
            if (_loading)
            {
                _filterDirty = true;
            }

            return;
        }

        StartFilterDebounce();
    }

    private void StartFilterDebounce()
    {
        _filterDebounceTimer.Stop();
        _filterDebounceTimer.Start();
    }

    private async void ClearPrinterFilter_Click(object sender, RoutedEventArgs e)
    {
        _suppressPrinterFilterEvents = true;
        try
        {
            foreach (var checkBox in PrinterFilterPanel.Children.OfType<CheckBox>())
            {
                checkBox.IsChecked = false;
            }
        }
        finally
        {
            _suppressPrinterFilterEvents = false;
        }

        UpdatePrinterFilterHeader();
        UpdatePrinterFilterCounts();

        if (!_activated)
        {
            return;
        }

        if (_loading)
        {
            _filterDirty = true;
            return;
        }

        await LoadAsync();
    }

    private void PrinterFilterToggle_Click(object sender, RoutedEventArgs e)
    {
        if (PrinterFilterPopup.IsOpen)
        {
            PrinterFilterPopup.IsOpen = false;
            return;
        }

        // 每次展开都从完整列表开始，避免上次搜索词把部分设备隐藏。
        PrinterFilterSearchBox.Text = string.Empty;
        PrinterFilterSearchHint.Visibility = Visibility.Visible;
        ApplyPrinterFilterSearch();
        PrinterFilterPopup.HorizontalOffset = -(480 - PrinterFilterToggleButton.ActualWidth);
        PrinterFilterPopup.IsOpen = true;
        _printerFilterExpanded = true;
        UpdatePrinterFilterToggleText();
        PrinterFilterScrollViewer.ScrollToTop();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (PrinterFilterPopup.IsOpen)
            {
                PrinterFilterSearchBox.Focus();
            }
        }), DispatcherPriority.Input);
    }

    private void PrinterFilterToggle_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Popup.StaysOpen=False 时点击按钮会先自动关闭；这里吞掉该次按下，避免 Click 又把弹层重新打开。
        if (PrinterFilterPopup.IsOpen)
        {
            PrinterFilterPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void PrinterFilterPopupRoot_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        e.Handled = true;
        PrinterFilterPopup.IsOpen = false;
        PrinterFilterToggleButton.Focus();
    }

    private void PrinterFilterPopup_Closed(object? sender, EventArgs e)
    {
        _printerFilterExpanded = false;
        UpdatePrinterFilterToggleText();
    }

    private void PrinterFilterSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (PrinterFilterSearchHint is null)
        {
            return;
        }

        PrinterFilterSearchHint.Visibility = string.IsNullOrEmpty(PrinterFilterSearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApplyPrinterFilterSearch();
    }

    private void ApplyPrinterFilterSearch()
    {
        if (PrinterFilterPanel is null || PrinterFilterNoMatchText is null || PrinterFilterSearchBox is null)
        {
            return;
        }

        var keyword = PrinterFilterSearchBox.Text.Trim();
        var total = 0;
        var visible = 0;
        foreach (var checkBox in PrinterFilterPanel.Children.OfType<CheckBox>())
        {
            total++;
            var name = checkBox.Tag as string ?? string.Empty;
            var matches = keyword.Length == 0 || name.Contains(keyword, StringComparison.OrdinalIgnoreCase);
            checkBox.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
            if (matches)
            {
                visible++;
            }
        }

        PrinterFilterNoMatchText.Visibility = total > 0 && visible == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdatePrinterFilterCounts()
    {
        if (PrinterFilterPanel is null || PrinterFilterCountText is null)
        {
            return;
        }

        var boxes = PrinterFilterPanel.Children.OfType<CheckBox>().ToList();
        var selected = boxes.Count(checkBox => checkBox.IsChecked == true);
        PrinterFilterCountText.Text = $"共 {boxes.Count} 台 · 已选 {selected} 台";
    }

    private void SelectVisiblePrinters_Click(object sender, RoutedEventArgs e)
    {
        var targets = PrinterFilterPanel.Children
            .OfType<CheckBox>()
            .Where(checkBox => checkBox.Visibility == Visibility.Visible)
            .ToList();
        if (targets.Count == 0)
        {
            return;
        }

        var changed = false;
        _suppressPrinterFilterEvents = true;
        try
        {
            foreach (var checkBox in targets)
            {
                if (checkBox.IsChecked != true)
                {
                    checkBox.IsChecked = true;
                    changed = true;
                }
            }
        }
        finally
        {
            _suppressPrinterFilterEvents = false;
        }

        UpdatePrinterFilterHeader();
        UpdatePrinterFilterCounts();
        if (!changed || !_activated)
        {
            return;
        }

        if (_loading)
        {
            _filterDirty = true;
            return;
        }

        StartFilterDebounce();
    }

    private void UpdatePrinterFilterToggleText()
    {
        if (_printerFilterExpanded)
        {
            PrinterFilterToggleButton.Content = "收起筛选";
        }
        else
        {
            PrinterFilterToggleButton.Content = _printerNames.Count > 0
                ? $"展开筛选（{_printerNames.Count} 台）"
                : "展开筛选";
        }
    }

    /// <summary>
    /// 折叠状态只显示简要筛选结果（过长打印机名截断，完整列表放 ToolTip），避免打印机多时撑乱页头；
    /// 传入 selectedOverride 用于加载完成后以查询实际使用的列表为准，不传则读取当前复选框。
    /// </summary>
    private void UpdatePrinterFilterHeader(IReadOnlyCollection<string>? selectedOverride = null)
    {
        var selected = selectedOverride is not null
            ? selectedOverride.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : GetSelectedPrinterNames();

        if (selected.Count == 0)
        {
            PrinterFilterSummary.Text = "当前统计：全部打印机";
            PrinterFilterSummary.ToolTip = null;
            ClearPrinterFilterButton.Visibility = Visibility.Collapsed;
            return;
        }

        static string Shorten(string value, int max)
        {
            return value.Length <= max ? value : value[..(max - 1)] + "…";
        }

        PrinterFilterSummary.Text = selected.Count switch
        {
            1 => $"当前统计：{Shorten(selected[0], 24)}（1 台）",
            2 => $"当前统计：{Shorten(selected[0], 13)}、{Shorten(selected[1], 13)}（2 台）",
            _ => $"当前统计：{Shorten(selected[0], 14)} 等 {selected.Count} 台",
        };
        PrinterFilterSummary.ToolTip = string.Join("\n", selected);
        ClearPrinterFilterButton.Visibility = Visibility.Visible;
    }

    private void ShowLabelTab_Click(object sender, RoutedEventArgs e)
    {
        SetActiveTab(showLabelSummary: true);
    }

    private void ShowCategoryTab_Click(object sender, RoutedEventArgs e)
    {
        SetActiveTab(showLabelSummary: false);
    }

    private void SetActiveTab(bool showLabelSummary)
    {
        LabelPanel.Visibility = showLabelSummary ? Visibility.Visible : Visibility.Collapsed;
        CategoryPanel.Visibility = showLabelSummary ? Visibility.Collapsed : Visibility.Visible;
        GroupByPanel.Visibility = showLabelSummary ? Visibility.Visible : Visibility.Collapsed;
        LabelTabButton.Style = (Style)FindResource(showLabelSummary ? "PrimaryButton" : "SecondaryButton");
        CategoryTabButton.Style = (Style)FindResource(showLabelSummary ? "SecondaryButton" : "PrimaryButton");
    }

    private async void LabelGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LabelGrid.SelectedItem is not LabelStatRow row || string.IsNullOrWhiteSpace(row.SearchName))
        {
            return;
        }

        if (Window.GetWindow(this) is MainWindow mainWindow)
        {
            await mainWindow.ShowLabelDetailsAsync(row.SearchName);
        }
    }

    private static DateTime LocalMidnightToUtc(DateTime localDate)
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
        _filterDebounceTimer.Stop();
        UpdateRangeVisuals();
        await LoadAsync();
    }

    private async void Today_Click(object sender, RoutedEventArgs e)
    {
        await SetPresetAsync(0);
    }

    private async void Last7_Click(object sender, RoutedEventArgs e)
    {
        await SetPresetAsync(6);
    }

    private async void Last30_Click(object sender, RoutedEventArgs e)
    {
        await SetPresetAsync(29);
    }

    private async void All_Click(object sender, RoutedEventArgs e)
    {
        FromDate.SelectedDate = new DateTime(2000, 1, 1);
        ToDate.SelectedDate = DateTime.Today;
        _filterDebounceTimer.Stop();
        UpdateRangeVisuals();
        await LoadAsync();
    }

    private async Task SetPresetAsync(int daysBack)
    {
        var today = DateTime.Today;
        FromDate.SelectedDate = today.AddDays(-daysBack);
        ToDate.SelectedDate = today;
        _filterDebounceTimer.Stop();
        UpdateRangeVisuals();
        await LoadAsync();
    }

    /// <summary>手动改日期后自动查询（防抖），与打印机/汇总方式即时生效保持一致。</summary>
    private void OnDateRangeChanged()
    {
        if (!_activated)
        {
            return;
        }

        UpdateRangeVisuals();
        var from = FromDate.SelectedDate?.Date;
        var to = ToDate.SelectedDate?.Date;
        if (from.HasValue && to.HasValue && from.Value > to.Value)
        {
            FooterStatusText.Text = "开始日期不能晚于结束日期。";
            return;
        }

        StartFilterDebounce();
    }

    private void UpdateRangeVisuals()
    {
        var today = DateTime.Today;
        var from = FromDate.SelectedDate?.Date;
        var to = ToDate.SelectedDate?.Date;
        Button? active = null;
        if (from.HasValue && to.HasValue)
        {
            if (from.Value == today && to.Value == today)
            {
                active = TodayButton;
            }
            else if (from.Value == today.AddDays(-6) && to.Value == today)
            {
                active = Last7Button;
            }
            else if (from.Value == today.AddDays(-29) && to.Value == today)
            {
                active = Last30Button;
            }
            else if (from.Value == new DateTime(2000, 1, 1) && to.Value == today)
            {
                active = AllButton;
            }
        }

        foreach (var button in new[] { TodayButton, Last7Button, Last30Button, AllButton })
        {
            button.Style = (Style)FindResource(button == active ? "PrimaryButton" : "SecondaryButton");
        }

        var custom = active is null;
        var brand = (System.Windows.Media.Brush)FindResource("BrandBrush");
        var brandSoft = (System.Windows.Media.Brush)FindResource("BrandSoftBrush");
        var line = (System.Windows.Media.Brush)FindResource("LineBrush");
        var accent = custom ? brand : line;
        FromDate.BorderBrush = accent;
        ToDate.BorderBrush = accent;
        FromDate.BorderThickness = new Thickness(custom ? 1.5 : 1);
        ToDate.BorderThickness = new Thickness(custom ? 1.5 : 1);

        // 已选范围做明显高亮：预设范围用品牌蓝底白字，自定义范围用浅蓝底+品牌边框+品牌字。
        RangeChip.Background = custom ? brandSoft : brand;
        RangeChip.BorderBrush = brand;
        RangeChip.BorderThickness = new Thickness(1);
        RangeLabel.Foreground = custom ? brand : System.Windows.Media.Brushes.White;

        if (from.HasValue && to.HasValue)
        {
            var allTime = from.Value == new DateTime(2000, 1, 1) && to.Value == today;
            RangeLabel.Text = allTime ? "范围：全部时间" : $"范围：{from:yyyy-MM-dd} 至 {to:yyyy-MM-dd}";
        }
    }

    private async void ExportExcel_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureLoaded())
        {
            return;
        }

        try
        {
            var initial = new List<string>();
            initial.AddRange(_services.Settings.ExportStatisticsSheets.Count > 0
                ? _services.Settings.ExportStatisticsSheets
                : ExportFieldCatalog.StatisticsDefaultSheets);
            initial.AddRange(_services.Settings.ExportLabelFields.Count > 0
                ? _services.Settings.ExportLabelFields
                : ExportFieldCatalog.LabelDefaultKeys);

            var options = ExportFieldCatalog.StatisticsSheetOptions
                .Concat(ExportFieldCatalog.LabelOptions)
                .ToList();
            var selected = ExportOptionsWindow.Show(
                Window.GetWindow(this),
                "导出统计（Excel）",
                "默认只导出“标签/文档汇总”工作表，并且只含“标签/文档名 + 登记数量”两列，打开即可核对；需要完整报表时再勾选其它工作表或字段。",
                options,
                ExportFieldCatalog.StatisticsPresets,
                initial,
                keys =>
                {
                    var sheets = keys.Where(k => k.StartsWith(ExportFieldCatalog.SheetPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (sheets.Count == 0)
                    {
                        return "请至少勾选一个工作表。";
                    }

                    if (sheets.Contains(ExportFieldCatalog.SheetLabel, StringComparer.OrdinalIgnoreCase)
                        && !keys.Any(k => !k.StartsWith(ExportFieldCatalog.SheetPrefix, StringComparison.OrdinalIgnoreCase)))
                    {
                        return "已勾选“标签/文档汇总”，请至少勾选一个标签汇总字段。";
                    }

                    if (sheets.Contains(ExportFieldCatalog.SheetLabel, StringComparer.OrdinalIgnoreCase) && _labels.Count == 0)
                    {
                        return "当前范围没有标签/文档汇总数据；请取消“标签/文档汇总”或调整筛选后再导出。";
                    }

                    return null;
                },
                "工作表与标签字段都会记住；下次导出沿用。");
            if (selected is null)
            {
                return;
            }

            var sheetKeys = selected
                .Where(k => k.StartsWith(ExportFieldCatalog.SheetPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var labelFields = selected
                .Where(k => !k.StartsWith(ExportFieldCatalog.SheetPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            await SaveExportSelectionAsync(settings =>
            {
                settings.ExportStatisticsSheets = sheetKeys;
                if (labelFields.Count > 0)
                {
                    settings.ExportLabelFields = labelFields;
                }
            });

            var filePath = FileDialogHelper.Save(
                Window.GetWindow(this),
                _services.Settings.ExportDirectory,
                FileDialogHelper.TimestampedName("打印统计", "xlsx"),
                "xlsx",
                "Excel 工作簿 (*.xlsx)|*.xlsx");
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            _services.Exporter.ExportStatisticsXlsx(
                filePath,
                _rangeLabelShort,
                _rangeFromLocal,
                _rangeEndLocalExclusive,
                _rangeSummary,
                _todaySummary,
                _categories,
                _printers,
                DateTime.UtcNow,
                _labels,
                _printerFilterLabel,
                sheetKeys,
                labelFields);
            FooterStatusText.Text = $"统计已导出：{System.IO.Path.GetFileName(filePath)}";
            ViewMessage.Show(Window.GetWindow(this), "统计 Excel 已导出。\n" + filePath, "导出成功",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("导出统计 Excel 失败", ex);
            ViewMessage.Show(Window.GetWindow(this), "导出失败：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ExportLabelCsv_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureLoaded())
        {
            return;
        }

        if (_labels.Count == 0)
        {
            ViewMessage.Show(Window.GetWindow(this), "当前筛选没有可导出的标签/文档汇总。", "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selected = ExportOptionsWindow.Show(
            Window.GetWindow(this),
            "导出标签汇总（CSV）",
            "默认只导出“标签/文档名 + 登记数量”；任务数、完成数、异常数、最近打印时间等可按需勾选。",
            ExportFieldCatalog.LabelOptions,
            ExportFieldCatalog.LabelPresets,
            _services.Settings.ExportLabelFields,
            hint: "选择会自动记住；主要看标签名称和数量时保持默认即可。");
        if (selected is null)
        {
            return;
        }

        await SaveExportSelectionAsync(settings => settings.ExportLabelFields = selected.ToList());
        ExportCsv("标签汇总",
            (path, rows, fields) => _services.Exporter.ExportLabelStatsCsv(path, rows, fields),
            _labels,
            selected);
    }

    private async void ExportCategoryCsv_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureLoaded())
        {
            return;
        }

        if (_categories.Count == 0)
        {
            ViewMessage.Show(Window.GetWindow(this), "当前范围没有可导出的品类统计。", "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selected = ExportOptionsWindow.Show(
            Window.GetWindow(this),
            "导出品类统计（CSV）",
            "默认只导出“品类 + 登记数量”；任务数、总页数、完成数可按需勾选。",
            ExportFieldCatalog.CategoryOptions,
            ExportFieldCatalog.CategoryPresets,
            _services.Settings.ExportCategoryFields);
        if (selected is null)
        {
            return;
        }

        await SaveExportSelectionAsync(settings => settings.ExportCategoryFields = selected.ToList());
        ExportCsv("品类统计",
            (path, rows, fields) => _services.Exporter.ExportCategoryStatsCsv(path, rows, fields),
            _categories,
            selected);
    }

    private async void ExportPrinterCsv_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureLoaded())
        {
            return;
        }

        if (_printers.Count == 0)
        {
            ViewMessage.Show(Window.GetWindow(this), "当前范围没有可导出的打印机统计。", "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selected = ExportOptionsWindow.Show(
            Window.GetWindow(this),
            "导出打印机统计（CSV）",
            "默认只导出“打印机 + 登记数量”；任务数、完成/取消/失败等计数可按需勾选。",
            ExportFieldCatalog.PrinterOptions,
            ExportFieldCatalog.PrinterPresets,
            _services.Settings.ExportPrinterFields);
        if (selected is null)
        {
            return;
        }

        await SaveExportSelectionAsync(settings => settings.ExportPrinterFields = selected.ToList());
        ExportCsv("打印机统计",
            (path, rows, fields) => _services.Exporter.ExportPrinterStatsCsv(path, rows, fields),
            _printers,
            selected);
    }

    private void ExportCsv<TRow>(
        string name,
        Action<string, IEnumerable<TRow>, IReadOnlyList<string>> export,
        IReadOnlyList<TRow> rows,
        IReadOnlyList<string> fields)
    {
        try
        {
            var filePath = FileDialogHelper.Save(
                Window.GetWindow(this),
                _services.Settings.ExportDirectory,
                FileDialogHelper.TimestampedName(name, "csv"),
                "csv",
                "CSV 文件 (*.csv)|*.csv");
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            export(filePath, rows, fields);
            FooterStatusText.Text = $"已导出：{System.IO.Path.GetFileName(filePath)}";
            ViewMessage.Show(Window.GetWindow(this), $"{name} CSV 已导出。\n{filePath}", "导出成功",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _services.Logger.Error($"导出{name} CSV 失败", ex);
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

    private bool EnsureLoaded()
    {
        if (_hasLoaded)
        {
            return true;
        }

        ViewMessage.Show(Window.GetWindow(this), "请等待统计加载完成后再导出。", "标签打印记数",
            MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private sealed class LabelStatRow
    {
        public string LabelName { get; init; } = string.Empty;
        public string SearchName { get; init; } = string.Empty;
        public int JobCount { get; init; }
        public long RegisteredQuantity { get; init; }
        public long TotalPages { get; init; }
        public int CompletedCount { get; init; }
        public int AbnormalCount { get; init; }
        public string LastPrintedText { get; init; } = string.Empty;

        public static LabelStatRow From(LabelStat stat)
        {
            return new LabelStatRow
            {
                LabelName = string.IsNullOrWhiteSpace(stat.LabelName) ? "（未命名文档）" : stat.LabelName,
                SearchName = stat.LabelName,
                JobCount = stat.JobCount,
                RegisteredQuantity = stat.RegisteredQuantity,
                TotalPages = stat.TotalPages,
                CompletedCount = stat.CompletedCount,
                AbnormalCount = stat.AbnormalCount,
                LastPrintedText = stat.LastPrintedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? string.Empty,
            };
        }
    }
}
