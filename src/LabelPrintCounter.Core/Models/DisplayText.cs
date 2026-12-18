namespace LabelPrintCounter.Core.Models;

/// <summary>界面、CSV、Excel 与通知共用的中文显示文本。</summary>
public static class DisplayText
{
    public const string AppName = "标签打印记数";
    public const string CompanyName = "深圳市顺嘉印刷有限公司";
    public const string DefaultCategory = "未分类";

    public static string State(JobLifecycleState state) => state switch
    {
        JobLifecycleState.Discovered => "发现",
        JobLifecycleState.Queued => "排队中",
        JobLifecycleState.Printing => "打印中",
        JobLifecycleState.Paused => "已暂停",
        JobLifecycleState.PaperOut => "缺纸",
        JobLifecycleState.Offline => "离线",
        JobLifecycleState.Blocked => "阻塞",
        JobLifecycleState.Error => "错误",
        JobLifecycleState.UserIntervention => "需人工干预",
        JobLifecycleState.Deleting => "正在删除",
        JobLifecycleState.Cancelled => "已取消",
        JobLifecycleState.PartiallyPrinted => "部分打印",
        JobLifecycleState.Completed => "已完成",
        JobLifecycleState.CompletedAfterRecovery => "恢复后完成",
        JobLifecycleState.Failed => "失败",
        JobLifecycleState.NotPrinted => "未打印",
        JobLifecycleState.PendingConfirmation => "待确认",
        _ => state.ToString(),
    };

    public static string EventType(PrintEventType eventType) => eventType switch
    {
        PrintEventType.Created => "创建",
        PrintEventType.Queued => "排队",
        PrintEventType.Started => "开始打印",
        PrintEventType.Paused => "暂停",
        PrintEventType.PaperOut => "缺纸",
        PrintEventType.Offline => "离线",
        PrintEventType.Blocked => "阻塞",
        PrintEventType.Error => "错误",
        PrintEventType.UserIntervention => "需人工干预",
        PrintEventType.Deleting => "正在删除",
        PrintEventType.Cancelled => "取消",
        PrintEventType.Deleted => "删除",
        PrintEventType.PartiallyPrinted => "部分打印",
        PrintEventType.Completed => "完成",
        PrintEventType.Failed => "失败",
        PrintEventType.NotPrinted => "未打印",
        PrintEventType.Recovered => "恢复",
        PrintEventType.Reprint => "补打",
        PrintEventType.PendingConfirmation => "待确认",
        PrintEventType.ManualCorrection => "手工修正",
        PrintEventType.EventLogSupplement => "事件日志补录",
        _ => eventType.ToString(),
    };

    public static string QuantitySourceLabel(QuantitySource source) => source switch
    {
        QuantitySource.Unknown => "未知",
        QuantitySource.ActualPagesPrinted => "实际已打印页数",
        QuantitySource.TotalPagesEstimate => "按总页数估算",
        QuantitySource.EventLogPages => "事件日志页数",
        QuantitySource.Manual => "人工确认",
        _ => source.ToString(),
    };

    public static string QuantityConfidenceLabel(QuantityConfidence confidence) => confidence switch
    {
        QuantityConfidence.Pending => "待确认",
        QuantityConfidence.Estimated => "估算",
        QuantityConfidence.Confirmed => "已确认",
        _ => confidence.ToString(),
    };

    public static string QuantityShortTag(QuantityConfidence confidence) => confidence switch
    {
        QuantityConfidence.Pending => "待确认",
        QuantityConfidence.Estimated => "估算",
        _ => string.Empty,
    };

    public static string CategorySourceLabel(CategorySource source) => source switch
    {
        CategorySource.Default => "默认",
        CategorySource.Auto => "规则",
        CategorySource.Manual => "人工",
        _ => source.ToString(),
    };

    public static string JobRecordSourceLabel(JobRecordSource source) => source switch
    {
        JobRecordSource.Spooler => "打印队列",
        JobRecordSource.EventLog => "事件日志补录",
        JobRecordSource.AdminEventLog => "失败事件补录",
        JobRecordSource.Manual => "手工创建",
        _ => source.ToString(),
    };

    public static string EventSourceLabel(EventSource source) => source switch
    {
        EventSource.Spooler => "打印队列",
        EventSource.EventLog => "操作日志",
        EventSource.AdminEventLog => "管理日志",
        EventSource.Manual => "手工",
        _ => source.ToString(),
    };

    public static string LogRole(PrintLogEventRole role) => role switch
    {
        PrintLogEventRole.Completed => "打印完成",
        PrintLogEventRole.Paused => "任务暂停",
        PrintLogEventRole.Resumed => "任务恢复",
        PrintLogEventRole.Deleted => "任务删除/取消",
        PrintLogEventRole.Failed => "打印失败",
        PrintLogEventRole.Deleting => "删除作业",
        PrintLogEventRole.Spooling => "后台打印作业",
        PrintLogEventRole.Printing => "打印作业",
        PrintLogEventRole.Rendering => "呈现作业",
        _ => "未知",
    };
}
