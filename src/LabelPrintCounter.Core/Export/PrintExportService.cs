using System.Globalization;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Export;

/// <summary>历史记录、异常事件和统计结果的 CSV/Excel 导出。</summary>
public sealed class PrintExportService
{
    private readonly TimeZoneInfo _timeZone;

    public PrintExportService(TimeZoneInfo? timeZone = null)
    {
        _timeZone = timeZone ?? TimeZoneInfo.Local;
    }

    private static readonly IReadOnlyList<string> JobHeaders = new[]
    {
        "品类", "文档名", "标签模板", "打印机", "用户", "JobId", "总页数", "已打印页数", "登记数量",
        "数量确认", "数量来源", "任务状态", "是否补打", "关联原任务记录ID", "需人工确认",
        "开始时间", "结束时间", "异常说明", "来源", "备注",
    };

    private static readonly IReadOnlyList<string> EventHeaders = new[]
    {
        "事件时间", "打印机", "文档名", "JobId", "事件类型", "错误描述",
        "页数", "来源", "备注", "是否异常",
    };

    private static readonly IReadOnlyList<string> CategoryHeaders = new[]
    {
        "品类", "任务数", "登记数量", "总页数", "完成数",
    };

    private static readonly IReadOnlyList<string> PrinterHeaders = new[]
    {
        "打印机", "任务数", "登记数量", "完成数", "取消数", "失败数", "未打印数", "部分打印数", "待确认数",
    };

    private static readonly IReadOnlyList<string> LabelHeaders = new[]
    {
        "标签/文档名", "任务数", "登记数量", "总页数", "完成数", "异常数", "最近打印时间",
    };

    public void ExportJobsCsv(string filePath, IEnumerable<PrintJobRecord> jobs)
    {
        var rows = jobs.Select(BuildJobRow).ToList();
        CsvWriter.Write(filePath, JobHeaders, rows);
    }

    public void ExportJobsXlsx(string filePath, IEnumerable<PrintJobRecord> jobs)
    {
        var rows = jobs.Select(BuildJobRow).ToList();
        SimpleXlsxWriter.Write(filePath, new[]
        {
            new XlsxSheet { Name = "打印登记", Headers = JobHeaders, Rows = rows },
        });
    }

    public void ExportEventsCsv(string filePath, IEnumerable<PrintEventRecord> events)
    {
        var rows = events.Select(BuildEventRow).ToList();
        CsvWriter.Write(filePath, EventHeaders, rows);
    }

    public void ExportEventsXlsx(string filePath, IEnumerable<PrintEventRecord> events)
    {
        var rows = events.Select(BuildEventRow).ToList();
        SimpleXlsxWriter.Write(filePath, new[]
        {
            new XlsxSheet { Name = "打印事件", Headers = EventHeaders, Rows = rows },
        });
    }

    public void ExportCategoryStatsCsv(string filePath, IEnumerable<CategoryStat> stats)
    {
        var rows = stats
            .Select(s => (IReadOnlyList<object?>)new object?[]
            {
                s.Category, s.JobCount, s.RegisteredQuantity, s.TotalPages, s.CompletedCount,
            })
            .ToList();
        CsvWriter.Write(filePath, CategoryHeaders, rows);
    }

    public void ExportPrinterStatsCsv(string filePath, IEnumerable<PrinterStat> stats)
    {
        var rows = stats
            .Select(s => (IReadOnlyList<object?>)new object?[]
            {
                s.PrinterName, s.JobCount, s.RegisteredQuantity, s.CompletedCount, s.CancelledCount,
                s.FailedCount, s.NotPrintedCount, s.PartiallyPrintedCount, s.PendingConfirmationCount,
            })
            .ToList();
        CsvWriter.Write(filePath, PrinterHeaders, rows);
    }

    public void ExportLabelStatsCsv(string filePath, IEnumerable<LabelStat> stats)
    {
        var rows = stats
            .Select(s => (IReadOnlyList<object?>)new object?[]
            {
                s.LabelName, s.JobCount, s.RegisteredQuantity, s.TotalPages, s.CompletedCount,
                s.AbnormalCount, FormatTime(s.LastPrintedAtUtc),
            })
            .ToList();
        CsvWriter.Write(filePath, LabelHeaders, rows);
    }

    public void ExportStatisticsXlsx(
        string filePath,
        string rangeLabel,
        DateTime rangeStartLocal,
        DateTime rangeEndLocal,
        JobStatisticsSummary rangeSummary,
        JobStatisticsSummary todaySummary,
        IReadOnlyList<CategoryStat> categoryStats,
        IReadOnlyList<PrinterStat> printerStats,
        DateTime generatedAtUtc,
        IReadOnlyList<LabelStat>? labelStats = null,
        string? printerFilterLabel = null)
    {
        var overviewRows = new List<IReadOnlyList<object?>>
        {
            new object?[] { "统计范围", rangeLabel },
            new object?[] { "范围开始", rangeStartLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
            new object?[] { "范围结束", rangeEndLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
            new object?[] { "打印机筛选", string.IsNullOrWhiteSpace(printerFilterLabel) ? "全部打印机" : printerFilterLabel },
            new object?[] { "生成时间", FormatTime(generatedAtUtc) },
            new object?[] { "任务数", rangeSummary.JobCount },
            new object?[] { "登记数量", rangeSummary.RegisteredQuantity },
            new object?[] { "总页数", rangeSummary.TotalPages },
            new object?[] { "已完成", rangeSummary.CompletedCount },
            new object?[] { "恢复后完成", rangeSummary.CompletedAfterRecoveryCount },
            new object?[] { "已取消", rangeSummary.CancelledCount },
            new object?[] { "失败", rangeSummary.FailedCount },
            new object?[] { "未打印", rangeSummary.NotPrintedCount },
            new object?[] { "部分打印", rangeSummary.PartiallyPrintedCount },
            new object?[] { "待确认", rangeSummary.PendingConfirmationCount },
            new object?[] { "需人工确认", rangeSummary.NeedsReviewCount },
            new object?[] { string.Empty, string.Empty },
            new object?[] { "今日打印数量", todaySummary.RegisteredQuantity },
            new object?[] { "今日任务数", todaySummary.JobCount },
            new object?[] { "今日登记数量", todaySummary.RegisteredQuantity },
            new object?[] { "今日完成数", todaySummary.CompletedLikeCount },
            new object?[] { "今日异常数", todaySummary.AbnormalCount },
            new object?[] { "今日需人工确认", todaySummary.NeedsReviewCount },
        };

        var categoryRows = categoryStats
            .Select(s => (IReadOnlyList<object?>)new object?[]
            {
                s.Category, s.JobCount, s.RegisteredQuantity, s.TotalPages, s.CompletedCount,
            })
            .ToList();
        var printerRows = printerStats
            .Select(s => (IReadOnlyList<object?>)new object?[]
            {
                s.PrinterName, s.JobCount, s.RegisteredQuantity, s.CompletedCount, s.CancelledCount,
                s.FailedCount, s.NotPrintedCount, s.PartiallyPrintedCount, s.PendingConfirmationCount,
            })
            .ToList();

        var sheets = new List<XlsxSheet>
        {
            new XlsxSheet { Name = "概览", Headers = new[] { "指标", "数值" }, Rows = overviewRows },
            new XlsxSheet { Name = "品类统计", Headers = CategoryHeaders, Rows = categoryRows },
            new XlsxSheet { Name = "打印机统计", Headers = PrinterHeaders, Rows = printerRows },
        };
        if (labelStats is not null)
        {
            var labelRows = labelStats
                .Select(s => (IReadOnlyList<object?>)new object?[]
                {
                    s.LabelName, s.JobCount, s.RegisteredQuantity, s.TotalPages, s.CompletedCount,
                    s.AbnormalCount, FormatTime(s.LastPrintedAtUtc),
                })
                .ToList();
            sheets.Add(new XlsxSheet { Name = "标签文档汇总", Headers = LabelHeaders, Rows = labelRows });
        }

        SimpleXlsxWriter.Write(filePath, sheets);
    }

    private IReadOnlyList<object?> BuildJobRow(PrintJobRecord job) => new object?[]
    {
        job.Category,
        job.DocumentName,
        job.TemplateName,
        job.PrinterName,
        job.UserName,
        job.JobId,
        job.TotalPages,
        job.PagesPrintedPeak,
        job.RegisteredQuantity,
        DisplayText.QuantityConfidenceLabel(job.QuantityConfidence),
        DisplayText.QuantitySourceLabel(job.QuantitySource),
        DisplayText.State(job.Status),
        job.IsReprint ? "是" : "否",
        job.ReprintOfJobId,
        job.NeedsReview ? "是" : "否",
        FormatTime(job.FirstSeenUtc),
        FormatTime(job.EndedAtUtc),
        job.ErrorMessage,
        DisplayText.JobRecordSourceLabel(job.Source),
        job.Notes,
    };

    private IReadOnlyList<object?> BuildEventRow(PrintEventRecord evt) => new object?[]
    {
        FormatTime(evt.EventTimeUtc),
        evt.PrinterName,
        evt.DocumentName,
        evt.JobId,
        DisplayText.EventType(evt.EventType),
        evt.ErrorDescription,
        evt.Pages,
        DisplayText.EventSourceLabel(evt.Source),
        evt.Notes,
        evt.IsAnomaly ? "是" : "否",
    };

    private string FormatTime(DateTime? utc)
    {
        if (!utc.HasValue)
        {
            return string.Empty;
        }

        var normalized = DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(normalized, _timeZone)
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }
}
