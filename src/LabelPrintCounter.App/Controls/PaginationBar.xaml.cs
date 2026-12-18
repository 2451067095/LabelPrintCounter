using System.Windows;
using System.Windows.Controls;

namespace LabelPrintCounter.App.Controls;

/// <summary>
/// 可复用列表翻页条：显示总条数/当前页、每页条数（20/50/100）、上一页/下一页。
/// 视图保留完整数据源，页码变化时只对当前页做切片展示；导出仍使用完整筛选结果。
/// </summary>
public partial class PaginationBar : UserControl
{
    private bool _initializing;
    private int _totalCount;
    private int _pageIndex = 1;
    private int _pageSize = 20;

    public PaginationBar()
    {
        InitializeComponent();
        _initializing = true;
        PageSizeCombo.SelectedIndex = 0;
        _initializing = false;
        UpdateVisual();
    }

    public event EventHandler? PageChanged;

    public int TotalCount => _totalCount;
    public int PageIndex => _pageIndex;
    public int PageSize => _pageSize;
    public int PageCount => _totalCount <= 0 ? 1 : (int)Math.Ceiling(_totalCount / (double)_pageSize);
    public int StartIndex => (_pageIndex - 1) * _pageSize;

    /// <summary>更新数据总数并刷新按钮；resetPage=true 时回到第一页（新查询/筛选），否则保留当前页并夹紧。</summary>
    public void Configure(int totalCount, bool resetPage = false)
    {
        _totalCount = Math.Max(0, totalCount);
        _pageIndex = resetPage ? 1 : Math.Clamp(_pageIndex, 1, PageCount);
        UpdateVisual();
    }

    /// <summary>取当前页切片；页码越界时自动夹紧。</summary>
    public IReadOnlyList<T> Slice<T>(IReadOnlyList<T> source)
    {
        _pageIndex = Math.Clamp(_pageIndex, 1, PageCount);
        if (_totalCount <= 0 || source.Count == 0)
        {
            return Array.Empty<T>();
        }

        return source.Skip(StartIndex).Take(_pageSize).ToList();
    }

    /// <summary>跳转到指定页并通知视图重绘（用于新增规则后定位到新行所在页）。</summary>
    public void GoToPage(int page)
    {
        var target = Math.Clamp(page, 1, PageCount);
        _pageIndex = target;
        UpdateVisual();
        PageChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateVisual()
    {
        _pageIndex = Math.Clamp(_pageIndex, 1, PageCount);
        SummaryText.Text = $"共 {_totalCount:N0} 条 · 第 {_pageIndex}/{PageCount} 页";
        PrevButton.IsEnabled = _pageIndex > 1;
        NextButton.IsEnabled = _pageIndex < PageCount;

        _initializing = true;
        try
        {
            PageSizeCombo.SelectedIndex = _pageSize switch
            {
                <= 20 => 0,
                <= 50 => 1,
                _ => 2,
            };
        }
        finally
        {
            _initializing = false;
        }
    }

    private void Prev_Click(object sender, RoutedEventArgs e)
    {
        if (_pageIndex <= 1)
        {
            return;
        }

        _pageIndex--;
        UpdateVisual();
        PageChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_pageIndex >= PageCount)
        {
            return;
        }

        _pageIndex++;
        UpdateVisual();
        PageChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PageSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || PageSizeCombo.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !int.TryParse(tag, out var size) || size <= 0 || size == _pageSize)
        {
            return;
        }

        _pageSize = size;
        _pageIndex = 1;
        UpdateVisual();
        PageChanged?.Invoke(this, EventArgs.Empty);
    }
}
