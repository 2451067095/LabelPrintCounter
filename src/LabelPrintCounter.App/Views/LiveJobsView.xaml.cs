using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using LabelPrintCounter.App.Services;
using LabelPrintCounter.App.ViewModels;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.App.Views;

public partial class LiveJobsView : UserControl, IRefreshableView
{
    private readonly AppServices _services;
    private readonly ObservableCollection<JobRow> _rows = new();
    private readonly Dictionary<long, JobRow> _rowsById = new();
    private readonly Dictionary<long, int> _originalJobIdCache = new();
    private readonly ICollectionView _pageView;
    private bool _activated;
    private bool _loading;
    private bool _suppressFilterEvents;
    private string? _selectedPrinterFilter;
    private HashSet<long> _knownActiveIds = new();
    private bool _hasLoadedLive;
    private int _newJobsWhileAway;

    public LiveJobsView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        _pageView = CollectionViewSource.GetDefaultView(_rows);
        _pageView.Filter = item => item is JobRow row && IsRowOnCurrentPage(row);
        JobsGrid.ItemsSource = _pageView;
    }

    public async Task ActivateAsync()
    {
        _activated = true;
        await LoadAsync();
    }

    public Task RefreshAsync()
    {
        if (!_activated)
        {
            return Task.CompletedTask;
        }

        return LoadAsync();
    }

    private async Task LoadAsync(bool resetPage = false)
    {
        if (_loading)
        {
            return;
        }

        _loading = true;
        try
        {
            var active = await _services.Jobs.GetActiveAsync(CancellationToken.None);
            var activeIds = active.Select(j => j.Id).ToHashSet();
            var printerNames = active
                .Select(j => j.PrinterName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            PopulatePrinterFilter(printerNames);
            _selectedPrinterFilter = PrinterCombo.SelectedIndex > 0 ? PrinterCombo.SelectedItem as string : null;

            IEnumerable<PrintJobRecord> filtered = active;
            var search = SearchBox.Text.Trim();
            if (search.Length > 0)
            {
                filtered = filtered.Where(j =>
                    Contains(j.TemplateName, search) ||
                    Contains(j.DocumentName, search) ||
                    Contains(j.PrinterName, search) ||
                    Contains(j.UserName, search) ||
                    Contains(j.Category, search) ||
                    j.JobId.ToString().Contains(search, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(_selectedPrinterFilter))
            {
                filtered = filtered.Where(j =>
                    string.Equals(j.PrinterName, _selectedPrinterFilter, StringComparison.OrdinalIgnoreCase));
            }

            if (AbnormalOnlyCheck.IsChecked == true)
            {
                filtered = filtered.Where(j =>
                    JobStateMachine.IsInterruptedState(j.Status) || j.Status == JobLifecycleState.Deleting);
            }

            var jobs = filtered
                .OrderByDescending(j => j.FirstSeenUtc)
                .ThenByDescending(j => j.Id)
                .ToList();
            var newTaskCount = _hasLoadedLive ? jobs.Count(j => !_knownActiveIds.Contains(j.Id)) : 0;
            var originals = await ResolveOriginalJobIdsAsync(jobs);
            SyncRows(jobs, originals);
            if (resetPage)
            {
                _newJobsWhileAway = 0;
            }
            else if (LivePager.PageIndex > 1 && newTaskCount > 0)
            {
                _newJobsWhileAway += newTaskCount;
            }

            LivePager.Configure(_rows.Count, resetPage);
            _pageView.Refresh();
            _knownActiveIds = activeIds;
            _hasLoadedLive = true;

            if (!resetPage && LivePager.PageIndex > 1 && _newJobsWhileAway > 0)
            {
                NewJobsHintButton.Content = $"有 {_newJobsWhileAway} 个新任务，回到第 1 页";
                NewJobsHintButton.Visibility = Visibility.Visible;
            }
            else
            {
                if (LivePager.PageIndex <= 1)
                {
                    _newJobsWhileAway = 0;
                }

                NewJobsHintButton.Visibility = Visibility.Collapsed;
            }

            FooterCountText.Text = $"队列活动任务共 {active.Count} 个";
            FooterStatusText.Text = $"更新于 {DateTime.Now:HH:mm:ss} · 每 {_services.Settings.PollIntervalMs} ms 采集";
            SubtitleText.Text = "当前打印队列中的活动任务";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _services.Logger.Error("刷新实时任务失败", ex);
            FooterStatusText.Text = "刷新失败：" + ex.Message;
        }
        finally
        {
            _loading = false;
        }
    }

    private bool IsRowOnCurrentPage(JobRow row)
    {
        var index = _rows.IndexOf(row);
        return index >= LivePager.StartIndex && index < LivePager.StartIndex + LivePager.PageSize;
    }

    private void LivePager_PageChanged(object? sender, EventArgs e)
    {
        _newJobsWhileAway = 0;
        NewJobsHintButton.Visibility = Visibility.Collapsed;
        _pageView.Refresh();
    }

    private void NewJobsHint_Click(object sender, RoutedEventArgs e)
    {
        _newJobsWhileAway = 0;
        NewJobsHintButton.Visibility = Visibility.Collapsed;
        LivePager.GoToPage(1);
    }

    private void SyncRows(IReadOnlyList<PrintJobRecord> jobs, IReadOnlyDictionary<long, int?> originals)
    {
        var desiredIds = new HashSet<long>(jobs.Select(j => j.Id));
        foreach (var obsolete in _rowsById.Keys.Where(id => !desiredIds.Contains(id)).ToList())
        {
            _rows.Remove(_rowsById[obsolete]);
            _rowsById.Remove(obsolete);
        }

        foreach (var job in jobs)
        {
            originals.TryGetValue(job.Id, out var originalJobId);
            if (_rowsById.TryGetValue(job.Id, out var existing))
            {
                existing.UpdateFrom(job, originalJobId);
            }
            else
            {
                var row = new JobRow(job, originalJobId);
                _rowsById[job.Id] = row;
                _rows.Add(row);
            }
        }

        for (var i = 0; i < jobs.Count; i++)
        {
            var desired = _rowsById[jobs[i].Id];
            if (i < _rows.Count && ReferenceEquals(_rows[i], desired))
            {
                continue;
            }

            var currentIndex = _rows.IndexOf(desired);
            if (currentIndex >= 0)
            {
                _rows.Move(currentIndex, i);
            }
        }
    }

    private async Task<IReadOnlyDictionary<long, int?>> ResolveOriginalJobIdsAsync(IReadOnlyList<PrintJobRecord> jobs)
    {
        var result = new Dictionary<long, int?>();
        var missing = jobs
            .Where(j => j.IsReprint && j.ReprintOfJobId.HasValue)
            .Select(j => j.ReprintOfJobId!.Value)
            .Distinct()
            .Where(id => !_originalJobIdCache.ContainsKey(id))
            .ToList();
        foreach (var id in missing)
        {
            var original = await _services.Jobs.GetByIdAsync(id, CancellationToken.None);
            _originalJobIdCache[id] = original?.JobId ?? 0;
        }

        foreach (var job in jobs.Where(j => j.IsReprint && j.ReprintOfJobId.HasValue))
        {
            var id = job.ReprintOfJobId!.Value;
            if (_originalJobIdCache.TryGetValue(id, out var originalJobId) && originalJobId > 0)
            {
                result[job.Id] = originalJobId;
            }
        }

        return result;
    }

    private void PopulatePrinterFilter(IReadOnlyList<string> printerNames)
    {
        var existing = PrinterCombo.Items
            .Cast<object>()
            .Skip(1)
            .Select(item => item?.ToString() ?? string.Empty)
            .ToList();
        if (existing.Count == printerNames.Count &&
            existing.SequenceEqual(printerNames, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var selected = _selectedPrinterFilter;
        _suppressFilterEvents = true;
        try
        {
            PrinterCombo.Items.Clear();
            PrinterCombo.Items.Add("全部打印机");
            foreach (var name in printerNames)
            {
                PrinterCombo.Items.Add(name);
            }

            var index = 0;
            if (!string.IsNullOrWhiteSpace(selected))
            {
                var found = printerNames.ToList().FindIndex(n =>
                    string.Equals(n, selected, StringComparison.OrdinalIgnoreCase));
                index = found >= 0 ? found + 1 : 0;
            }

            PrinterCombo.SelectedIndex = index;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private static bool Contains(string? value, string search) =>
        !string.IsNullOrEmpty(value) && value.Contains(search, StringComparison.OrdinalIgnoreCase);

    private async void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressFilterEvents || !_activated)
        {
            return;
        }

        if (ReferenceEquals(sender, PrinterCombo))
        {
            _selectedPrinterFilter = PrinterCombo.SelectedIndex > 0 ? PrinterCombo.SelectedItem as string : null;
        }

        await LoadAsync(resetPage: true);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await LoadAsync();
    }
}
