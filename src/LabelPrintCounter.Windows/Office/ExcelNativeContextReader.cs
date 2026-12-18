using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LabelPrintCounter.Windows.Office;

/// <summary>
/// 直接读取真正运行的 Microsoft Excel 窗口（EXCEL.EXE 的 EXCEL7 子窗口）的原生对象模型。
/// 不能只依赖 Excel.Application / ROT：本机同时安装 WPS 时，WPS 会把 Excel.Application
/// 的 CLSID 指向自身，导致 GetActiveObject 永远拿到 WPS、看不到 Excel 2016 的打印工作表。
/// 通过 AccessibleObjectFromWindow(OBJID_NATIVEOM) 可拿到当前 Excel 窗口的 Workbook/选中表；
/// 这是只读调用，不启动 Excel、不修改文档，必须在 STA 线程执行。
/// </summary>
internal static class ExcelNativeContextReader
{
    private const uint ObjidNativeOm = 0xFFFFFFF0;
    private const uint CoinitApartmentThreaded = 0x2;
    private static readonly Guid IidDispatch = new("00020400-0000-0000-C000-000000000046");

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(
        IntPtr hwnd,
        uint dwId,
        ref Guid riid,
        [MarshalAs(UnmanagedType.IDispatch)] out object? ppvObject);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    public static IReadOnlyList<OfficeContextSnapshot> ReadActiveContexts(DateTime observedAtUtc)
    {
        var result = new List<OfficeContextSnapshot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // 后台 STA 线程没有消息循环，显式初始化 COM 后才能稳定使用 AccessibleObjectFromWindow。
            CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);
        }
        catch
        {
        }

        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName("EXCEL");
        }
        catch
        {
            return result;
        }

        foreach (var process in processes)
        {
            try
            {
                var mainWindow = process.MainWindowHandle;
                if (mainWindow == IntPtr.Zero)
                {
                    continue;
                }

                foreach (var bookWindow in FindWorkbookWindows(mainWindow))
                {
                    TryReadWindow(bookWindow, observedAtUtc, result, seen);
                }
            }
            catch
            {
                // Excel 正在启动/关闭/处于受保护视图时可能失败；下一次轮询重试。
            }
            finally
            {
                process.Dispose();
            }
        }

        return result;
    }

    private static List<IntPtr> FindWorkbookWindows(IntPtr mainWindow)
    {
        var result = new List<IntPtr>();
        EnumChildWindows(mainWindow, (child, _) =>
        {
            var className = new StringBuilder(64);
            if (GetClassName(child, className, className.Capacity) > 0 &&
                string.Equals(className.ToString(), "EXCEL7", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(child);
            }

            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static void TryReadWindow(
        IntPtr bookWindow,
        DateTime observedAtUtc,
        List<OfficeContextSnapshot> result,
        HashSet<string> seen)
    {
        object? native = null;
        object? appObject = null;
        object? workbookObject = null;
        object? selectedSheetsObject = null;
        object? activeSheetObject = null;

        try
        {
            var iid = IidDispatch;
            if (AccessibleObjectFromWindow(bookWindow, ObjidNativeOm, ref iid, out native) != 0 ||
                native is null)
            {
                return;
            }

            dynamic window = native;
            try
            {
                appObject = window.Application;
            }
            catch
            {
                appObject = null;
            }

            if (appObject is null)
            {
                return;
            }

            dynamic app = appObject;
            try
            {
                workbookObject = app.ActiveWorkbook;
            }
            catch
            {
                workbookObject = null;
            }

            if (workbookObject is null)
            {
                return;
            }

            dynamic workbook = workbookObject;
            var workbookName = SafeString(() => workbook.Name as string);
            var workbookFullName = SafeString(() => workbook.FullName as string);
            if (string.IsNullOrWhiteSpace(workbookName) && !string.IsNullOrWhiteSpace(workbookFullName))
            {
                workbookName = Path.GetFileName(workbookFullName) ?? string.Empty;
            }

            try
            {
                activeSheetObject = window.ActiveSheet;
            }
            catch
            {
                activeSheetObject = null;
            }

            var activeSheetName = ReadSheetName(activeSheetObject);

            var selected = new List<OfficeSheetInfo>();
            try
            {
                selectedSheetsObject = window.SelectedSheets;
                if (selectedSheetsObject is not null)
                {
                    dynamic sheets = selectedSheetsObject;
                    var count = Convert.ToInt32(sheets.Count);
                    for (var index = 1; index <= count; index++)
                    {
                        object? sheetObject = null;
                        try
                        {
                            sheetObject = sheets.Item(index);
                            var name = ReadSheetName(sheetObject);
                            if (string.IsNullOrWhiteSpace(name))
                            {
                                continue;
                            }

                            selected.Add(new OfficeSheetInfo(name.Trim(), ReadPageCount(sheetObject)));
                        }
                        catch
                        {
                            // 某个表读取失败时继续读取其余选中表。
                        }
                        finally
                        {
                            ReleaseObject(sheetObject);
                        }
                    }
                }
            }
            catch
            {
                // SelectedSheets 在部分旧版本/受保护视图不可用；退回活动表。
            }

            if (selected.Count == 0 && !string.IsNullOrWhiteSpace(activeSheetName))
            {
                selected.Add(new OfficeSheetInfo(activeSheetName.Trim(), ReadPageCount(activeSheetObject)));
            }

            if (selected.Count == 0 && string.IsNullOrWhiteSpace(activeSheetName))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(activeSheetName))
            {
                activeSheetName = selected[0].Name;
            }

            if (string.IsNullOrWhiteSpace(workbookName) || string.IsNullOrWhiteSpace(activeSheetName))
            {
                return;
            }

            var key = (string.IsNullOrWhiteSpace(workbookFullName) ? workbookName : workbookFullName)
                      + "|" + activeSheetName;
            if (!seen.Add(key))
            {
                return;
            }

            result.Add(new OfficeContextSnapshot(
                observedAtUtc,
                workbookName.Trim(),
                workbookFullName.Trim(),
                activeSheetName.Trim(),
                "Excel.NativeWindow",
                selected));
        }
        catch
        {
            // COM 正忙、窗口切换或受保护视图时失败；属于预期情况，下一次轮询重试。
        }
        finally
        {
            ReleaseObject(activeSheetObject);
            ReleaseObject(selectedSheetsObject);
            ReleaseObject(workbookObject);
            ReleaseObject(appObject);
            ReleaseObject(native);
        }
    }

    private static string ReadSheetName(object? sheetObject)
    {
        if (sheetObject is null)
        {
            return string.Empty;
        }

        try
        {
            dynamic sheet = sheetObject;
            return sheet.Name as string ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static int ReadPageCount(object? sheetObject)
    {
        if (sheetObject is null)
        {
            return 0;
        }

        try
        {
            dynamic sheet = sheetObject;
            dynamic pages = sheet.PageSetup.Pages;
            var count = Convert.ToInt32(pages.Count);
            return Math.Clamp(count, 1, 10000);
        }
        catch
        {
            // 打印区域至少会输出一页；读取失败时按 1 页兜底，后续以打印队列页数优先。
            return 1;
        }
    }

    private static string SafeString(Func<string?> read)
    {
        try
        {
            return read() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void ReleaseObject(object? value)
    {
        try
        {
            if (value is not null && Marshal.IsComObject(value))
            {
                Marshal.ReleaseComObject(value);
            }
        }
        catch
        {
        }
    }
}
