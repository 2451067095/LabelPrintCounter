using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Abstractions;

public interface IClock
{
    DateTime UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}

/// <summary>采集器：获取打印机实时状态和打印队列快照。</summary>
public interface IPrinterCollector
{
    /// <summary>采集指定范围内的打印机和任务。scope.MonitorAll=true 时采集全部。</summary>
    Task<PrinterCollectionResult> CollectAsync(PrinterScope scope, CancellationToken cancellationToken);

    /// <summary>发现全部打印机并读取状态（不要求读取任务，用于设置页展示）。</summary>
    Task<PrinterCollectionResult> DiscoverAsync(CancellationToken cancellationToken);
}

/// <summary>
/// 高频页数峰值来源：队列轮询有间隔，WPS 等应用快速展开/结束多份任务时，主轮询可能只采到
/// 中间页数（如 50 份只报到 35、800 份只报到 786）。采集器可在后台高频采样并在此提供峰值，
/// 在主轮询发现任务已消失/终态时补齐尾页，避免登记数量偏小。
/// </summary>
public interface IJobPagePeakSource
{
    bool TryGetJobPeak(
        string printerName,
        int jobId,
        DateTime? submittedAtUtc,
        out int totalPages,
        out int pagesPrinted,
        out int copies);
}

/// <summary>可清理运行时内存缓存的组件（打印机列表缓存等）；不影响业务数据与活动任务快照。</summary>
public interface IRuntimeCacheClearable
{
    void ClearRuntimeCaches();
}

/// <summary>事件日志采集器：读取 PrintService 日志、检测日志状态并提供启用入口。</summary>
public interface IPrintEventLogSource
{
    Task<EventLogReadResult> ReadAsync(EventLogReadRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<EventLogHealth>> GetHealthAsync(EventLogProfile profile, CancellationToken cancellationToken);
    Task<EventLogEnableResult> TryEnableOperationalLogAsync(EventLogProfile profile, CancellationToken cancellationToken);
}

public interface IPrintJobRepository
{
    Task<long> InsertAsync(PrintJobRecord record, CancellationToken cancellationToken);
    Task UpdateAsync(PrintJobRecord record, CancellationToken cancellationToken);
    /// <summary>删除任务记录（仅用于多工作表批次合并时删除被合并的物理任务；事件外键置空）。</summary>
    Task<bool> DeleteAsync(long id, CancellationToken cancellationToken);
    Task<PrintJobRecord?> GetByIdAsync(long id, CancellationToken cancellationToken);
    Task<PrintJobRecord?> GetByKeyAsync(string jobKey, CancellationToken cancellationToken);
    Task<IReadOnlyList<PrintJobRecord>> GetActiveAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<PrintJobRecord>> FindRecentByJobIdAsync(
        string printerName, int jobId, DateTime updatedSinceUtc, CancellationToken cancellationToken);
    Task<IReadOnlyList<PrintJobRecord>> FindByPrinterAndJobIdAsync(
        string printerName, int jobId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PrintJobRecord>> FindRecentByDocumentAsync(
        string printerName, string documentName, DateTime updatedSinceUtc, CancellationToken cancellationToken);
    Task<IReadOnlyList<PrintJobRecord>> FindReprintCandidatesAsync(
        string printerName, string documentName, string templateName, DateTime sinceUtc, CancellationToken cancellationToken);
    Task<IReadOnlyList<PrintJobRecord>> QueryAsync(JobQuery query, CancellationToken cancellationToken);
    Task<IReadOnlyList<PrintJobRecord>> GetJobsForAutoClassificationAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> GetPrinterNamesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> GetCategoriesAsync(CancellationToken cancellationToken);
    Task<JobStatisticsSummary> GetSummaryAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? printerNames = null);
    Task<IReadOnlyList<CategoryStat>> GetCategoryStatsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? printerNames = null);
    Task<IReadOnlyList<PrinterStat>> GetPrinterStatsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? printerNames = null);
    /// <summary>按标签模板或文档名汇总；同一款标签的多次任务合并统计。</summary>
    Task<IReadOnlyList<LabelStat>> GetLabelStatsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken,
        bool groupByTemplate = false, IReadOnlyCollection<string>? printerNames = null);
}

public interface IPrintEventRepository
{
    /// <summary>写入事件；source_event_key 已存在时忽略并返回 0。</summary>
    Task<long> InsertAsync(PrintEventRecord record, CancellationToken cancellationToken);
    Task<IReadOnlyList<PrintEventRecord>> QueryAsync(EventQuery query, CancellationToken cancellationToken);
    Task<IReadOnlyList<PrintEventRecord>> GetByJobAsync(long jobDbId, CancellationToken cancellationToken);
    /// <summary>把已有事件改挂到另一任务（用于 JobId 复用导致的历史事件归属修复）。</summary>
    Task<bool> ReassignJobAsync(
        long eventId,
        long jobDbId,
        string jobKey,
        string documentName,
        string notes,
        CancellationToken cancellationToken);
}

public interface ICategoryRuleRepository
{
    Task<IReadOnlyList<CategoryRule>> GetAllAsync(CancellationToken cancellationToken);
    Task ReplaceAllAsync(IReadOnlyList<CategoryRule> rules, CancellationToken cancellationToken);
}

public interface ISettingsRepository
{
    Task<string?> GetAsync(string key, CancellationToken cancellationToken);
    Task SetAsync(string key, string value, CancellationToken cancellationToken);
    Task DeleteAsync(string key, CancellationToken cancellationToken);
}

public interface IAuditLogRepository
{
    Task AddRangeAsync(IReadOnlyList<AuditLogRecord> records, CancellationToken cancellationToken);
    Task<IReadOnlyList<AuditLogRecord>> GetByJobAsync(long jobDbId, CancellationToken cancellationToken);
}

public interface IPrinterRepository
{
    Task UpsertAsync(PrinterSnapshot printer, DateTime firstSeenUtc, DateTime lastSeenUtc, CancellationToken cancellationToken);
    Task<IReadOnlyList<PrinterSnapshot>> GetAllAsync(CancellationToken cancellationToken);
}

public readonly record struct CategoryClassification(string Category, bool MatchedRule, long? RuleId);

/// <summary>品类识别器。默认实现为关键词规则；可替换为 AI 分类或外部接口。</summary>
public interface ICategoryClassifier
{
    CategoryClassification Classify(
        string? documentName,
        IReadOnlyList<CategoryRule> rules,
        string defaultCategory);
}

/// <summary>通知器。核心引擎只发通知消息，具体由托盘/GUI 实现。</summary>
public interface INotifier
{
    Task NotifyAsync(NotificationMessage message, CancellationToken cancellationToken);
}

/// <summary>
/// 标签模板识别器：为打印任务解析“当前选中的标签模板/工作表名”。
/// Windows 实现通过 Excel/WPS COM 获取前台工作簿与活动工作表；测试可注入假实现。
/// </summary>
public interface ILabelTemplateResolver
{
    Task<string?> ResolveAsync(JobTemplateResolutionRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// 详细识别：除模板/工作表名外，返回该次打印对应的模板页数（用于 Excel 2016 等
    /// 不向打印队列报告总页数时兜底），以及同一多模板工作簿本批次选中的表数量。
    /// 未实现该方法的测试替身/旧实现自动退化为仅解析名称。
    /// </summary>
    async Task<JobTemplateResolution?> ResolveDetailedAsync(
        JobTemplateResolutionRequest request,
        CancellationToken cancellationToken)
    {
        var name = await ResolveAsync(request, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(name) ? null : new JobTemplateResolution(name.Trim());
    }
}

/// <summary>模板识别请求：文档名来自打印队列，提交/首次发现时间用于匹配当时的前台工作表。</summary>
public sealed record JobTemplateResolutionRequest(
    string DocumentName,
    string PrinterName,
    string UserName,
    DateTime? SubmittedAtUtc,
    DateTime FirstSeenUtc,
    int BatchOrdinal = 0);

/// <summary>模板识别结果。ExpectedPages 为空表示无法从 Office 读取模板页数，不参与页数兜底。</summary>
public sealed record JobTemplateResolution(
    string TemplateName,
    int? ExpectedPages = null,
    int SelectedSheetCount = 1,
    IReadOnlyList<JobSheetInfo>? SelectedSheets = null);

/// <summary>本次打印实际选中的工作表（按打印顺序）及每表打印页数；页数未知时为 0。</summary>
public sealed record JobSheetInfo(string Name, int PageCount);
