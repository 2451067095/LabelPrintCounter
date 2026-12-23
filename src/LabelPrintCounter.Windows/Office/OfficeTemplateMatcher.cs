using System.Text.RegularExpressions;
using LabelPrintCounter.Core.Abstractions;

namespace LabelPrintCounter.Windows.Office;

/// <summary>
/// 将打印任务的文档名（通常是工作簿文件名）与最近的 Excel/WPS 活动工作表采样匹配，
/// 得到“打印当时选中的标签模板/工作表名”。纯逻辑，便于单元测试。
/// </summary>
public static class OfficeTemplateMatcher
{
    private static readonly TimeSpan BeforeWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AfterWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FallbackWindow = TimeSpan.FromSeconds(30);

    private static readonly Regex LeadingProgram = new(
        @"^\s*(?:Microsoft\s+Excel|Excel|WPS\s+Office|WPS\s+Spreadsheets|WPS\s*表格|WPS)\s*[-–—:：]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingProgram = new(
        @"\s*[-–—]\s*(?:Microsoft\s+Excel|Excel|WPS\s+Office|WPS\s+Spreadsheets|WPS\s*表格|WPS)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] OfficeExtensions =
    {
        ".xlsx", ".xlsm", ".xlsb", ".xls", ".csv", ".ods",
    };

    public static string? ResolveTemplateName(
        JobTemplateResolutionRequest request,
        IReadOnlyList<OfficeContextSnapshot> snapshots)
    {
        return Resolve(request, snapshots)?.TemplateName;
    }

    /// <summary>
    /// 详细解析：多模板工作簿同时选中多个工作表时，按打印批次顺序（BatchOrdinal）
    /// 依次对应各子表，并带回该表打印页数供打印队列页数为 0 时兜底。
    /// </summary>
    public static JobTemplateResolution? Resolve(
        JobTemplateResolutionRequest request,
        IReadOnlyList<OfficeContextSnapshot> snapshots)
    {
        if (string.IsNullOrWhiteSpace(request.DocumentName) || snapshots.Count == 0)
        {
            return null;
        }

        var normalizedDocument = NormalizeWorkbookReference(request.DocumentName);
        if (normalizedDocument.Length == 0)
        {
            return null;
        }

        var matches = snapshots
            .Where(snapshot => !string.IsNullOrWhiteSpace(snapshot.ActiveSheetName) &&
                               WorkbookMatches(snapshot, normalizedDocument))
            .OrderBy(snapshot => snapshot.ObservedAtUtc)
            .ToList();
        if (matches.Count == 0)
        {
            return null;
        }

        var target = ToUtc(request.SubmittedAtUtc ?? request.FirstSeenUtc);

        // 优先使用提交时刻之前最近的一次采样：用户通常先选中模板再点打印；
        // 提交之后立即切换工作表时，不能把新工作表误认为本任务的模板。
        var before = matches
            .Where(snapshot => snapshot.ObservedAtUtc <= target && target - snapshot.ObservedAtUtc <= BeforeWindow)
            .OrderByDescending(snapshot => snapshot.ObservedAtUtc)
            .FirstOrDefault();
        if (before is not null)
        {
            return ResolveFromSnapshot(before, request.BatchOrdinal);
        }

        // 采样器启动较晚或第一次采样落在提交之后：取提交后最近的采样。
        var after = matches
            .Where(snapshot => snapshot.ObservedAtUtc > target && snapshot.ObservedAtUtc - target <= AfterWindow)
            .OrderBy(snapshot => snapshot.ObservedAtUtc)
            .FirstOrDefault();
        if (after is not null)
        {
            return ResolveFromSnapshot(after, request.BatchOrdinal);
        }

        // 容差回退：Office 活动对象短暂不可用时，使用最近一次同工作簿采样。
        var nearest = matches
            .OrderBy(snapshot => Math.Abs((snapshot.ObservedAtUtc - target).TotalSeconds))
            .First();
        return Math.Abs((nearest.ObservedAtUtc - target).TotalSeconds) <= FallbackWindow.TotalSeconds
            ? ResolveFromSnapshot(nearest, request.BatchOrdinal)
            : null;
    }

    private static JobTemplateResolution? ResolveFromSnapshot(OfficeContextSnapshot snapshot, int batchOrdinal)
    {
        var selected = snapshot.EffectiveSelectedSheets
            .Where(sheet => !string.IsNullOrWhiteSpace(sheet.Name))
            .ToList();
        if (selected.Count == 0)
        {
            return null;
        }

        // 同一批次内按工作表顺序对应；重复打印同一组选中的表时取模循环。
        var index = batchOrdinal < 0 ? 0 : batchOrdinal % selected.Count;
        var sheet = selected[index];
        var expectedPages = sheet.PageCount > 0 ? sheet.PageCount : (int?)null;
        var selectedInfo = selected
            .Select(item => new JobSheetInfo(item.Name.Trim(), item.PageCount > 0 ? item.PageCount : 0))
            .ToList();
        return new JobTemplateResolution(sheet.Name.Trim(), expectedPages, selected.Count, selectedInfo);
    }

    /// <summary>
    /// 规范化工作簿引用：去引号/路径、去常见应用名前缀与后缀、去 Office 扩展名、小写化。
    /// 例："Microsoft Excel - 示例标签模板.xlsx" 与 "示例标签模板" 归一为同一值。
    /// </summary>
    public static string NormalizeWorkbookReference(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var value = name.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = value[1..^1].Trim();
        }

        try
        {
            var fileName = Path.GetFileName(value);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                value = fileName;
            }
        }
        catch
        {
        }

        value = LeadingProgram.Replace(value, string.Empty);
        value = TrailingProgram.Replace(value, string.Empty);
        foreach (var extension in OfficeExtensions)
        {
            if (value.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^extension.Length];
                break;
            }
        }

        return Regex.Replace(value, @"\s+", " ").Trim().ToLowerInvariant();
    }

    private static bool WorkbookMatches(OfficeContextSnapshot snapshot, string normalizedDocument)
    {
        var byName = NormalizeWorkbookReference(snapshot.WorkbookName);
        if (byName.Length > 0 && string.Equals(byName, normalizedDocument, StringComparison.Ordinal))
        {
            return true;
        }

        var byFullName = NormalizeWorkbookReference(snapshot.WorkbookFullName);
        return byFullName.Length > 0 && string.Equals(byFullName, normalizedDocument, StringComparison.Ordinal);
    }

    private static DateTime ToUtc(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }
}
