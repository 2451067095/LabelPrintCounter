namespace LabelPrintCounter.Core.Models;

/// <summary>打印任务生命周期状态。</summary>
public enum JobLifecycleState
{
    Discovered,
    Queued,
    Printing,
    Paused,
    PaperOut,
    Offline,
    Blocked,
    Error,
    UserIntervention,
    Deleting,
    Cancelled,
    PartiallyPrinted,
    Completed,
    CompletedAfterRecovery,
    Failed,
    NotPrinted,
    PendingConfirmation,
}

/// <summary>任务/打印机事件类型。</summary>
public enum PrintEventType
{
    Created,
    Queued,
    Started,
    Paused,
    PaperOut,
    Offline,
    Blocked,
    Error,
    UserIntervention,
    Deleting,
    Cancelled,
    Deleted,
    PartiallyPrinted,
    Completed,
    Failed,
    NotPrinted,
    Recovered,
    Reprint,
    PendingConfirmation,
    ManualCorrection,
    EventLogSupplement,
}

/// <summary>登记数量的来源。</summary>
public enum QuantitySource
{
    Unknown,
    ActualPagesPrinted,
    TotalPagesEstimate,
    EventLogPages,
    Manual,
}

/// <summary>登记数量的确认程度。</summary>
public enum QuantityConfidence
{
    Pending,
    Estimated,
    Confirmed,
}

/// <summary>任务主记录的来源。</summary>
public enum JobRecordSource
{
    Spooler,
    EventLog,
    AdminEventLog,
    Manual,
}

/// <summary>品类是由规则、默认值还是人工确定。</summary>
public enum CategorySource
{
    Default,
    Auto,
    Manual,
}

/// <summary>事件日志记录类型。</summary>
public enum PrintLogEventRole
{
    Unknown,
    Completed,
    Paused,
    Resumed,
    Deleted,
    Failed,
    Deleting,
    Spooling,
    Printing,
    Rendering,
}

public enum EventSource
{
    Spooler,
    EventLog,
    AdminEventLog,
    Manual,
}

/// <summary>事件日志给出的任务结局证据。</summary>
public enum EventLogOutcome
{
    None,
    Completed,
    Cancelled,
    Failed,
}

public enum MonitorIssueSeverity
{
    Info,
    Warning,
    Error,
}

public enum NotificationSeverity
{
    Info,
    Warning,
    Error,
}
