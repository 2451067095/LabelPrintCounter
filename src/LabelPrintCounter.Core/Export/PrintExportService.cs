using System.Globalization;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Export;

/// <summary>
/// 历史记录、异常事件和统计结果的 CSV/Excel 导出。
/// 支持按字段导出（不传字段时保持旧版完整导出）；默认预设与统计精简导出见 ExportFieldCatalog。
/// </summary>
public sealed class PrintExportService
{
    private readonly TimeZoneInfo _timeZone;

    public PrintExportService(TimeZoneInfo? timeZone = null)
    {
        _timeZone = timeZone ?? TimeZoneInfo.Local;
    }

    public void ExportJobsCsv(string filePath, IEnumerable<PrintJobRecord> jobs, IReadOnlyList<string>? fieldKeys = null)
    {
        var keys = ExportFieldCatalog.Resolve(ExportFieldCatalog.JobOptions, fieldKeys, ExportFieldCatalog.JobLegacyKeys);
        var rows = jobs.Select(job => BuildJobRow(job, keys)).ToList();
        CsvWriter.Write(filePath, ExportFieldCatalog.Headers(ExportFieldCatalog.JobOptions, keys), rows);
    }

    public void ExportJobsXlsx(string filePath, IEnumerable<PrintJobRecord> jobs, IReadOnlyList<string>? fieldKeys = null)
    {
        var keys = ExportFieldCatalog.Resolve(ExportFieldCatalog.JobOptions, fieldKeys, ExportFieldCatalog.JobLegacyKeys);
        var rows = jobs.Select(job => BuildJobRow(job, keys)).ToList();
        SimpleXlsxWriter.Write(filePath, new[]
        {
            new XlsxSheet
            {
                Name = "打印登记",
                Headers = ExportFieldCatalog.Headers(ExportFieldCatalog.JobOptions, keys),
                Rows = rows,
            },
        });
    }

    public void ExportEventsCsv(string filePath, IEnumerable<PrintEventRecord> events, IReadOnlyList<string>? fieldKeys = null)
    {
        var keys = ExportFieldCatalog.Resolve(ExportFieldCatalog.EventOptions, fieldKeys, ExportFieldCatalog.EventLegacyKeys);
        var rows = events.Select(evt => BuildEventRow(evt, keys)).ToList();
        CsvWriter.Write(filePath, ExportFieldCatalog.Headers(ExportFieldCatalog.EventOptions, keys), rows);
    }

    public void ExportEventsXlsx(string filePath, IEnumerable<PrintEventRecord> events, IReadOnlyList<string>? fieldKeys = null)
    {
        var keys = ExportFieldCatalog.Resolve(ExportFieldCatalog.EventOptions, fieldKeys, ExportFieldCatalog.EventLegacyKeys);
        var rows = events.Select(evt => BuildEventRow(evt, keys)).ToList();
        SimpleXlsxWriter.Write(filePath, new[]
        {
            new XlsxSheet
            {
                Name = "打印事件",
                Headers = ExportFieldCatalog.Headers(ExportFieldCatalog.EventOptions, keys),
                Rows = rows,
            },
        });
    }

    public void ExportCategoryStatsCsv(string filePath, IEnumerable<CategoryStat> stats, IReadOnlyList<string>? fieldKeys = null)
    {
        var keys = ExportFieldCatalog.Resolve(ExportFieldCatalog.CategoryOptions, fieldKeys, ExportFieldCatalog.CategoryLegacyKeys);
        var rows = stats.Select(s => BuildCategoryRow(s, keys)).ToList();
        CsvWriter.Write(filePath, ExportFieldCatalog.Headers(ExportFieldCatalog.CategoryOptions, keys), rows);
    }

    public void ExportPrinterStatsCsv(string filePath, IEnumerable<PrinterStat> stats, IReadOnlyList<string>? fieldKeys = null)
    {
        var keys = ExportFieldCatalog.Resolve(ExportFieldCatalog.PrinterOptions, fieldKeys, ExportFieldCatalog.PrinterLegacyKeys);
        var rows = stats.Select(s => BuildPrinterRow(s, keys)).ToList();
        CsvWriter.Write(filePath, ExportFieldCatalog.Headers(ExportFieldCatalog.PrinterOptions, keys), rows);
    }

    public void ExportLabelStatsCsv(string filePath, IEnumerable<LabelStat> stats, IReadOnlyList<string>? fieldKeys = null)
    {
        var keys = ExportFieldCatalog.Resolve(ExportFieldCatalog.LabelOptions, fieldKeys, ExportFieldCatalog.LabelLegacyKeys);
        var rows = stats.Select(s => BuildLabelRow(s, keys)).ToList();
        CsvWriter.Write(filePath, ExportFieldCatalog.Headers(ExportFieldCatalog.LabelOptions, keys), rows);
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
        string? printerFilterLabel = null,
        IReadOnlyList<string>? sheetKeys = null,
        IReadOnlyList<string>? labelFieldKeys = null)
    {
        var legacy = sheetKeys is null || sheetKeys.Count == 0;
        var requestedSheets = ExportFieldCatalog.ResolveStatisticsSheets(
            sheetKeys,
            legacy ? ExportFieldCatalog.StatisticsLegacySheets : ExportFieldCatalog.StatisticsDefaultSheets);

        var overviewRows = BuildOverviewRows(rangeLabel, rangeStartLocal, rangeEndLocal,
            rangeSummary, todaySummary, generatedAtUtc, printerFilterLabel);
        var categoryRows = categoryStats.Select(s => BuildCategoryRow(s, ExportFieldCatalog.CategoryLegacyKeys)).ToList();
        var printerRows = printerStats.Select(s => BuildPrinterRow(s, ExportFieldCatalog.PrinterLegacyKeys)).ToList();

        var labelKeys = ExportFieldCatalog.Resolve(
            ExportFieldCatalog.LabelOptions,
            labelFieldKeys,
            legacy ? ExportFieldCatalog.LabelLegacyKeys : ExportFieldCatalog.LabelDefaultKeys);
        var labelRows = labelStats?
            .Select(s => BuildLabelRow(s, labelKeys))
            .ToList();

        var sheets = new List<XlsxSheet>();
        foreach (var sheetKey in requestedSheets)
        {
            switch (sheetKey)
            {
                case "overview":
                    sheets.Add(new XlsxSheet
                    {
                        Name = "概览",
                        Headers = new[] { "指标", "数值" },
                        Rows = overviewRows,
                    });
                    break;
                case "category":
                    sheets.Add(new XlsxSheet
                    {
                        Name = "品类统计",
                        Headers = ExportFieldCatalog.Headers(ExportFieldCatalog.CategoryOptions, ExportFieldCatalog.CategoryLegacyKeys),
                        Rows = categoryRows,
                    });
                    break;
                case "printer":
                    sheets.Add(new XlsxSheet
                    {
                        Name = "打印机统计",
                        Headers = ExportFieldCatalog.Headers(ExportFieldCatalog.PrinterOptions, ExportFieldCatalog.PrinterLegacyKeys),
                        Rows = printerRows,
                    });
                    break;
                case "label" when labelRows is not null:
                    sheets.Add(new XlsxSheet
                    {
                        Name = "标签文档汇总",
                        Headers = ExportFieldCatalog.Headers(ExportFieldCatalog.LabelOptions, labelKeys),
                        Rows = labelRows,
                    });
                    break;
            }
        }

        if (sheets.Count == 0)
        {
            sheets.Add(new XlsxSheet
            {
                Name = "概览",
                Headers = new[] { "指标", "数值" },
                Rows = overviewRows,
            });
        }

        SimpleXlsxWriter.Write(filePath, sheets);
    }

    private List<IReadOnlyList<object?>> BuildOverviewRows(
        string rangeLabel,
        DateTime rangeStartLocal,
        DateTime rangeEndLocal,
        JobStatisticsSummary rangeSummary,
        JobStatisticsSummary todaySummary,
        DateTime generatedAtUtc,
        string? printerFilterLabel)
    {
        return new List<IReadOnlyList<object?>>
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
            new object?[] { "今日完成数", todaySummary.CompletedLikeCount },
            new object?[] { "今日异常数", todaySummary.AbnormalCount },
            new object?[] { "今日需人工确认", todaySummary.NeedsReviewCount },
        };
    }

    private IReadOnlyList<object?> BuildJobRow(PrintJobRecord job, IReadOnlyList<string> keys)
    {
        var row = new List<object?>(keys.Count);
        foreach (var key in keys)
        {
            row.Add(key switch
            {
                "label" => LabelDisplayName(job),
                "category" => job.Category,
                "document" => job.DocumentName,
                "template" => job.TemplateName,
                "printer" => job.PrinterName,
                "user" => job.UserName,
                "machine" => job.MachineName,
                "jobId" => job.JobId,
                "totalPages" => job.TotalPages,
                "pagesPrinted" => job.PagesPrintedPeak,
                "copies" => job.Copies,
                "expectedPages" => job.TemplateExpectedPages,
                "quantity" => job.RegisteredQuantity,
                "quantityConfidence" => DisplayText.QuantityConfidenceLabel(job.QuantityConfidence),
                "quantitySource" => DisplayText.QuantitySourceLabel(job.QuantitySource),
                "status" => DisplayText.State(job.Status),
                "isReprint" => job.IsReprint ? "是" : "否",
                "reprintOf" => job.ReprintOfJobId,
                "needsReview" => job.NeedsReview ? "是" : "否",
                "firstSeen" => FormatTime(job.FirstSeenUtc),
                "endedAt" => FormatTime(job.EndedAtUtc),
                "error" => job.ErrorMessage,
                "source" => DisplayText.JobRecordSourceLabel(job.Source),
                "notes" => job.Notes,
                _ => string.Empty,
            });
        }

        return row;
    }

    private IReadOnlyList<object?> BuildEventRow(PrintEventRecord evt, IReadOnlyList<string> keys)
    {
        var row = new List<object?>(keys.Count);
        foreach (var key in keys)
        {
            row.Add(key switch
            {
                "time" => FormatTime(evt.EventTimeUtc),
                "printer" => evt.PrinterName,
                "document" => evt.DocumentName,
                "jobId" => evt.JobId,
                "eventType" => DisplayText.EventType(evt.EventType),
                "error" => evt.ErrorDescription,
                "pages" => evt.Pages,
                "source" => DisplayText.EventSourceLabel(evt.Source),
                "notes" => evt.Notes,
                "anomaly" => evt.IsAnomaly ? "是" : "否",
                _ => string.Empty,
            });
        }

        return row;
    }

    private IReadOnlyList<object?> BuildCategoryRow(CategoryStat stat, IReadOnlyList<string> keys)
    {
        var row = new List<object?>(keys.Count);
        foreach (var key in keys)
        {
            row.Add(key switch
            {
                "category" => stat.Category,
                "jobCount" => stat.JobCount,
                "quantity" => stat.RegisteredQuantity,
                "totalPages" => stat.TotalPages,
                "completed" => stat.CompletedCount,
                _ => string.Empty,
            });
        }

        return row;
    }

    private IReadOnlyList<object?> BuildPrinterRow(PrinterStat stat, IReadOnlyList<string> keys)
    {
        var row = new List<object?>(keys.Count);
        foreach (var key in keys)
        {
            row.Add(key switch
            {
                "printer" => stat.PrinterName,
                "jobCount" => stat.JobCount,
                "quantity" => stat.RegisteredQuantity,
                "completed" => stat.CompletedCount,
                "cancelled" => stat.CancelledCount,
                "failed" => stat.FailedCount,
                "notPrinted" => stat.NotPrintedCount,
                "partial" => stat.PartiallyPrintedCount,
                "pending" => stat.PendingConfirmationCount,
                _ => string.Empty,
            });
        }

        return row;
    }

    private IReadOnlyList<object?> BuildLabelRow(LabelStat stat, IReadOnlyList<string> keys)
    {
        var row = new List<object?>(keys.Count);
        foreach (var key in keys)
        {
            row.Add(key switch
            {
                "label" => stat.LabelName,
                "jobCount" => stat.JobCount,
                "quantity" => stat.RegisteredQuantity,
                "totalPages" => stat.TotalPages,
                "completed" => stat.CompletedCount,
                "abnormal" => stat.AbnormalCount,
                "lastPrinted" => FormatTime(stat.LastPrintedAtUtc),
                _ => string.Empty,
            });
        }

        return row;
    }

    private static string LabelDisplayName(PrintJobRecord job)
    {
        if (!string.IsNullOrWhiteSpace(job.TemplateName))
        {
            return job.TemplateName;
        }

        return string.IsNullOrWhiteSpace(job.DocumentName) ? "（未命名文档）" : job.DocumentName;
    }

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
