using System.Runtime.InteropServices;
using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Interop;

namespace LabelPrintCounter.Windows.Printing;

/// <summary>
/// 为“正在打印的本地打印机”做 15ms 级轻量采样，只记录每个任务的页数/已打印/份数峰值。
/// 目的：WPS 多份任务在最后 100ms 集中刷新页数并立刻离开队列；主监控循环还要遍历网络打印机和写库，
/// 60ms 目标间隔实际常被拉长，容易只采到 786/800 甚至 35/50。这个采样线程不写库、不做模板识别，
/// 只在后台把峰值交给主流程补齐。
/// </summary>
internal sealed class FastJobPagePeakTracker : IJobPagePeakSource
{
    private const int PollIntervalMs = 15;
    private static readonly TimeSpan PeakLifetime = TimeSpan.FromMinutes(15);

    private readonly object _gate = new();
    private readonly Dictionary<string, Peak> _peaks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _trackedPrinters = new(StringComparer.OrdinalIgnoreCase);
    private Thread? _thread;
    private bool _started;

    public void UpdateTrackedPrinters(IEnumerable<(string PrinterName, string PortName)> printers)
    {
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (printerName, portName) in printers)
        {
            if (IsLocalFastPrinter(printerName, portName))
            {
                active.Add(printerName);
            }
        }

        lock (_gate)
        {
            _trackedPrinters.Clear();
            foreach (var printer in active)
            {
                _trackedPrinters.Add(printer);
            }

            if (!_started && active.Count > 0)
            {
                _started = true;
                _thread = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "LabelPrintCounter.FastPagePeak",
                };
                _thread.Start();
            }

            Monitor.PulseAll(_gate);
        }
    }

    public bool TryGetJobPeak(
        string printerName,
        int jobId,
        DateTime? submittedAtUtc,
        out int totalPages,
        out int pagesPrinted,
        out int copies)
    {
        totalPages = 0;
        pagesPrinted = 0;
        copies = 1;
        if (string.IsNullOrWhiteSpace(printerName) || jobId <= 0)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        lock (_gate)
        {
            var matches = _peaks.Values
                .Where(p => p.JobId == jobId &&
                            JobIdentity.PrinterEquals(p.PrinterName, printerName) &&
                            now - p.LastSeenUtc <= PeakLifetime)
                .OrderByDescending(p => p.LastSeenUtc)
                .ToList();
            if (matches.Count == 0)
            {
                return false;
            }

            Peak? best = null;
            if (submittedAtUtc.HasValue)
            {
                best = matches.FirstOrDefault(p =>
                    p.SubmittedAtUtc.HasValue &&
                    Math.Abs((p.SubmittedAtUtc.Value - submittedAtUtc.Value).TotalSeconds) <= 10);
                if (best is null && matches.All(p => p.SubmittedAtUtc.HasValue))
                {
                    // 同一 JobId 的上一条任务峰值：提交时间对不上时不能借用，避免把旧任务页数算到新任务。
                    return false;
                }
            }

            best ??= matches[0];
            totalPages = best.TotalPages;
            pagesPrinted = best.PagesPrinted;
            copies = best.Copies;
            return true;
        }
    }

    private void Loop()
    {
        while (true)
        {
            string[] printers;
            lock (_gate)
            {
                while (_trackedPrinters.Count == 0)
                {
                    Monitor.Wait(_gate, 250);
                }

                printers = _trackedPrinters.ToArray();
            }

            foreach (var printer in printers)
            {
                try
                {
                    PollPrinter(printer);
                }
                catch
                {
                    // 单个打印机掉线/忙不影响其他打印机；下一轮继续。
                }
            }

            Thread.Sleep(PollIntervalMs);
        }
    }

    private void PollPrinter(string printerName)
    {
        if (!NativeMethods.OpenPrinter(printerName, out var handle, IntPtr.Zero))
        {
            return;
        }

        try
        {
            uint needed = 0;
            uint returned = 0;
            var ok = NativeMethods.EnumJobs(handle, 0, uint.MaxValue, 2, IntPtr.Zero, 0, out needed, out returned);
            if (!ok)
            {
                var error = Marshal.GetLastWin32Error();
                if (error != NativeMethods.ErrorInsufficientBuffer)
                {
                    return;
                }
            }

            if (needed == 0)
            {
                return;
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    ok = NativeMethods.EnumJobs(handle, 0, uint.MaxValue, 2, buffer, needed, out needed, out returned);
                    if (!ok)
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error == NativeMethods.ErrorInsufficientBuffer && attempt < 2 && needed > 0)
                        {
                            continue;
                        }

                        return;
                    }

                    var size = Marshal.SizeOf<JOB_INFO_2W>();
                    for (var i = 0; i < returned; i++)
                    {
                        var info = Marshal.PtrToStructure<JOB_INFO_2W>(IntPtr.Add(buffer, checked((int)i * size)));
                        RecordPeak(printerName, info);
                    }

                    return;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        finally
        {
            NativeMethods.ClosePrinter(handle);
        }
    }

    private void RecordPeak(string printerName, JOB_INFO_2W info)
    {
        if (info.JobId == 0)
        {
            return;
        }

        var submitted = info.Submitted.ToUtcOrNull();
        var copies = WinSpoolPrinterCollector.ReadJobCopies(info.pDevMode);
        var total = (int)Math.Min(info.TotalPages, int.MaxValue);
        var printed = (int)Math.Min(info.PagesPrinted, int.MaxValue);
        var now = DateTime.UtcNow;

        lock (_gate)
        {
            var key = $"{JobIdentity.NormalizePrinter(printerName)}|{info.JobId}|{submitted?.Ticks ?? 0}";
            if (!_peaks.TryGetValue(key, out var peak))
            {
                peak = new Peak
                {
                    PrinterName = printerName,
                    JobId = (int)info.JobId,
                    SubmittedAtUtc = submitted,
                };
                _peaks[key] = peak;
            }

            peak.TotalPages = Math.Max(peak.TotalPages, total);
            peak.PagesPrinted = Math.Max(peak.PagesPrinted, printed);
            peak.Copies = Math.Max(peak.Copies, copies);
            peak.LastSeenUtc = now;

            if (_peaks.Count > 2000)
            {
                foreach (var stale in _peaks.Where(p => now - p.Value.LastSeenUtc > PeakLifetime).Select(p => p.Key).ToList())
                {
                    _peaks.Remove(stale);
                }
            }
        }
    }

    /// <summary>本地队列才做高频采样；UNC/网络端口/传真可能阻塞或本就由服务器记录。</summary>
    internal static bool IsLocalFastPrinter(string printerName, string portName)
    {
        if (string.IsNullOrWhiteSpace(printerName) ||
            printerName.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        var port = portName ?? string.Empty;
        if (port.StartsWith(@"\\", StringComparison.Ordinal) ||
            port.Contains('.') ||
            port.StartsWith("WSD", StringComparison.OrdinalIgnoreCase) ||
            port.StartsWith("IP_", StringComparison.OrdinalIgnoreCase) ||
            port.StartsWith("SHRFAX", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private sealed class Peak
    {
        public string PrinterName { get; init; } = string.Empty;
        public int JobId { get; init; }
        public DateTime? SubmittedAtUtc { get; init; }
        public int TotalPages { get; set; }
        public int PagesPrinted { get; set; }
        public int Copies { get; set; } = 1;
        public DateTime LastSeenUtc { get; set; }
    }
}
