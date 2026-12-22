using System.Diagnostics;
using System.Globalization;
using System.IO;
using LabelPrintCounter.Windows.Office;
using LabelPrintCounter.Windows.Services;
using LabelPrintCounter.Windows.WpsBridge;

namespace LabelPrintCounter.App.Services;

/// <summary>
/// 默认运行统计日志：不需要管理员权限、默认开启，每 60 秒向 logs\stats-YYYYMMDD.log 写入一行 [STATS]。
/// 内容：轮询次数、活动任务/打印机、写库次数、WPS/Office 上下文、CPU/工作集、日志/数据库/WAL/诊断临时文件大小。
/// 用于 5 万张/天现场判断“卡在采集、写库、Office 还是日志/缓存”；随日志一起按保留期清理并包含在诊断包中。
/// </summary>
public sealed class OperationalStatsLogger : IDisposable
{
    private readonly AppServices _services;
    private readonly FileLogger _logger;
    private readonly Timer _timer;
    private readonly DateTime _startedAtUtc = DateTime.UtcNow;
    private DateTime _lastSampleAtUtc = DateTime.UtcNow;
    private TimeSpan _lastCpuTime;
    private bool _disposed;

    public OperationalStatsLogger(AppServices services)
    {
        _services = services;
        StatsLogPath = Path.Combine(services.Paths.LogDirectory, "stats.log");
        _logger = new FileLogger(StatsLogPath);
        using (var process = Process.GetCurrentProcess())
        {
            _lastCpuTime = process.TotalProcessorTime;
        }

        // 启动约 8 秒后写第一行；之后每分钟一行。
        _timer = new Timer(_ => WriteSample(), null, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(60));
    }

    public string StatsLogPath { get; }

    public void WriteSample()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var now = DateTime.UtcNow;
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            var elapsedMs = Math.Max(1, (now - _lastSampleAtUtc).TotalMilliseconds);
            var cpuPercent = (cpu - _lastCpuTime).TotalMilliseconds / elapsedMs / Environment.ProcessorCount * 100d;
            _lastCpuTime = cpu;
            _lastSampleAtUtc = now;

            var health = _services.Monitor.GetHealthSnapshot();
            var bridge = _services.WpsBridge.GetStatus();
            var office = _services.OfficeContext.GetStatus();
            var metrics = LogCacheMetricsCollector.Collect(_services.Paths);
            var uptimeSeconds = (now - _startedAtUtc).TotalSeconds;
            var line = string.Format(
                CultureInfo.InvariantCulture,
                "uptime={0:F0}s cycles={1} activeJobs={2} monitoredPrinters={3} queueOk={4} activeWrites={5} printerWrites={6} " +
                "wpsContexts={7} officeSnapshots={8} cpu={9:F1}% ws={10:F0}MB managed={11:F0}MB " +
                "logs={12:F2}MB archives={13} db={14:F2}MB wal={15:F2}MB diagTemp={16:F2}MB",
                uptimeSeconds,
                _services.Monitor.CycleCount,
                health.ActiveJobCount,
                health.MonitoredPrinterCount,
                health.QueueAccessOk ? 1 : 0,
                _services.Monitor.ActivePersistCount,
                _services.Monitor.PrinterPersistCount,
                bridge.ContextsReceived,
                office.RecentSnapshots.Count,
                cpuPercent,
                process.WorkingSet64 / 1024d / 1024d,
                GC.GetTotalMemory(false) / 1024d / 1024d,
                metrics.LogsTotalMb,
                metrics.ArchiveCount,
                metrics.DatabaseMb,
                metrics.WalMb,
                metrics.DiagnosticsTempMb);
            _logger.Info("[STATS] " + line +
                $" readOkUtc={health.LastOperationalReadUtc:O} evt307={health.CompletedLogCount} evt805={health.RenderingLogCount} evt372={health.FailedLogCount}");
        }
        catch
        {
            // 统计日志失败不影响主流程。
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _timer.Dispose();
        }
        catch
        {
        }
    }
}
