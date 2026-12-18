using System.IO.Compression;
using System.Text;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Export;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Tests;

public sealed class StatisticsTests
{
    private static readonly DateTime BaseTime = new(2026, 12, 18, 1, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Statistics_PrinterFilterAndLabelGrouping_WorkAndReconcile()
    {
        using var db = TestDatabase.Create();
        var jobs = new[]
        {
            BuildJob("P1", 1, "产品A", "产品A", 2500, 2500, JobLifecycleState.Completed, true,
                BaseTime, BaseTime.AddMinutes(1), "产品A", 2500, false),
            BuildJob("P1", 2, "产品A", "产品A", 500, 500, JobLifecycleState.CompletedAfterRecovery, true,
                BaseTime.AddMinutes(2), BaseTime.AddMinutes(3), "产品A", 500, false),
            BuildJob("P2", 3, "产品A", "产品A", 300, 300, JobLifecycleState.PartiallyPrinted, true,
                BaseTime.AddMinutes(4), BaseTime.AddMinutes(5), "产品A", 300, true),
            BuildJob("P1", 4, "产品A", "模板B", 200, 200, JobLifecycleState.Completed, true,
                BaseTime.AddMinutes(6), BaseTime.AddMinutes(7), "产品A", 200, false),
            BuildJob("P1", 5, "产品D", "", 120, 120, JobLifecycleState.Completed, true,
                BaseTime.AddMinutes(8), BaseTime.AddMinutes(9), "产品D", 120, false),
            BuildJob("P2", 6, "产品D", "产品D", 80, 80, JobLifecycleState.Completed, true,
                BaseTime.AddMinutes(10), BaseTime.AddMinutes(11), "产品D", 80, false),
            BuildJob("P1", 7, "产品A", "产品A", 100, 100, JobLifecycleState.Printing, false,
                BaseTime.AddMinutes(12), null, "产品A", 100, false),
        };
        foreach (var job in jobs)
        {
            await db.Jobs.InsertAsync(job, default);
        }

        var from = BaseTime.AddHours(-1);
        var to = BaseTime.AddHours(2);

        var allSummary = await db.Jobs.GetSummaryAsync(from, to, default);
        Assert.Equal(6, allSummary.JobCount);
        Assert.Equal(3700, allSummary.RegisteredQuantity);
        Assert.Equal(3700, allSummary.TotalPages);
        Assert.Equal(4, allSummary.CompletedCount);
        Assert.Equal(1, allSummary.CompletedAfterRecoveryCount);
        Assert.Equal(5, allSummary.CompletedLikeCount);
        Assert.Equal(1, allSummary.AbnormalCount);
        Assert.Equal(1, allSummary.NeedsReviewCount);

        var p1Names = new[] { "P1" };
        var p1Summary = await db.Jobs.GetSummaryAsync(from, to, default, p1Names);
        Assert.Equal(4, p1Summary.JobCount);
        Assert.Equal(3320, p1Summary.RegisteredQuantity);
        Assert.Equal(4, p1Summary.CompletedLikeCount);
        Assert.Equal(0, p1Summary.AbnormalCount);
        var lowerP1Summary = await db.Jobs.GetSummaryAsync(from, to, default, new[] { " p1 " });
        Assert.Equal(p1Summary.JobCount, lowerP1Summary.JobCount);
        Assert.Equal(p1Summary.RegisteredQuantity, lowerP1Summary.RegisteredQuantity);

        var p2Summary = await db.Jobs.GetSummaryAsync(from, to, default, new[] { "P2" });
        Assert.Equal(2, p2Summary.JobCount);
        Assert.Equal(380, p2Summary.RegisteredQuantity);
        Assert.Equal(1, p2Summary.CompletedCount);
        Assert.Equal(1, p2Summary.AbnormalCount);

        var unknownSummary = await db.Jobs.GetSummaryAsync(from, to, default, new[] { "不存在" });
        Assert.Equal(0, unknownSummary.JobCount);
        Assert.Empty(await db.Jobs.GetCategoryStatsAsync(from, to, default, new[] { "不存在" }));
        Assert.Empty(await db.Jobs.GetPrinterStatsAsync(from, to, default, new[] { "不存在" }));
        Assert.Empty(await db.Jobs.GetLabelStatsAsync(from, to, default, false, new[] { "不存在" }));

        var allCategories = await db.Jobs.GetCategoryStatsAsync(from, to, default);
        var tomatoCategory = Assert.Single(allCategories, c => c.Category == "产品A");
        Assert.Equal(4, tomatoCategory.JobCount);
        Assert.Equal(3500, tomatoCategory.RegisteredQuantity);
        Assert.Equal(3, tomatoCategory.CompletedCount);
        var p1Categories = await db.Jobs.GetCategoryStatsAsync(from, to, default, p1Names);
        var p1TomatoCategory = Assert.Single(p1Categories, c => c.Category == "产品A");
        Assert.Equal(3, p1TomatoCategory.JobCount);
        Assert.Equal(3200, p1TomatoCategory.RegisteredQuantity);

        var allPrinters = await db.Jobs.GetPrinterStatsAsync(from, to, default);
        Assert.Equal(2, allPrinters.Count);
        Assert.Equal("P1", allPrinters[0].PrinterName);
        Assert.Equal(3320, allPrinters[0].RegisteredQuantity);
        Assert.Equal(380, allPrinters[1].RegisteredQuantity);
        var p1Printers = await db.Jobs.GetPrinterStatsAsync(from, to, default, p1Names);
        var p1Printer = Assert.Single(p1Printers);
        Assert.Equal("P1", p1Printer.PrinterName);
        Assert.Equal(3320, p1Printer.RegisteredQuantity);

        // 默认按文档名汇总：多个“产品A”文档合并（含不同标签模板），模板为空时回退文档名。
        var byDocument = await db.Jobs.GetLabelStatsAsync(from, to, default);
        Assert.Equal(2, byDocument.Count);
        var tomato = byDocument[0];
        Assert.Equal("产品A", tomato.LabelName);
        Assert.Equal(4, tomato.JobCount);
        Assert.Equal(3500, tomato.RegisteredQuantity);
        Assert.Equal(3500, tomato.TotalPages);
        Assert.Equal(3, tomato.CompletedCount);
        Assert.Equal(1, tomato.AbnormalCount);
        Assert.Equal(BaseTime.AddMinutes(7), tomato.LastPrintedAtUtc);
        var grape = byDocument[1];
        Assert.Equal("产品D", grape.LabelName);
        Assert.Equal(2, grape.JobCount);
        Assert.Equal(200, grape.RegisteredQuantity);
        Assert.Equal(2, grape.CompletedCount);

        var p1ByDocument = await db.Jobs.GetLabelStatsAsync(from, to, default, false, p1Names);
        Assert.Equal(2, p1ByDocument.Count);
        Assert.Equal("产品A", p1ByDocument[0].LabelName);
        Assert.Equal(3, p1ByDocument[0].JobCount);
        Assert.Equal(3200, p1ByDocument[0].RegisteredQuantity);
        Assert.Equal(3, p1ByDocument[0].CompletedCount);
        Assert.Equal(0, p1ByDocument[0].AbnormalCount);
        Assert.Equal("产品D", p1ByDocument[1].LabelName);
        Assert.Equal(120, p1ByDocument[1].RegisteredQuantity);

        // 按标签模板汇总：同一文档“产品A”的模板B独立成组；模板为空的历史任务回退到文档名。
        var byTemplate = await db.Jobs.GetLabelStatsAsync(from, to, default, groupByTemplate: true);
        Assert.Equal(3, byTemplate.Count);
        Assert.Equal("产品A", byTemplate[0].LabelName);
        Assert.Equal(3, byTemplate[0].JobCount);
        Assert.Equal(3300, byTemplate[0].RegisteredQuantity);
        Assert.Equal(1, byTemplate[0].AbnormalCount);
        Assert.Equal("产品D", byTemplate[1].LabelName);
        Assert.Equal(2, byTemplate[1].JobCount);
        Assert.Equal(200, byTemplate[1].RegisteredQuantity);
        Assert.Equal("模板B", byTemplate[2].LabelName);
        Assert.Equal(1, byTemplate[2].JobCount);
        Assert.Equal(200, byTemplate[2].RegisteredQuantity);

        // 各分组口径的登记数量合计必须与概览一致，避免汇总口径漂移。
        Assert.Equal(allSummary.RegisteredQuantity, byDocument.Sum(x => x.RegisteredQuantity));
        Assert.Equal(allSummary.RegisteredQuantity, byTemplate.Sum(x => x.RegisteredQuantity));
        Assert.Equal(p1Summary.RegisteredQuantity, p1ByDocument.Sum(x => x.RegisteredQuantity));
        Assert.Equal(allSummary.JobCount, byDocument.Sum(x => x.JobCount));
        Assert.Equal(allSummary.JobCount, allCategories.Sum(x => x.JobCount));
        Assert.Equal(allSummary.RegisteredQuantity, allCategories.Sum(x => x.RegisteredQuantity));
        Assert.Equal(allSummary.RegisteredQuantity, allPrinters.Sum(x => x.RegisteredQuantity));
    }

    [Fact]
    public async Task StatisticsExport_IncludesLabelSummaryAndPrinterFilter()
    {
        using var db = TestDatabase.Create();
        await db.Jobs.InsertAsync(
            BuildJob("P1", 1, "产品A", "产品A", 2500, 2500, JobLifecycleState.Completed, true,
                BaseTime, BaseTime.AddMinutes(1), "产品A", 2500, false), default);
        await db.Jobs.InsertAsync(
            BuildJob("P2", 2, "产品A", "产品A", 500, 500, JobLifecycleState.Completed, true,
                BaseTime.AddMinutes(2), BaseTime.AddMinutes(3), "产品A", 500, false), default);

        var from = BaseTime.AddHours(-1);
        var to = BaseTime.AddHours(2);
        var summary = await db.Jobs.GetSummaryAsync(from, to, default, new[] { "P1" });
        var categories = await db.Jobs.GetCategoryStatsAsync(from, to, default, new[] { "P1" });
        var printers = await db.Jobs.GetPrinterStatsAsync(from, to, default, new[] { "P1" });
        var labels = await db.Jobs.GetLabelStatsAsync(from, to, default, false, new[] { "P1" });

        var exporter = new PrintExportService(TimeZoneInfo.Utc);
        var directory = Path.Combine(AppContext.BaseDirectory, "test-temp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var xlsxPath = Path.Combine(directory, "stats.xlsx");
        var csvPath = Path.Combine(directory, "labels.csv");
        try
        {
            exporter.ExportStatisticsXlsx(
                xlsxPath,
                "2026-12-18 至 2026-12-18",
                new DateTime(2026, 12, 18),
                new DateTime(2026, 12, 19),
                summary,
                new JobStatisticsSummary(),
                categories,
                printers,
                new DateTime(2026, 12, 18, 3, 0, 0, DateTimeKind.Utc),
                labels,
                "P1");
            using (var archive = ZipFile.OpenRead(xlsxPath))
            {
                var workbook = ReadEntry(archive, "xl/workbook.xml");
                Assert.Contains("name=\"概览\"", workbook);
                Assert.Contains("name=\"品类统计\"", workbook);
                Assert.Contains("name=\"打印机统计\"", workbook);
                Assert.Contains("name=\"标签文档汇总\"", workbook);
                var overview = ReadEntry(archive, "xl/worksheets/sheet1.xml");
                Assert.Contains("打印机筛选", overview);
                Assert.Contains("P1", overview);
                var labelSheet = ReadEntry(archive, "xl/worksheets/sheet4.xml");
                Assert.Contains("标签/文档名", labelSheet);
                Assert.Contains("产品A", labelSheet);
                Assert.Contains("2500", labelSheet);
            }

            exporter.ExportLabelStatsCsv(csvPath, labels);
            var csv = File.ReadAllText(csvPath, Encoding.UTF8);
            Assert.Contains("标签/文档名", csv);
            Assert.Contains("产品A", csv);
            Assert.Contains("2500", csv);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 清理失败不影响测试结论。
            }
        }
    }

    private static PrintJobRecord BuildJob(
        string printer,
        int jobId,
        string document,
        string template,
        int totalPages,
        int peak,
        JobLifecycleState status,
        bool isTerminal,
        DateTime firstSeenUtc,
        DateTime? endedAtUtc,
        string category,
        int registeredQuantity,
        bool needsReview)
    {
        return new PrintJobRecord
        {
            JobKey = JobIdentity.BuildKey(printer, jobId, firstSeenUtc),
            PrinterName = printer,
            JobId = jobId,
            DocumentName = document,
            TemplateName = template,
            UserName = "tester",
            SubmittedAtUtc = firstSeenUtc,
            FirstSeenUtc = firstSeenUtc,
            LastUpdatedUtc = endedAtUtc ?? firstSeenUtc,
            EndedAtUtc = endedAtUtc,
            DisappearedAtUtc = endedAtUtc,
            TotalPages = totalPages,
            PagesPrinted = peak,
            PagesPrintedPeak = peak,
            Status = status,
            IsTerminal = isTerminal,
            LastJobStatusFlags = JobStatusFlags.Printing,
            LastPrinterStatusFlags = 0,
            Category = category,
            CategorySource = category == DisplayText.DefaultCategory ? CategorySource.Default : CategorySource.Auto,
            RegisteredQuantity = registeredQuantity,
            QuantitySource = QuantitySource.ActualPagesPrinted,
            QuantityConfidence = needsReview ? QuantityConfidence.Estimated : QuantityConfidence.Confirmed,
            NeedsReview = needsReview,
            Source = JobRecordSource.Spooler,
        };
    }

    private static string ReadEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
