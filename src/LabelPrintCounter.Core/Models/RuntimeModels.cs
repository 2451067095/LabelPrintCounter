namespace LabelPrintCounter.Core.Models;

/// <summary>轮询的打印机范围。MonitorAll=true 时忽略 PrinterNames。</summary>
public sealed class PrinterScope
{
    public bool MonitorAll { get; init; } = true;
    public IReadOnlyList<string> PrinterNames { get; init; } = Array.Empty<string>();

    public static PrinterScope All { get; } = new() { MonitorAll = true };
}

public sealed class CollectorFailure
{
    public string PrinterName { get; set; } = string.Empty;
    public int ErrorCode { get; set; }
    public string Message { get; set; } = string.Empty;
    public bool IsAccessDenied => ErrorCode == 5;

    public override string ToString() =>
        string.IsNullOrEmpty(PrinterName)
            ? $"[{ErrorCode}] {Message}"
            : $"打印机「{PrinterName}」：[{ErrorCode}] {Message}";
}

/// <summary>采集器一次运行的结果。</summary>
public sealed class PrinterCollectionResult
{
    public DateTime CollectedAtUtc { get; set; }
    public bool SpoolerReachable { get; set; } = true;
    public int ErrorCode { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
    public List<PrinterSnapshot> Printers { get; set; } = new();
    public List<CollectorFailure> Failures { get; set; } = new();
    public int DiscoveredPrinterCount { get; set; }
}

/// <summary>事件日志的单条已解析记录。</summary>
public sealed class PrintLogEvent
{
    public string LogName { get; set; } = string.Empty;
    public int EventId { get; set; }
    public long RecordId { get; set; }
    public DateTime TimeCreatedUtc { get; set; }
    public PrintLogEventRole Role { get; set; }
    public int? JobId { get; set; }
    public string DocumentName { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string PrinterName { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public string PortName { get; set; } = string.Empty;
    public long? SizeBytes { get; set; }
    public int? PagesPrinted { get; set; }
    public int? TotalPages { get; set; }
    /// <summary>事件 805（RenderJobDiag）中的打印份数；307 的 PagesPrinted 不包含份数。</summary>
    public int? Copies { get; set; }
    public string ErrorCode { get; set; } = string.Empty;
    public string ErrorDescription { get; set; } = string.Empty;
}

public sealed class EventLogHealth
{
    public string LogName { get; set; } = string.Empty;
    public bool Exists { get; set; }
    public bool Enabled { get; set; }
    public bool Accessible { get; set; }
    public bool IsAdministrator { get; set; }
    public bool PolicyAllowsJobTitles { get; set; }
    public string Message { get; set; } = string.Empty;
    public string ReadError { get; set; } = string.Empty;
    public DateTime CheckedAtUtc { get; set; }
}

public sealed class EventLogReadRequest
{
    public EventLogProfile Profile { get; init; } = new();
    public Dictionary<string, EventLogWatermark> Watermarks { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime CycleTimeUtc { get; init; }
    public DateTime InitialStartUtc { get; init; }
    public int MaxEvents { get; init; } = 2000;
    public bool IncludeFailureLog { get; init; } = true;
}

public sealed class EventLogReadResult
{
    public List<PrintLogEvent> Events { get; set; } = new();
    /// <summary>读取完成后应有的完整水位（包含未变化的日志）。</summary>
    public Dictionary<string, EventLogWatermark> Watermarks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<EventLogHealth> Logs { get; set; } = new();
}

public sealed class EventLogEnableResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class MonitorIssue
{
    public MonitorIssueSeverity Severity { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string SuggestedAction { get; set; } = string.Empty;
}

/// <summary>监控引擎向界面暴露的健康状态快照。</summary>
public sealed class MonitorHealth
{
    public bool IsInitialized { get; set; }
    public DateTime? LastCycleAtUtc { get; set; }
    public DateTime? LastSuccessfulCycleAtUtc { get; set; }
    public string LastError { get; set; } = string.Empty;
    public bool QueueAccessOk { get; set; } = true;
    public string QueueError { get; set; } = string.Empty;
    public bool EventLogReadEnabled { get; set; }
    public DateTime? LastEventLogPollAtUtc { get; set; }
    public DateTime? LastOperationalReadUtc { get; set; }
    public long CompletedLogCount { get; set; }
    public long RenderingLogCount { get; set; }
    public long FailedLogCount { get; set; }
    public DateTime? LastEventConsumedAtUtc { get; set; }
    public List<MonitorIssue> Issues { get; set; } = new();
    public List<CollectorFailure> CollectorFailures { get; set; } = new();
    public List<EventLogHealth> EventLogs { get; set; } = new();
    public int ActiveJobCount { get; set; }
    public int MonitoredPrinterCount { get; set; }
    public int LastCycleNewEvents { get; set; }
}

public sealed class NotificationMessage
{
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public NotificationSeverity Severity { get; set; } = NotificationSeverity.Info;
    public PrintEventType EventType { get; set; }
    public string PrinterName { get; set; } = string.Empty;
    public string DocumentName { get; set; } = string.Empty;
    public long? JobDbId { get; set; }
    public DateTime TimestampUtc { get; set; }
}
