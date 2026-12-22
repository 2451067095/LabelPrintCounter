using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Diagnostics;

namespace LabelPrintCounter.Windows.Office;

/// <summary>
/// 通过 Windows UI Automation 读取 Microsoft Excel 窗口的工作表标签。
/// 用于兜底：当 Excel 为 32 位、本程序为 64 位时 AccessibleObjectFromWindow(OBJID_NATIVEOM)
/// 无法跨位数读取；同时本机装有 WPS 时 Excel.Application 的 COM 注册被 WPS 占用，
/// 导致原生 Excel 的活动工作表始终识别不到。UIA 跨进程/跨位数工作，只读，不修改文档。
/// </summary>
internal static class ExcelUiContextReader
{
    private static readonly object ScanGate = new();
    private static readonly TimeSpan MinScanInterval = TimeSpan.FromSeconds(1);
    private static DateTime _lastScanAtUtc = DateTime.MinValue;
    private static IReadOnlyList<OfficeContextSnapshot> _cached = Array.Empty<OfficeContextSnapshot>();

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    public static IReadOnlyList<OfficeContextSnapshot> ReadActiveContexts(DateTime observedAtUtc)
    {
        lock (ScanGate)
        {
            if (_lastScanAtUtc != DateTime.MinValue && observedAtUtc - _lastScanAtUtc < MinScanInterval)
            {
                return RefreshTimestamps(_cached, observedAtUtc);
            }
        }

        // 没有真正的 EXCEL.EXE 时直接跳过 UIA：WPS 表格也使用 XLMAIN 类名，不能靠窗口类名判断。
        var excelProcesses = Process.GetProcessesByName("EXCEL");
        var hasExcel = excelProcesses.Length > 0;
        foreach (var process in excelProcesses)
        {
            process.Dispose();
        }

        if (!hasExcel)
        {
            lock (ScanGate)
            {
                _lastScanAtUtc = observedAtUtc;
                _cached = Array.Empty<OfficeContextSnapshot>();
            }

            return Array.Empty<OfficeContextSnapshot>();
        }

        var result = new List<OfficeContextSnapshot>();
        try
        {
            var windows = new List<IntPtr>();
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd))
                {
                    return true;
                }

                var className = new StringBuilder(64);
                if (GetClassName(hwnd, className, className.Capacity) > 0 &&
                    string.Equals(className.ToString(), "XLMAIN", StringComparison.OrdinalIgnoreCase))
                {
                    // WPS 表格窗口也使用 XLMAIN 类名，但 UIA 树结构不同且可能很慢；只处理真正的 EXCEL.EXE。
                    GetWindowThreadProcessId(hwnd, out var processId);
                    try
                    {
                        using var process = Process.GetProcessById((int)processId);
                        if (string.Equals(process.ProcessName, "EXCEL", StringComparison.OrdinalIgnoreCase))
                        {
                            windows.Add(hwnd);
                        }
                    }
                    catch
                    {
                    }
                }

                return true;
            }, IntPtr.Zero);

            foreach (var hwnd in windows)
            {
                try
                {
                    var snapshot = TryReadWindow(hwnd, observedAtUtc);
                    if (snapshot is not null)
                    {
                        result.Add(snapshot);
                    }
                }
                catch
                {
                    // Excel 正在打开/关闭/打印或处于受保护视图时 UI 树可能不完整；下次轮询重试。
                }
            }
        }
        catch
        {
        }

        lock (ScanGate)
        {
            _lastScanAtUtc = observedAtUtc;
            _cached = result
                .Select(snapshot => new OfficeContextSnapshot(
                    snapshot.ObservedAtUtc,
                    snapshot.WorkbookName,
                    snapshot.WorkbookFullName,
                    snapshot.ActiveSheetName,
                    snapshot.ProgramId,
                    snapshot.SelectedSheets))
                .ToArray();
        }

        return result;
    }

    private static IReadOnlyList<OfficeContextSnapshot> RefreshTimestamps(
        IReadOnlyList<OfficeContextSnapshot> source,
        DateTime observedAtUtc)
    {
        if (source.Count == 0)
        {
            return Array.Empty<OfficeContextSnapshot>();
        }

        return source
            .Select(snapshot => new OfficeContextSnapshot(
                observedAtUtc,
                snapshot.WorkbookName,
                snapshot.WorkbookFullName,
                snapshot.ActiveSheetName,
                snapshot.ProgramId,
                snapshot.SelectedSheets))
            .ToArray();
    }

    private static OfficeContextSnapshot? TryReadWindow(IntPtr hwnd, DateTime observedAtUtc)
    {
        var main = AutomationElement.FromHandle(hwnd);
        if (main is null)
        {
            return null;
        }

        // 工作表标签条控件类名为 ExcelBookTabControl；其 Name 即工作簿名（不含扩展名）。
        var tabCondition = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Tab),
            new PropertyCondition(AutomationElement.ClassNameProperty, "ExcelBookTabControl"));
        var tabControl = main.FindFirst(TreeScope.Descendants, tabCondition);
        if (tabControl is null)
        {
            // 某些 Excel 版本/主题下标签条类名可能不同：取窗口底部区域里的 Tab 控件。
            var windowRect = main.Current.BoundingRectangle;
            var tabs = main.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Tab));
            foreach (AutomationElement candidate in tabs)
            {
                try
                {
                    var rect = candidate.Current.BoundingRectangle;
                    if (!rect.IsEmpty &&
                        rect.Top >= windowRect.Top + windowRect.Height * 0.55 &&
                        candidate.FindAll(
                            TreeScope.Children,
                            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem)).Count > 0)
                    {
                        tabControl = candidate;
                        break;
                    }
                }
                catch
                {
                }
            }
        }

        if (tabControl is null)
        {
            return null;
        }

        var workbookName = (tabControl.Current.Name ?? string.Empty).Trim();
        if (workbookName.Length == 0)
        {
            workbookName = ExtractWorkbookNameFromWindowTitle(main.Current.Name);
        }

        if (workbookName.Length == 0)
        {
            return null;
        }

        var tabItems = tabControl.FindAll(
            TreeScope.Children,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
        var selected = new List<OfficeSheetInfo>();
        foreach (AutomationElement item in tabItems)
        {
            try
            {
                if (item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) &&
                    pattern is SelectionItemPattern selection &&
                    selection.Current.IsSelected)
                {
                    var name = (item.Current.Name ?? string.Empty).Trim();
                    if (name.Length > 0)
                    {
                        selected.Add(new OfficeSheetInfo(name, 0));
                    }
                }
            }
            catch
            {
                // 单个标签读取失败不影响其余标签。
            }
        }

        if (selected.Count == 0)
        {
            return null;
        }

        return new OfficeContextSnapshot(
            observedAtUtc,
            workbookName,
            string.Empty,
            selected[0].Name,
            "Excel.UIAutomation",
            selected);
    }

    private static string ExtractWorkbookNameFromWindowTitle(string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle))
        {
            return string.Empty;
        }

        var value = windowTitle.Trim();
        // 例："示例标签测试 - Excel" / "示例标签测试 [受保护的视图] - Microsoft Excel"
        var suffixIndex = value.LastIndexOf(" - ", StringComparison.Ordinal);
        if (suffixIndex > 0)
        {
            value = value[..suffixIndex].Trim();
        }

        foreach (var marker in new[] { " [受保护的视图]", "[受保护的视图]", " [只读]", "[只读]" })
        {
            value = value.Replace(marker, string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        return value.Trim();
    }
}
