namespace LabelPrintCounter.Windows.Office;

/// <summary>Excel 当前选中的一个工作表（多模板工作簿可能同时选中多个），PageCount 为该表打印页数。</summary>
public sealed record OfficeSheetInfo(string Name, int PageCount);

/// <summary>
/// 一次 Excel/WPS 活动工作簿上下文采样。
/// ObservedAtUtc 为采样时刻，用于按打印任务提交时间匹配当时选中的工作表。
/// </summary>
public sealed record OfficeContextSnapshot(
    DateTime ObservedAtUtc,
    string WorkbookName,
    string WorkbookFullName,
    string ActiveSheetName,
    string ProgramId,
    IReadOnlyList<OfficeSheetInfo>? SelectedSheets = null)
{
    /// <summary>按打印顺序排列的选中工作表；旧采样/桥接只上报活动表时退化为单元素列表。</summary>
    public IReadOnlyList<OfficeSheetInfo> EffectiveSelectedSheets
    {
        get
        {
            if (SelectedSheets is { Count: > 0 })
            {
                return SelectedSheets;
            }

            return string.IsNullOrWhiteSpace(ActiveSheetName)
                ? Array.Empty<OfficeSheetInfo>()
                : new[] { new OfficeSheetInfo(ActiveSheetName, 0) };
        }
    }
}

/// <summary>供设置页诊断展示的模板识别状态。</summary>
public sealed record OfficeContextStatus(
    DateTime? LastAttemptAtUtc,
    DateTime? LastCaptureAtUtc,
    string LastError,
    IReadOnlyList<OfficeContextSnapshot> RecentSnapshots);
