using System.ComponentModel;
using System.Runtime.InteropServices;
using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Interop;

namespace LabelPrintCounter.Windows.Printing;

/// <summary>
/// Windows Print Spooler 采集器。使用 EnumPrinters（发现）、OpenPrinter + GetPrinter（实时状态）
/// 与 EnumJobs(Level=2, JOB_INFO_2)（任务队列）。所有结构体/函数出处见 README。
/// </summary>
public sealed class WinSpoolPrinterCollector : IPrinterCollector, IJobPagePeakSource, IRuntimeCacheClearable
{
    private readonly FastJobPagePeakTracker _peakTracker = new();
    private readonly object _enumerationGate = new();
    private readonly Dictionary<string, DateTime> _lastJobSeenAtUtc = new(StringComparer.OrdinalIgnoreCase);
    private List<PrinterBasicInfo>? _cachedPrinters;
    private DateTime _cachedPrintersAtUtc = DateTime.MinValue;
    private DateTime _lastCollectAtUtc = DateTime.MinValue;
    private long _collectSequence;

    public Task<PrinterCollectionResult> CollectAsync(PrinterScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return Task.Run(() => CollectCore(scope, cancellationToken), cancellationToken);
    }

    public Task<PrinterCollectionResult> DiscoverAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => DiscoverCore(cancellationToken), cancellationToken);
    }

    public void ClearRuntimeCaches()
    {
        lock (_enumerationGate)
        {
            _cachedPrinters = null;
            _cachedPrintersAtUtc = DateTime.MinValue;
        }

        _lastCollectAtUtc = DateTime.MinValue;
    }

    private static PrinterCollectionResult DiscoverCore(CancellationToken cancellationToken)
    {
        var result = new PrinterCollectionResult { CollectedAtUtc = DateTime.UtcNow };
        var all = EnumerateAllPrinters();
        if (!all.Success)
        {
            result.SpoolerReachable = false;
            result.ErrorCode = all.ErrorCode;
            result.ErrorMessage = all.ErrorMessage;
            return result;
        }

        result.DiscoveredPrinterCount = all.Printers.Count;
        var defaultPrinter = GetDefaultPrinterName();
        foreach (var info in all.Printers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Printers.Add(ToSnapshot(info, defaultPrinter, new List<PrintJobSnapshot>()));
        }

        return result;
    }

    private PrinterCollectionResult CollectCore(PrinterScope scope, CancellationToken cancellationToken)
    {
        var result = new PrinterCollectionResult { CollectedAtUtc = DateTime.UtcNow };
        var all = EnumerateAllPrintersCached();
        if (!all.Success)
        {
            result.SpoolerReachable = false;
            result.ErrorCode = all.ErrorCode;
            result.ErrorMessage = all.ErrorMessage;
            return result;
        }

        result.DiscoveredPrinterCount = all.Printers.Count;
        var defaultPrinter = GetDefaultPrinterName();

        List<PrinterBasicInfo> selected;
        if (scope.MonitorAll)
        {
            selected = all.Printers;
        }
        else
        {
            selected = new List<PrinterBasicInfo>();
            var byName = all.Printers
                .GroupBy(p => JobIdentity.NormalizePrinter(p.PrinterName))
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            foreach (var requested in scope.PrinterNames
                         .Where(n => !string.IsNullOrWhiteSpace(n))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (byName.TryGetValue(JobIdentity.NormalizePrinter(requested), out var info))
                {
                    selected.Add(info);
                }
                else
                {
                    result.Failures.Add(new CollectorFailure
                    {
                        PrinterName = requested,
                        ErrorCode = NativeMethods.ErrorInvalidPrinterName,
                        Message = "未找到该打印机（可能已删除、断开或当前用户不可见）。",
                    });
                }
            }
        }

        // 高频轮询（有活动任务时 80ms）下，空闲的**网络**打印机不需要每轮都 OpenPrinter/EnumJobs：
        // 它们往往比本地 USB 标签机慢，且空队列时只会徒增 Spooler RPC 与 UI 卡顿。
        // 本地打印机始终每轮采集；网络打印机若最近 60 秒出现过任务也始终采集；其余网络打印机每 5 轮补采一次。
        // 空闲时每轮采集；发现延迟还取决于驱动调用耗时。
        var nowUtc = DateTime.UtcNow;
        var fastPass = _lastCollectAtUtc != DateTime.MinValue &&
                       (nowUtc - _lastCollectAtUtc).TotalMilliseconds < 120;
        _lastCollectAtUtc = nowUtc;
        var pollAll = !fastPass || Interlocked.Increment(ref _collectSequence) % 5 == 0;

        foreach (var basic in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalized = JobIdentity.NormalizePrinter(basic.PrinterName);
            var isNetwork = basic.PrinterName.StartsWith(@"\\", StringComparison.Ordinal) ||
                            basic.PortName.StartsWith(@"\\", StringComparison.Ordinal);
            var recentlyActive = _lastJobSeenAtUtc.TryGetValue(normalized, out var seenAt) &&
                                 nowUtc - seenAt <= TimeSpan.FromSeconds(60);
            if (!pollAll && isNetwork && !recentlyActive)
            {
                continue;
            }

            IntPtr handle = IntPtr.Zero;
            try
            {
                if (!NativeMethods.OpenPrinter(basic.PrinterName, out handle, IntPtr.Zero))
                {
                    var error = Marshal.GetLastWin32Error();
                    throw new Win32Exception(error);
                }

                var fresh = ReadPrinterInfo(handle);
                var freshBasic = FromNative(fresh);
                var printerName = string.IsNullOrWhiteSpace(freshBasic.PrinterName)
                    ? basic.PrinterName
                    : freshBasic.PrinterName;
                var jobs = ReadJobs(handle, printerName, freshBasic.PortName);
                if (jobs.Count > 0)
                {
                    _lastJobSeenAtUtc[normalized] = DateTime.UtcNow;
                }

                result.Printers.Add(ToSnapshot(freshBasic, defaultPrinter, jobs));
            }
            catch (Win32Exception ex)
            {
                result.Failures.Add(new CollectorFailure
                {
                    PrinterName = basic.PrinterName,
                    ErrorCode = ex.NativeErrorCode,
                    Message = ex.Message,
                });
            }
            finally
            {
                if (handle != IntPtr.Zero)
                {
                    NativeMethods.ClosePrinter(handle);
                }
            }
        }

        _peakTracker.UpdateTrackedPrinters(result.Printers
            .Where(p => p.Jobs.Count > 0)
            .Select(p => (p.PrinterName, p.PortName))
            .ToList());
        ApplyFastPagePeaks(result.Printers);
        return result;
    }

    public bool TryGetJobPeak(
        string printerName,
        int jobId,
        DateTime? submittedAtUtc,
        out int totalPages,
        out int pagesPrinted,
        out int copies)
    {
        return _peakTracker.TryGetJobPeak(printerName, jobId, submittedAtUtc, out totalPages, out pagesPrinted, out copies);
    }

    private void ApplyFastPagePeaks(List<PrinterSnapshot> printers)
    {
        foreach (var printer in printers)
        {
            foreach (var job in printer.Jobs)
            {
                if (!_peakTracker.TryGetJobPeak(printer.PrinterName, job.JobId, job.SubmittedAtUtc,
                        out var totalPages, out var pagesPrinted, out var copies))
                {
                    continue;
                }

                job.TotalPages = Math.Max(job.TotalPages, totalPages);
                job.PagesPrinted = Math.Max(job.PagesPrinted, pagesPrinted);
                if (copies > 1)
                {
                    job.Copies = Math.Max(job.Copies, copies);
                }
            }
        }
    }

    // ------------------------------------------------------------------
    // P/Invoke 包装
    // ------------------------------------------------------------------

    private PrinterEnumerationResult EnumerateAllPrintersCached()
    {
        lock (_enumerationGate)
        {
            if (_cachedPrinters is not null &&
                DateTime.UtcNow - _cachedPrintersAtUtc < TimeSpan.FromSeconds(5))
            {
                return PrinterEnumerationResult.Ok(_cachedPrinters);
            }
        }

        var fresh = EnumerateAllPrinters();
        if (fresh.Success)
        {
            lock (_enumerationGate)
            {
                _cachedPrinters = fresh.Printers;
                _cachedPrintersAtUtc = DateTime.UtcNow;
            }
        }

        return fresh;
    }

    private static PrinterEnumerationResult EnumerateAllPrinters()
    {
        const uint flags = NativeMethods.PrinterEnumLocal | NativeMethods.PrinterEnumConnections;
        uint needed = 0;
        uint returned = 0;
        var ok = NativeMethods.EnumPrinters(flags, null, 2, IntPtr.Zero, 0, out needed, out returned);
        if (!ok)
        {
            var error = Marshal.GetLastWin32Error();
            if (error != NativeMethods.ErrorInsufficientBuffer || needed == 0)
            {
                return PrinterEnumerationResult.Failed(error);
            }
        }

        if (needed == 0)
        {
            return PrinterEnumerationResult.Ok(new List<PrinterBasicInfo>());
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                ok = NativeMethods.EnumPrinters(flags, null, 2, buffer, needed, out needed, out returned);
                if (!ok)
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == NativeMethods.ErrorInsufficientBuffer && attempt < 2 && needed > 0)
                    {
                        continue;
                    }

                    return PrinterEnumerationResult.Failed(error);
                }

                var list = new List<PrinterBasicInfo>((int)returned);
                var size = Marshal.SizeOf<PRINTER_INFO_2W>();
                for (var i = 0; i < returned; i++)
                {
                    var pointer = IntPtr.Add(buffer, checked((int)i * size));
                    var info = Marshal.PtrToStructure<PRINTER_INFO_2W>(pointer);
                    list.Add(FromNative(info));
                }

                return PrinterEnumerationResult.Ok(list);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return PrinterEnumerationResult.Failed(NativeMethods.ErrorInsufficientBuffer);
    }

    private static PRINTER_INFO_2W ReadPrinterInfo(IntPtr hPrinter)
    {
        uint needed = 0;
        var ok = NativeMethods.GetPrinter(hPrinter, 2, IntPtr.Zero, 0, out needed);
        if (!ok)
        {
            var error = Marshal.GetLastWin32Error();
            if (error != NativeMethods.ErrorInsufficientBuffer)
            {
                throw new Win32Exception(error);
            }
        }

        if (needed == 0)
        {
            throw new Win32Exception(NativeMethods.ErrorInsufficientBuffer, "GetPrinter 未返回缓冲区大小。");
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                ok = NativeMethods.GetPrinter(hPrinter, 2, buffer, needed, out needed);
                if (!ok)
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == NativeMethods.ErrorInsufficientBuffer && attempt < 2 && needed > 0)
                    {
                        continue;
                    }

                    throw new Win32Exception(error);
                }

                return Marshal.PtrToStructure<PRINTER_INFO_2W>(buffer);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        throw new Win32Exception(NativeMethods.ErrorInsufficientBuffer, "GetPrinter 缓冲区在重试后仍然不足。");
    }

    private static List<PrintJobSnapshot> ReadJobs(IntPtr hPrinter, string printerName, string portName)
    {
        uint needed = 0;
        uint returned = 0;
        var ok = NativeMethods.EnumJobs(hPrinter, 0, uint.MaxValue, 2, IntPtr.Zero, 0, out needed, out returned);
        if (!ok)
        {
            var error = Marshal.GetLastWin32Error();
            if (error != NativeMethods.ErrorInsufficientBuffer)
            {
                throw new Win32Exception(error);
            }
        }

        if (needed == 0)
        {
            return new List<PrintJobSnapshot>();
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                ok = NativeMethods.EnumJobs(hPrinter, 0, uint.MaxValue, 2, buffer, needed, out needed, out returned);
                if (!ok)
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == NativeMethods.ErrorInsufficientBuffer && attempt < 3 && needed > 0)
                    {
                        continue;
                    }

                    throw new Win32Exception(error);
                }

                var jobs = new List<PrintJobSnapshot>((int)returned);
                var size = Marshal.SizeOf<JOB_INFO_2W>();
                for (var i = 0; i < returned; i++)
                {
                    var pointer = IntPtr.Add(buffer, checked((int)i * size));
                    var info = Marshal.PtrToStructure<JOB_INFO_2W>(pointer);
                    jobs.Add(ToJobSnapshot(info, printerName, portName));
                }

                return jobs;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        throw new Win32Exception(NativeMethods.ErrorInsufficientBuffer, "EnumJobs 缓冲区在重试后仍然不足。");
    }

    private static string? GetDefaultPrinterName()
    {
        uint size = 0;
        var ok = NativeMethods.GetDefaultPrinter(IntPtr.Zero, ref size);
        if (!ok)
        {
            var error = Marshal.GetLastWin32Error();
            if (error != NativeMethods.ErrorInsufficientBuffer || size == 0)
            {
                return null;
            }
        }

        var buffer = Marshal.AllocHGlobal(checked((int)size * sizeof(char)));
        try
        {
            uint length = size;
            if (!NativeMethods.GetDefaultPrinter(buffer, ref length))
            {
                return null;
            }

            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ------------------------------------------------------------------
    // 结构体转换
    // ------------------------------------------------------------------

    private static PrinterBasicInfo FromNative(PRINTER_INFO_2W info) => new()
    {
        ServerName = info.pServerName ?? string.Empty,
        PrinterName = info.pPrinterName ?? string.Empty,
        PortName = info.pPortName ?? string.Empty,
        DriverName = info.pDriverName ?? string.Empty,
        Comment = info.pComment ?? string.Empty,
        Location = info.pLocation ?? string.Empty,
        Attributes = info.Attributes,
        Status = info.Status,
        JobCount = info.cJobs,
    };

    private static PrinterSnapshot ToSnapshot(
        PrinterBasicInfo info,
        string? defaultPrinter,
        List<PrintJobSnapshot> jobs)
    {
        var isLocal = (info.Attributes & PrinterStatusFlags.AttributeLocal) != 0;
        var isNetwork = (info.Attributes & PrinterStatusFlags.AttributeNetwork) != 0;
        return new PrinterSnapshot
        {
            PrinterName = info.PrinterName,
            ServerName = info.ServerName,
            PortName = info.PortName,
            DriverName = info.DriverName,
            Comment = info.Comment,
            StatusFlags = info.Status,
            Attributes = info.Attributes,
            IsDefault = !string.IsNullOrWhiteSpace(defaultPrinter) &&
                        string.Equals(defaultPrinter.Trim(), info.PrinterName.Trim(), StringComparison.OrdinalIgnoreCase),
            IsLocal = isLocal,
            IsNetwork = isNetwork,
            Jobs = jobs,
        };
    }

    private static PrinterSnapshot ToSnapshot(
        PRINTER_INFO_2W info,
        string? defaultPrinter,
        List<PrintJobSnapshot> jobs)
    {
        return ToSnapshot(FromNative(info), defaultPrinter, jobs);
    }

    private static PrintJobSnapshot ToJobSnapshot(JOB_INFO_2W info, string printerName, string portName)
    {
        return new PrintJobSnapshot
        {
            PrinterName = printerName,
            JobId = checked((int)Math.Min(info.JobId, int.MaxValue)),
            DocumentName = info.pDocument ?? string.Empty,
            UserName = info.pUserName ?? string.Empty,
            MachineName = info.pMachineName ?? string.Empty,
            DataType = info.pDatatype ?? string.Empty,
            PrintProcessor = info.pPrintProcessor ?? string.Empty,
            DriverName = info.pDriverName ?? string.Empty,
            PortName = portName ?? string.Empty,
            StatusText = info.pStatus ?? string.Empty,
            StatusFlags = info.Status,
            TotalPages = (int)Math.Min(info.TotalPages, int.MaxValue),
            PagesPrinted = (int)Math.Min(info.PagesPrinted, int.MaxValue),
            Copies = ReadJobCopies(info.pDevMode),
            Position = (int)Math.Min(info.Position, int.MaxValue),
            SizeBytes = info.Size,
            SubmittedAtUtc = info.Submitted.ToUtcOrNull(),
        };
    }

    /// <summary>
    /// 从 JOB_INFO_2.pDevMode 读取 DEVMODEW.dmCopies（偏移：dmSize=68，dmCopies=86）。
    /// 某些应用/驱动把“份数”放在 DEVMODE 而不是把副本展开成 TotalPages；此时队列页数只反映每份页数。
    /// 读取必须谨慎：指针为空、dmSize 不合理或份数非法时一律回退为 1，避免误把单份任务放大。
    /// dmCopies 是 signed short，合法上限 32767；旧版只接受 ≤9999，员工单批 10000–32767 份时会被误当成 1 份，
    /// 这是“高份数统计不准”的直接原因之一。>32767 的份数 DEVMODE 无法表达，需依赖展开页数/805 事件。
    /// </summary>
    internal static int ReadJobCopies(IntPtr devMode)
    {
        if (devMode == IntPtr.Zero)
        {
            return 1;
        }

        try
        {
            var dmSize = Marshal.ReadInt16(devMode, 68);
            if (dmSize < 88 || dmSize > 8192)
            {
                return 1;
            }

            var copies = Marshal.ReadInt16(devMode, 86);
            return copies is > 1 and <= short.MaxValue ? copies : 1;
        }
        catch
        {
            return 1;
        }
    }

    private sealed class PrinterBasicInfo
    {
        public string ServerName { get; init; } = string.Empty;
        public string PrinterName { get; init; } = string.Empty;
        public string PortName { get; init; } = string.Empty;
        public string DriverName { get; init; } = string.Empty;
        public string Comment { get; init; } = string.Empty;
        public string Location { get; init; } = string.Empty;
        public uint Status { get; init; }
        public uint Attributes { get; init; }
        public uint JobCount { get; init; }
    }

    private sealed class PrinterEnumerationResult
    {
        public bool Success { get; private init; }
        public int ErrorCode { get; private init; }
        public string ErrorMessage { get; private init; } = string.Empty;
        public List<PrinterBasicInfo> Printers { get; private init; } = new();

        public static PrinterEnumerationResult Ok(List<PrinterBasicInfo> printers) => new()
        {
            Success = true,
            Printers = printers,
        };

        public static PrinterEnumerationResult Failed(int errorCode)
        {
            var message = new Win32Exception(errorCode).Message;
            return new PrinterEnumerationResult
            {
                Success = false,
                ErrorCode = errorCode,
                ErrorMessage = string.IsNullOrWhiteSpace(message) ? $"Win32 错误 {errorCode}" : message,
            };
        }
    }
}
