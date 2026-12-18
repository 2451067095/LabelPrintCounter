namespace LabelPrintCounter.Core.Models;

/// <summary>一次打印队列采集得到的打印机实时信息。</summary>
public sealed class PrinterSnapshot
{
    public string PrinterName { get; set; } = string.Empty;
    public string ServerName { get; set; } = string.Empty;
    public string PortName { get; set; } = string.Empty;
    public string DriverName { get; set; } = string.Empty;
    public string Comment { get; set; } = string.Empty;
    public uint StatusFlags { get; set; }
    public uint Attributes { get; set; }
    public bool IsDefault { get; set; }
    public bool IsLocal { get; set; }
    public bool IsNetwork { get; set; }
    public List<PrintJobSnapshot> Jobs { get; set; } = new();
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }

    public bool IsOffline => PrinterStatusFlags.IsOffline(StatusFlags);
    public bool IsPaperOut => PrinterStatusFlags.IsPaperOut(StatusFlags);
    public bool IsPaused => PrinterStatusFlags.IsPaused(StatusFlags);
    public bool IsError => PrinterStatusFlags.IsError(StatusFlags);
    public string StatusSummary => PrintStatusFormatter.DescribePrinterStatus(StatusFlags);
}

/// <summary>从 EnumJobs(JOB_INFO_2) 读取到的单个任务快照。</summary>
public sealed class PrintJobSnapshot
{
    public string PrinterName { get; set; } = string.Empty;
    public int JobId { get; set; }
    public string DocumentName { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public string DataType { get; set; } = string.Empty;
    public string PrintProcessor { get; set; } = string.Empty;
    public string DriverName { get; set; } = string.Empty;
    public string PortName { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public uint StatusFlags { get; set; }
    public int TotalPages { get; set; }
    public int PagesPrinted { get; set; }
    /// <summary>打印任务 DEVMODE 中记录的份数（dmCopies）；驱动/应用未设置时为 1。</summary>
    public int Copies { get; set; } = 1;
    public int Position { get; set; }
    public long SizeBytes { get; set; }
    public DateTime? SubmittedAtUtc { get; set; }
}

/// <summary>print_jobs 主表的领域模型。</summary>
public sealed class PrintJobRecord
{
    public long Id { get; set; }
    public string JobKey { get; set; } = string.Empty;
    public string PrinterName { get; set; } = string.Empty;
    public int JobId { get; set; }
    public string DocumentName { get; set; } = string.Empty;
    /// <summary>自动识别（Excel/WPS 当前活动工作表）或人工修正的标签模板/工作表名；空表示未识别。</summary>
    public string TemplateName { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public DateTime? SubmittedAtUtc { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastUpdatedUtc { get; set; }
    public DateTime? DisappearedAtUtc { get; set; }
    public DateTime? EndedAtUtc { get; set; }
    public int TotalPages { get; set; }
    public int PagesPrinted { get; set; }
    public int PagesPrintedPeak { get; set; }
    /// <summary>队列 DEVMODE 记录的打印份数（dmCopies，>=1）；仅内存跟踪，不持久化。</summary>
    public int Copies { get; set; } = 1;
    /// <summary>模板识别给出的每份预计页数（0=未知）；仅内存跟踪，用于判断份数是否已展开进 TotalPages。</summary>
    public int TemplateExpectedPages { get; set; }
    public JobLifecycleState Status { get; set; }
    public bool IsTerminal { get; set; }
    public uint LastJobStatusFlags { get; set; }
    public uint LastPrinterStatusFlags { get; set; }
    public long JobSizeBytes { get; set; }
    public string PortName { get; set; } = string.Empty;
    public string DriverName { get; set; } = string.Empty;
    public string Comment { get; set; } = string.Empty;
    public string Category { get; set; } = DisplayText.DefaultCategory;
    public CategorySource CategorySource { get; set; } = CategorySource.Default;
    public int RegisteredQuantity { get; set; }
    public QuantitySource QuantitySource { get; set; } = QuantitySource.Unknown;
    public QuantityConfidence QuantityConfidence { get; set; } = QuantityConfidence.Pending;
    public bool NeedsReview { get; set; }
    public bool IsReprint { get; set; }
    public long? ReprintOfJobId { get; set; }
    public bool HadInterruption { get; set; }
    public bool Recovered { get; set; }
    public bool DeletingSeen { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public JobRecordSource Source { get; set; } = JobRecordSource.Spooler;
    public EventLogOutcome EventLogOutcome { get; set; } = EventLogOutcome.None;
    public int? EventLogPages { get; set; }
    public DateTime? EventLogEventTimeUtc { get; set; }
    public long? EventLogRecordId { get; set; }

    public bool QuantityNeedsConfirmation =>
        QuantityConfidence != QuantityConfidence.Confirmed || NeedsReview;
}

/// <summary>print_events 事件表的领域模型。</summary>
public sealed class PrintEventRecord
{
    public long Id { get; set; }
    public long? JobDbId { get; set; }
    public string JobKey { get; set; } = string.Empty;
    public string PrinterName { get; set; } = string.Empty;
    public int? JobId { get; set; }
    public string DocumentName { get; set; } = string.Empty;
    public PrintEventType EventType { get; set; }
    public DateTime EventTimeUtc { get; set; }
    public string ErrorCode { get; set; } = string.Empty;
    public string ErrorDescription { get; set; } = string.Empty;
    public int? Pages { get; set; }
    public string Notes { get; set; } = string.Empty;
    public EventSource Source { get; set; } = EventSource.Spooler;
    public string? SourceEventKey { get; set; }
    public DateTime RecordedAtUtc { get; set; }

    public bool IsAnomaly => EventKinds.IsAnomaly(EventType);
}

public static class EventKinds
{
    /// <summary>GUI “异常记录”与通知采用的异常事件集合。</summary>
    public static bool IsAnomaly(PrintEventType type) => type is
        PrintEventType.PaperOut or
        PrintEventType.Offline or
        PrintEventType.Blocked or
        PrintEventType.Error or
        PrintEventType.UserIntervention or
        PrintEventType.Deleting or
        PrintEventType.Cancelled or
        PrintEventType.Deleted or
        PrintEventType.PartiallyPrinted or
        PrintEventType.Failed or
        PrintEventType.NotPrinted or
        PrintEventType.PendingConfirmation or
        PrintEventType.Reprint;
}

public sealed class CategoryRule
{
    public long Id { get; set; }
    public string Category { get; set; } = string.Empty;
    public string Keyword { get; set; } = string.Empty;
    public int Priority { get; set; } = 100;
    public bool Enabled { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class AuditLogRecord
{
    public long Id { get; set; }
    public long JobDbId { get; set; }
    public string JobKey { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string FieldName { get; set; } = string.Empty;
    public string OldValue { get; set; } = string.Empty;
    public string NewValue { get; set; } = string.Empty;
    public string OperatorName { get; set; } = string.Empty;
    public DateTime OperatedAtUtc { get; set; }
    public string Notes { get; set; } = string.Empty;
}

public sealed class JobQuery
{
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public string? PrinterName { get; set; }
    public string? Category { get; set; }
    public JobLifecycleState? Status { get; set; }
    public string? Search { get; set; }
    public bool IncludeActive { get; set; }
    public bool OnlyNeedsReview { get; set; }
    public int Limit { get; set; } = 5000;
}

public sealed class EventQuery
{
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public string? PrinterName { get; set; }
    public PrintEventType? EventType { get; set; }
    public string? Search { get; set; }
    public bool OnlyAnomalies { get; set; } = true;
    public long? JobDbId { get; set; }
    public int Limit { get; set; } = 5000;
}

public sealed class JobStatisticsSummary
{
    public int JobCount { get; set; }
    public int RegisteredQuantity { get; set; }
    public int TotalPages { get; set; }
    public int CompletedCount { get; set; }
    public int CompletedAfterRecoveryCount { get; set; }
    public int CancelledCount { get; set; }
    public int FailedCount { get; set; }
    public int NotPrintedCount { get; set; }
    public int PartiallyPrintedCount { get; set; }
    public int PendingConfirmationCount { get; set; }
    public int NeedsReviewCount { get; set; }
    public int CompletedLikeCount => CompletedCount + CompletedAfterRecoveryCount;
    public int AbnormalCount => CancelledCount + FailedCount + NotPrintedCount + PartiallyPrintedCount + PendingConfirmationCount;
}

public sealed class CategoryStat
{
    public string Category { get; set; } = DisplayText.DefaultCategory;
    public int JobCount { get; set; }
    public int RegisteredQuantity { get; set; }
    public int TotalPages { get; set; }
    public int CompletedCount { get; set; }
}

public sealed class PrinterStat
{
    public string PrinterName { get; set; } = string.Empty;
    public int JobCount { get; set; }
    public int RegisteredQuantity { get; set; }
    public int CompletedCount { get; set; }
    public int CancelledCount { get; set; }
    public int FailedCount { get; set; }
    public int NotPrintedCount { get; set; }
    public int PartiallyPrintedCount { get; set; }
    public int PendingConfirmationCount { get; set; }
    public int AbnormalCount => CancelledCount + FailedCount + NotPrintedCount + PartiallyPrintedCount + PendingConfirmationCount;
}

/// <summary>按标签/文档名汇总的打印数量（同一款标签多次任务合并统计）。</summary>
public sealed class LabelStat
{
    public string LabelName { get; set; } = string.Empty;
    public int JobCount { get; set; }
    public int RegisteredQuantity { get; set; }
    public int TotalPages { get; set; }
    public int CompletedCount { get; set; }
    public int AbnormalCount { get; set; }
    public DateTime? LastPrintedAtUtc { get; set; }
}
