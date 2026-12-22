using System.Runtime.InteropServices;

namespace LabelPrintCounter.Windows.Office;

/// <summary>
/// 通过 COM 读取当前正在运行的 Excel / WPS 表格活动工作簿与活动工作表。
/// 只读取运行中的实例（GetActiveObject），不会启动新的 Office 进程，也不会修改文档。
/// 必须在 STA 线程调用；Office 自动化对象模型对 Excel 与 WPS 表格兼容。
/// </summary>
internal static class OfficeComContextReader
{
    // KET.Application = WPS 表格；Excel.Application = Microsoft Excel（或 WPS 的 Excel 兼容注册）。
    private static readonly string[] ProgramIds = { "KET.Application", "Excel.Application" };

    [DllImport("oleaut32.dll", PreserveSig = false, CharSet = CharSet.Unicode)]
    private static extern void GetActiveObject(
        ref Guid rclsid,
        IntPtr pvReserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object ppunk);

    [DllImport("ole32.dll", PreserveSig = false, CharSet = CharSet.Unicode)]
    private static extern void CLSIDFromProgID([MarshalAs(UnmanagedType.LPWStr)] string progId, out Guid clsid);

    public static IReadOnlyList<OfficeContextSnapshot> ReadActiveContexts(
        DateTime observedAtUtc,
        bool skipComWhenWpsBridgeActive = false)
    {
        var result = new List<OfficeContextSnapshot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 先读取真正的 Microsoft Excel 窗口（EXCEL7 原生对象）。同时安装 WPS 时，
        // Excel.Application 的 CLSID 可能被 WPS 占用，ROT 只能拿到 WPS，读不到 Excel 2016。
        var nativeCount = 0;
        foreach (var nativeSnapshot in ExcelNativeContextReader.ReadActiveContexts(observedAtUtc))
        {
            if (seen.Add(ContextKey(nativeSnapshot)))
            {
                result.Add(nativeSnapshot);
                nativeCount++;
            }
        }

        // 32 位 Excel + 64 位本程序，或本机 WPS 占用 Excel.Application COM 时，原生对象模型读不到；
        // 用 UIA 读取工作表标签兜底，确保 Excel 模板名同样能识别。原生读取成功时不再跑 UIA（UIA 跨进程较贵）。
        if (nativeCount == 0)
        {
            foreach (var uiSnapshot in ExcelUiContextReader.ReadActiveContexts(observedAtUtc))
            {
                if (seen.Add(ContextKey(uiSnapshot)))
                {
                    result.Add(uiSnapshot);
                }
            }
        }

        // WPS 内置桥接最近刚上报过上下文时，无需再每 500ms 调 KET.Application / Excel.Application COM：
        // 本机同时装 WPS 时 Excel.Application 的 CLSID 常被 WPS 占用，这两个 COM 调用既慢又读不到原生 Excel。
        if (skipComWhenWpsBridgeActive)
        {
            return result;
        }

        foreach (var programId in ProgramIds)
        {
            object? appObject = null;
            object? workbookObject = null;
            object? sheetObject = null;
            try
            {
                if (!TryGetActiveObject(programId, out appObject) || appObject is null)
                {
                    continue;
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
                    continue;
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
                    sheetObject = app.ActiveSheet;
                }
                catch
                {
                    sheetObject = null;
                }

                if (sheetObject is null)
                {
                    continue;
                }

                dynamic sheet = sheetObject;
                var sheetName = SafeString(() => sheet.Name as string);
                if (string.IsNullOrWhiteSpace(workbookName) || string.IsNullOrWhiteSpace(sheetName))
                {
                    continue;
                }

                var snapshot = new OfficeContextSnapshot(
                    observedAtUtc,
                    workbookName.Trim(),
                    workbookFullName.Trim(),
                    sheetName.Trim(),
                    programId);
                if (!seen.Add(ContextKey(snapshot)))
                {
                    continue;
                }

                result.Add(snapshot);
            }
            catch
            {
                // Excel/WPS 未运行、窗口未激活、COM 正忙或正在关闭时都会失败；属于预期情况，下一次轮询重试。
            }
            finally
            {
                ReleaseObject(sheetObject);
                ReleaseObject(workbookObject);
                ReleaseObject(appObject);
            }
        }

        return result;
    }

    private static string ContextKey(OfficeContextSnapshot snapshot) =>
        snapshot.WorkbookName + "|" + snapshot.ActiveSheetName;

    private static bool TryGetActiveObject(string programId, out object? appObject)
    {
        appObject = null;
        try
        {
            CLSIDFromProgID(programId, out var clsid);
            GetActiveObject(ref clsid, IntPtr.Zero, out var obj);
            appObject = obj;
            return appObject is not null;
        }
        catch
        {
            return false;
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
