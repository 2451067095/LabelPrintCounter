using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Export;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Persistence;

namespace LabelPrintCounter.Tests;

public sealed class PersistenceAndExportTests
{
    [Fact]
    public async Task SQLiteRepositories_RoundTripJobsEventsRulesSettingsAuditAndPrinters()
    {
        using var db = TestDatabase.Create();
        var firstSeen = new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc);
        var active = BuildJob(
            printer: "P1",
            jobId: 1,
            document: "A标签 作业",
            total: 3,
            peak: 1,
            status: JobLifecycleState.Printing,
            isTerminal: false,
            firstSeen: firstSeen,
            ended: null,
            category: "A品类",
            registeredQuantity: 1,
            needsReview: true);
        active.TemplateName = "模板A";
        var activeId = await db.Jobs.InsertAsync(active, default);
        Assert.True(activeId > 0);

        var readBack = await db.Jobs.GetByIdAsync(activeId, default);
        Assert.NotNull(readBack);
        Assert.Equal(active.JobKey, readBack!.JobKey);
        Assert.Equal("A标签 作业", readBack.DocumentName);
        Assert.Equal("模板A", readBack.TemplateName);
        Assert.Equal(JobLifecycleState.Printing, readBack.Status);
        Assert.Equal((uint)JobStatusFlags.Printing, readBack.LastJobStatusFlags);
        Assert.Equal(1, readBack.PagesPrintedPeak);
        Assert.Single(await db.Jobs.GetActiveAsync(default));
        Assert.Equal(activeId, (await db.Jobs.GetByKeyAsync(active.JobKey, default))!.Id);

        active.Notes = "人工备注";
        active.TemplateName = "模板B";
        active.LastUpdatedUtc = firstSeen.AddSeconds(10);
        await db.Jobs.UpdateAsync(active, default);
        Assert.Equal("人工备注", (await db.Jobs.GetByIdAsync(activeId, default))!.Notes);
        Assert.Equal("模板B", (await db.Jobs.GetByIdAsync(activeId, default))!.TemplateName);

        var terminal = BuildJob(
            printer: "P2",
            jobId: 2,
            document: "普通文档",
            total: 10,
            peak: 10,
            status: JobLifecycleState.Completed,
            isTerminal: true,
            firstSeen: firstSeen.AddMinutes(1),
            ended: firstSeen.AddMinutes(2),
            category: "未分类",
            registeredQuantity: 10,
            needsReview: false);
        terminal.QuantitySource = QuantitySource.Manual;
        terminal.QuantityConfidence = QuantityConfidence.Confirmed;
        var terminalId = await db.Jobs.InsertAsync(terminal, default);

        var terminalOnly = await db.Jobs.QueryAsync(new JobQuery { Limit = 100 }, default);
        Assert.Single(terminalOnly);
        Assert.Equal(terminalId, terminalOnly[0].Id);
        var all = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        Assert.Equal(2, all.Count);
        Assert.Empty(await db.Jobs.QueryAsync(new JobQuery { Search = "不存在", IncludeActive = true }, default));
        Assert.Single(await db.Jobs.QueryAsync(new JobQuery { Search = "A标签", IncludeActive = true }, default));
        Assert.Single(await db.Jobs.QueryAsync(new JobQuery { Search = "模板B", IncludeActive = true }, default));
        Assert.Single(await db.Jobs.QueryAsync(new JobQuery { PrinterName = "P2" }, default));
        Assert.Single(await db.Jobs.QueryAsync(new JobQuery { Category = "未分类" }, default));
        Assert.Single(await db.Jobs.QueryAsync(new JobQuery { Status = JobLifecycleState.Completed }, default));
        Assert.Single(await db.Jobs.QueryAsync(new JobQuery { OnlyNeedsReview = true, IncludeActive = true }, default));
        Assert.Single(await db.Jobs.QueryAsync(new JobQuery
        {
            FromUtc = firstSeen.AddSeconds(1),
            ToUtc = firstSeen.AddMinutes(5),
            IncludeActive = true,
        }, default));
        Assert.Equal(2, (await db.Jobs.GetPrinterNamesAsync(default)).Count);
        Assert.Contains("未分类", await db.Jobs.GetCategoriesAsync(default));

        var summary = await db.Jobs.GetSummaryAsync(firstSeen.AddMinutes(-1), firstSeen.AddMinutes(5), default);
        Assert.Equal(1, summary.JobCount);
        Assert.Equal(10, summary.RegisteredQuantity);
        Assert.Equal(1, summary.CompletedCount);
        Assert.Equal(0, summary.CancelledCount);
        var categoryStats = await db.Jobs.GetCategoryStatsAsync(firstSeen.AddMinutes(-1), firstSeen.AddMinutes(5), default);
        var categoryStat = Assert.Single(categoryStats);
        Assert.Equal("未分类", categoryStat.Category);
        Assert.Equal(10, categoryStat.RegisteredQuantity);
        var printerStats = await db.Jobs.GetPrinterStatsAsync(firstSeen.AddMinutes(-1), firstSeen.AddMinutes(5), default);
        Assert.Equal("P2", Assert.Single(printerStats).PrinterName);

        var audit = new List<AuditLogRecord>
        {
            new()
            {
                JobDbId = terminalId, JobKey = terminal.JobKey, Action = "手工修正", FieldName = "笔记",
                OldValue = "", NewValue = "a", OperatorName = "tester", OperatedAtUtc = firstSeen.AddMinutes(3),
            },
            new()
            {
                JobDbId = terminalId, JobKey = terminal.JobKey, Action = "手工修正", FieldName = "登记数量",
                OldValue = "0", NewValue = "10", OperatorName = "tester", OperatedAtUtc = firstSeen.AddMinutes(4),
            },
        };
        await db.Audit.AddRangeAsync(audit, default);
        var auditRows = await db.Audit.GetByJobAsync(terminalId, default);
        Assert.Equal(2, auditRows.Count);
        Assert.Equal("登记数量", auditRows[1].FieldName);

        var created = new PrintEventRecord
        {
            JobDbId = activeId, JobKey = active.JobKey, PrinterName = "P1", JobId = 1, DocumentName = active.DocumentName,
            EventType = PrintEventType.Created, EventTimeUtc = firstSeen, RecordedAtUtc = firstSeen,
            Source = EventSource.Spooler,
        };
        await db.Events.InsertAsync(created, default);
        var keyed = new PrintEventRecord
        {
            JobDbId = activeId, JobKey = active.JobKey, PrinterName = "P1", JobId = 1, DocumentName = active.DocumentName,
            EventType = PrintEventType.PaperOut, EventTimeUtc = firstSeen.AddSeconds(1), RecordedAtUtc = firstSeen.AddSeconds(1),
            Source = EventSource.EventLog, SourceEventKey = "abc|1|PaperOut",
        };
        Assert.True(await db.Events.InsertAsync(keyed, default) > 0);
        var duplicate = new PrintEventRecord
        {
            JobDbId = activeId, JobKey = active.JobKey, PrinterName = "P1", JobId = 1, DocumentName = active.DocumentName,
            EventType = PrintEventType.PaperOut, EventTimeUtc = firstSeen.AddSeconds(1), RecordedAtUtc = firstSeen.AddSeconds(1),
            Source = EventSource.EventLog, SourceEventKey = "abc|1|PaperOut",
        };
        Assert.Equal(0, await db.Events.InsertAsync(duplicate, default));
        Assert.Equal(2, (await db.Events.GetByJobAsync(activeId, default)).Count);
        Assert.Single(await db.Events.QueryAsync(new EventQuery { OnlyAnomalies = true }, default));
        Assert.Equal(2, (await db.Events.QueryAsync(new EventQuery
        {
            OnlyAnomalies = false, Search = "A标签", Limit = 100,
        }, default)).Count);

        var rules = await db.Rules.GetAllAsync(default);
        Assert.Contains(rules, rule => rule.Keyword == "A标签" && rule.Category == "A品类");
        await db.Rules.ReplaceAllAsync(new[]
        {
            new CategoryRule { Category = "B品类", Keyword = "B标签", Priority = 5, Enabled = true },
            new CategoryRule { Category = "C品类", Keyword = "C标签", Priority = 20, Enabled = false },
            new CategoryRule { Category = " ", Keyword = "ignored", Priority = 30, Enabled = true },
        }, default);
        var replaced = await db.Rules.GetAllAsync(default);
        Assert.Equal(2, replaced.Count);
        Assert.Equal("B品类", replaced[0].Category);
        Assert.False(replaced[1].Enabled);

        await db.SettingsRepo.SetAsync("test.key", "{\"a\":1}", default);
        Assert.Equal("{\"a\":1}", await db.SettingsRepo.GetAsync("test.key", default));
        await db.SettingsRepo.DeleteAsync("test.key", default);
        Assert.Null(await db.SettingsRepo.GetAsync("test.key", default));

        var printer = new PrinterSnapshot
        {
            PrinterName = "P1", PortName = "USB001", DriverName = "Driver", StatusFlags = PrinterStatusFlags.PaperOut,
        };
        await db.Printers.UpsertAsync(printer, firstSeen, firstSeen, default);
        printer.StatusFlags = 0;
        printer.PortName = "USB002";
        await db.Printers.UpsertAsync(printer, firstSeen.AddMinutes(1), firstSeen.AddMinutes(2), default);
        var storedPrinter = Assert.Single(await db.Printers.GetAllAsync(default));
        Assert.Equal("USB002", storedPrinter.PortName);
        Assert.Equal(0u, storedPrinter.StatusFlags);
        Assert.Equal(firstSeen, storedPrinter.FirstSeenUtc);
        Assert.Equal(firstSeen.AddMinutes(2), storedPrinter.LastSeenUtc);
        Assert.Single(await db.Jobs.FindByPrinterAndJobIdAsync("P1", 1, default));
        Assert.Single(await db.Jobs.FindRecentByJobIdAsync("P1", 1, firstSeen.AddMinutes(-1), default));
    }

    [Fact]
    public void CsvExporter_EscapesFieldsAndProtectsAgainstFormulaInjection()
    {
        var path = TestPaths.NewFile("csv");
        try
        {
            var job = BuildJob(
                printer: "打印机,一号",
                jobId: 7,
                document: "标签, \"特殊\"\n文档",
                total: 2,
                peak: 2,
                status: JobLifecycleState.Completed,
                isTerminal: true,
                firstSeen: new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc),
                ended: new DateTime(2026, 12, 17, 2, 1, 0, DateTimeKind.Utc),
                category: "A品类",
                registeredQuantity: 2,
                needsReview: false);
            job.ErrorMessage = "备注, \"带引号\"";
            job.TemplateName = "A标签模板";
            new PrintExportService(TimeZoneInfo.Utc).ExportJobsCsv(path, new[] { job });

            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.Length > 3);
            Assert.Equal(0xEF, bytes[0]);
            Assert.Equal(0xBB, bytes[1]);
            Assert.Equal(0xBF, bytes[2]);
            var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            Assert.StartsWith("\"品类\",\"文档名\",\"标签模板\",\"打印机\"", text);
            Assert.Contains("\"A品类\",\"标签, \"\"特殊\"\"\n文档\",\"A标签模板\",\"打印机,一号\"", text);
            Assert.Contains("\"2\",\"已确认\",\"实际已打印页数\",\"已完成\"", text);
            Assert.Contains("\"已完成\",\"否\",\"\",\"否\"", text);
            Assert.Contains("\"备注, \"\"带引号\"\"\"", text);
        }
        finally
        {
            TryDelete(path);
        }

        var guardedPath = TestPaths.NewFile("csv");
        try
        {
            CsvWriter.Write(guardedPath, new[] { "名称", "数量" },
                new[] { (IReadOnlyList<object?>)new object?[] { "=1+1", 12 } });
            var text = File.ReadAllText(guardedPath);
            Assert.Contains("\"'=1+1\",\"12\"", text);
        }
        finally
        {
            TryDelete(guardedPath);
        }
    }

    [Fact]
    public void EventsCsv_KeepsErrorDescription_AndOmitsErrorCode()
    {
        var path = TestPaths.NewFile("csv");
        try
        {
            var record = new PrintEventRecord
            {
                EventTimeUtc = new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc),
                PrinterName = "测试打印机",
                DocumentName = "A标签",
                JobId = 18,
                EventType = PrintEventType.Error,
                ErrorCode = "JOB=0x0;PRINTER=0x2000000",
                ErrorDescription = "打印机状态：离线",
                Pages = 0,
                Source = EventSource.Spooler,
                Notes = "测试备注",
            };

            new PrintExportService(TimeZoneInfo.Utc).ExportEventsCsv(path, new[] { record });

            var text = File.ReadAllText(path, Encoding.UTF8);
            Assert.DoesNotContain("错误代码", text);
            Assert.Contains("\"错误描述\"", text);
            Assert.Contains("\"打印机状态：离线\"", text);
            Assert.DoesNotContain("JOB=0x0", text);
            Assert.DoesNotContain("PRINTER=0x2000000", text);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void XlsxExporter_ProducesValidOpenXmlPackageWithExpectedSheets()
    {
        var path = TestPaths.NewFile("xlsx");
        try
        {
            var job = BuildJob(
                printer: "测试打印机",
                jobId: 8,
                document: "A标签_XLSX",
                total: 3,
                peak: 3,
                status: JobLifecycleState.Completed,
                isTerminal: true,
                firstSeen: new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc),
                ended: new DateTime(2026, 12, 17, 2, 1, 0, DateTimeKind.Utc),
                category: "A品类",
                registeredQuantity: 3,
                needsReview: false);
            var exporter = new PrintExportService(TimeZoneInfo.Utc);
            job.TemplateName = "A标签_XLSX模板";
            exporter.ExportJobsXlsx(path, new[] { job });

            using (var archive = ZipFile.OpenRead(path))
            {
                var names = archive.Entries.Select(entry => entry.FullName).ToList();
                Assert.Contains("[Content_Types].xml", names);
                Assert.Contains("xl/workbook.xml", names);
                Assert.Contains("xl/styles.xml", names);
                Assert.Contains("xl/worksheets/sheet1.xml", names);
                var sheetXml = ReadEntry(archive, "xl/worksheets/sheet1.xml");
                var document = XDocument.Parse(sheetXml);
                Assert.Contains("A标签_XLSX", sheetXml);
                Assert.Contains("A标签_XLSX模板", sheetXml);
                Assert.Contains("inlineStr", sheetXml);
                Assert.NotNull(document.Root);
            }

            var statsPath = TestPaths.NewFile("xlsx");
            try
            {
                exporter.ExportStatisticsXlsx(
                    statsPath,
                    "2026-12-17 至 2026-12-17",
                    new DateTime(2026, 12, 17),
                    new DateTime(2026, 12, 18),
                    new JobStatisticsSummary { JobCount = 3, RegisteredQuantity = 12, CompletedCount = 2 },
                    new JobStatisticsSummary { JobCount = 1, RegisteredQuantity = 4 },
                    new[]
                    {
                        new CategoryStat { Category = "A品类", JobCount = 2, RegisteredQuantity = 8 },
                    },
                    new[]
                    {
                        new PrinterStat { PrinterName = "测试打印机", JobCount = 3, RegisteredQuantity = 12 },
                    },
                    new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc));
                using var archive = ZipFile.OpenRead(statsPath);
                var workbook = XDocument.Parse(ReadEntry(archive, "xl/workbook.xml"));
                var sheetNames = workbook.Descendants().Where(e => e.Name.LocalName == "sheet")
                    .Select(e => e.Attribute("name")?.Value)
                    .ToList();
                Assert.Equal(new[] { "概览", "品类统计", "打印机统计" }, sheetNames);
                Assert.Contains("xl/worksheets/sheet3.xml", archive.Entries.Select(e => e.FullName));
                Assert.Contains("今日打印数量", ReadEntry(archive, "xl/worksheets/sheet1.xml"));
                Assert.Contains("A品类", ReadEntry(archive, "xl/worksheets/sheet2.xml"));
                Assert.Contains("测试打印机", ReadEntry(archive, "xl/worksheets/sheet3.xml"));
            }
            finally
            {
                TryDelete(statsPath);
            }
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void ExportFieldCatalog_DefaultPresetsFocusOnLabelAndQuantity()
    {
        Assert.Equal(new[] { "label", "quantity" }, ExportFieldCatalog.JobDefaultKeys);
        Assert.Equal(new[] { "label", "quantity" }, ExportFieldCatalog.LabelDefaultKeys);
        Assert.Equal(new[] { "category", "quantity" }, ExportFieldCatalog.CategoryDefaultKeys);
        Assert.Equal(new[] { "printer", "quantity" }, ExportFieldCatalog.PrinterDefaultKeys);
        Assert.Equal(new[] { "time", "document", "eventType", "error", "pages" }, ExportFieldCatalog.EventDefaultKeys);
        Assert.Equal(new[] { ExportFieldCatalog.SheetLabel }, ExportFieldCatalog.StatisticsDefaultSheets);
        Assert.Equal(ExportFieldCatalog.JobOptions.Count, ExportFieldCatalog.JobPresets[^1].Keys.Count);
        Assert.Contains("label", ExportFieldCatalog.StatisticsPresets[0].Keys);
        Assert.Contains("quantity", ExportFieldCatalog.StatisticsPresets[0].Keys);
        Assert.Contains(ExportFieldCatalog.SheetLabel, ExportFieldCatalog.StatisticsPresets[0].Keys);

        // 未知字段被忽略、顺序按选项顺序、全不选时回退到旧版完整字段。
        var resolved = ExportFieldCatalog.Resolve(
            ExportFieldCatalog.JobOptions,
            new[] { "quantity", "not-a-field", "label" },
            ExportFieldCatalog.JobLegacyKeys);
        Assert.Equal(new[] { "label", "quantity" }, resolved);
        Assert.Equal(ExportFieldCatalog.JobLegacyKeys,
            ExportFieldCatalog.Resolve(ExportFieldCatalog.JobOptions, Array.Empty<string>(), ExportFieldCatalog.JobLegacyKeys));
        Assert.Equal(new[] { "标签名称", "登记数量" },
            ExportFieldCatalog.Headers(ExportFieldCatalog.JobOptions, resolved));
    }

    [Fact]
    public void JobsCsv_SelectedLabelAndQuantity_OmitsJobIdPrinterAndOtherColumns()
    {
        var path = TestPaths.NewFile("csv");
        try
        {
            var job = BuildJob(
                printer: "P-测试打印机",
                jobId: 42,
                document: "原始文档名",
                total: 24,
                peak: 24,
                status: JobLifecycleState.Completed,
                isTerminal: true,
                firstSeen: new DateTime(2026, 12, 22, 2, 0, 0, DateTimeKind.Utc),
                ended: new DateTime(2026, 12, 22, 2, 1, 0, DateTimeKind.Utc),
                category: "A品类",
                registeredQuantity: 24,
                needsReview: false);
            job.TemplateName = "示例标签";
            var fallbackJob = BuildJob(
                printer: "P-测试打印机",
                jobId: 43,
                document: "文档标签",
                total: 5,
                peak: 5,
                status: JobLifecycleState.Completed,
                isTerminal: true,
                firstSeen: new DateTime(2026, 12, 22, 2, 2, 0, DateTimeKind.Utc),
                ended: new DateTime(2026, 12, 22, 2, 3, 0, DateTimeKind.Utc),
                category: "A品类",
                registeredQuantity: 5,
                needsReview: false);

            new PrintExportService(TimeZoneInfo.Utc).ExportJobsCsv(
                path, new[] { job, fallbackJob }, ExportFieldCatalog.JobDefaultKeys);

            var text = File.ReadAllText(path, Encoding.UTF8);
            Assert.StartsWith("\"标签名称\",\"登记数量\"", text);
            Assert.Contains("\"示例标签\",\"24\"", text);
            Assert.Contains("\"文档标签\",\"5\"", text);
            Assert.DoesNotContain("JobId", text);
            Assert.DoesNotContain("P-测试打印机", text);
            Assert.DoesNotContain("A品类", text);
            Assert.DoesNotContain("原始文档名", text);
            Assert.Equal(3, text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void JobsXlsx_SelectedFieldSubset_WritesCleanSheetWithNumberFormatting()
    {
        var path = TestPaths.NewFile("xlsx");
        try
        {
            var job = BuildJob(
                printer: "P-测试打印机",
                jobId: 99,
                document: "原始文档名",
                total: 2500,
                peak: 2500,
                status: JobLifecycleState.Completed,
                isTerminal: true,
                firstSeen: new DateTime(2026, 12, 22, 2, 0, 0, DateTimeKind.Utc),
                ended: new DateTime(2026, 12, 22, 2, 1, 0, DateTimeKind.Utc),
                category: "A品类",
                registeredQuantity: 2500,
                needsReview: false);
            job.TemplateName = "示例标签";
            new PrintExportService(TimeZoneInfo.Utc).ExportJobsXlsx(
                path, new[] { job }, ExportFieldCatalog.JobDefaultKeys);

            using var archive = ZipFile.OpenRead(path);
            var sheetXml = ReadEntry(archive, "xl/worksheets/sheet1.xml");
            var stylesXml = ReadEntry(archive, "xl/styles.xml");
            Assert.Contains("标签名称", sheetXml);
            Assert.Contains("登记数量", sheetXml);
            Assert.Contains("<v>2500</v>", sheetXml);
            Assert.Contains("autoFilter ref=\"A1:B2\"", sheetXml);
            Assert.Contains("pane ySplit=\"1\"", sheetXml);
            Assert.Contains("formatCode=\"#,##0\"", stylesXml);
            Assert.DoesNotContain("JobId", sheetXml);
            Assert.DoesNotContain("P-测试打印机", sheetXml);
            Assert.DoesNotContain("A品类", sheetXml);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void EventsCsv_SelectedFields_OmitPrinterAndJobId()
    {
        var path = TestPaths.NewFile("csv");
        try
        {
            var record = new PrintEventRecord
            {
                EventTimeUtc = new DateTime(2026, 12, 22, 2, 0, 0, DateTimeKind.Utc),
                PrinterName = "P-测试打印机",
                DocumentName = "示例标签",
                JobId = 18,
                EventType = PrintEventType.Error,
                ErrorDescription = "打印机状态：离线",
                Pages = 0,
                Source = EventSource.Spooler,
                Notes = "测试备注",
            };
            new PrintExportService(TimeZoneInfo.Utc).ExportEventsCsv(
                path, new[] { record }, ExportFieldCatalog.EventDefaultKeys);

            var text = File.ReadAllText(path, Encoding.UTF8);
            Assert.StartsWith("\"事件时间\",\"文档名\",\"事件类型\",\"错误描述\",\"页数\"", text);
            Assert.Contains("\"打印机状态：离线\"", text);
            Assert.DoesNotContain("P-测试打印机", text);
            Assert.DoesNotContain("JobId", text);
            Assert.DoesNotContain("测试备注", text);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void StatisticsXlsx_LabelOnlyPreset_WritesSingleCleanSheet()
    {
        var path = TestPaths.NewFile("xlsx");
        try
        {
            var exporter = new PrintExportService(TimeZoneInfo.Utc);
            var summary = new JobStatisticsSummary { JobCount = 3, RegisteredQuantity = 2508, CompletedCount = 3 };
            var categories = new[] { new CategoryStat { Category = "A品类", JobCount = 3, RegisteredQuantity = 2508 } };
            var printers = new[] { new PrinterStat { PrinterName = "P-测试打印机", JobCount = 3, RegisteredQuantity = 2508 } };
            var labels = new[]
            {
                new LabelStat
                {
                    LabelName = "产品A",
                    JobCount = 2,
                    RegisteredQuantity = 2500,
                    TotalPages = 2500,
                    CompletedCount = 2,
                    AbnormalCount = 0,
                    LastPrintedAtUtc = new DateTime(2026, 12, 22, 2, 0, 0, DateTimeKind.Utc),
                },
                new LabelStat { LabelName = "产品B", JobCount = 1, RegisteredQuantity = 8 },
            };
            var preset = ExportFieldCatalog.StatisticsPresets[0];
            var sheetKeys = preset.Keys
                .Where(k => k.StartsWith(ExportFieldCatalog.SheetPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var labelKeys = preset.Keys
                .Where(k => !k.StartsWith(ExportFieldCatalog.SheetPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(new[] { ExportFieldCatalog.SheetLabel }, sheetKeys);
            Assert.Equal(new[] { "label", "quantity" }, labelKeys);

            exporter.ExportStatisticsXlsx(
                path,
                "2026-12-22 至 2026-12-22",
                new DateTime(2026, 12, 22),
                new DateTime(2026, 12, 23),
                summary,
                new JobStatisticsSummary(),
                categories,
                printers,
                new DateTime(2026, 12, 22, 3, 0, 0, DateTimeKind.Utc),
                labels,
                "全部打印机",
                sheetKeys,
                labelKeys);

            using var archive = ZipFile.OpenRead(path);
            var workbook = XDocument.Parse(ReadEntry(archive, "xl/workbook.xml"));
            var sheetNames = workbook.Descendants().Where(e => e.Name.LocalName == "sheet")
                .Select(e => e.Attribute("name")?.Value)
                .ToList();
            Assert.Equal(new[] { "标签文档汇总" }, sheetNames);
            var sheetXml = ReadEntry(archive, "xl/worksheets/sheet1.xml");
            Assert.Contains("标签/文档名", sheetXml);
            Assert.Contains("登记数量", sheetXml);
            Assert.Contains("产品A", sheetXml);
            Assert.Contains("<v>2500</v>", sheetXml);
            Assert.Contains("autoFilter ref=\"A1:B3\"", sheetXml);
            Assert.DoesNotContain("任务数", sheetXml);
            Assert.DoesNotContain("最近打印时间", sheetXml);
            Assert.DoesNotContain("概览", sheetXml);
            Assert.DoesNotContain("A品类", sheetXml);
            Assert.DoesNotContain("P-测试打印机", sheetXml);
            Assert.Contains("formatCode=\"#,##0\"", ReadEntry(archive, "xl/styles.xml"));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void StatsCsvExporters_SelectedColumns_OnlyWriteRequestedFields()
    {
        var labelPath = TestPaths.NewFile("csv");
        var categoryPath = TestPaths.NewFile("csv");
        var printerPath = TestPaths.NewFile("csv");
        try
        {
            var exporter = new PrintExportService(TimeZoneInfo.Utc);
            exporter.ExportLabelStatsCsv(labelPath, new[]
            {
                new LabelStat { LabelName = "产品A", JobCount = 2, RegisteredQuantity = 2500, TotalPages = 2500, CompletedCount = 2, AbnormalCount = 1 },
            }, ExportFieldCatalog.LabelDefaultKeys);
            exporter.ExportCategoryStatsCsv(categoryPath, new[]
            {
                new CategoryStat { Category = "A品类", JobCount = 2, RegisteredQuantity = 2500, TotalPages = 2500, CompletedCount = 2 },
            }, ExportFieldCatalog.CategoryDefaultKeys);
            exporter.ExportPrinterStatsCsv(printerPath, new[]
            {
                new PrinterStat { PrinterName = "P-测试打印机", JobCount = 2, RegisteredQuantity = 2500, CompletedCount = 2 },
            }, ExportFieldCatalog.PrinterDefaultKeys);

            var labelText = File.ReadAllText(labelPath, Encoding.UTF8);
            Assert.StartsWith("\"标签/文档名\",\"登记数量\"", labelText);
            Assert.Contains("\"产品A\",\"2500\"", labelText);
            Assert.DoesNotContain("任务数", labelText);
            Assert.DoesNotContain("异常数", labelText);

            var categoryText = File.ReadAllText(categoryPath, Encoding.UTF8);
            Assert.StartsWith("\"品类\",\"登记数量\"", categoryText);
            Assert.Contains("\"A品类\",\"2500\"", categoryText);
            Assert.DoesNotContain("总页数", categoryText);

            var printerText = File.ReadAllText(printerPath, Encoding.UTF8);
            Assert.StartsWith("\"打印机\",\"登记数量\"", printerText);
            Assert.Contains("\"P-测试打印机\",\"2500\"", printerText);
            Assert.DoesNotContain("取消数", printerText);
        }
        finally
        {
            TryDelete(labelPath);
            TryDelete(categoryPath);
            TryDelete(printerPath);
        }
    }

    [Fact]
    public void EventLogProfile_DefaultBindingsMatchDocumentedRoles()
    {
        var profile = new EventLogProfile();
        var bindings = profile.Bindings;
        Assert.True(bindings.TryGetValue(profile.OperationalLogName, out var operational));
        Assert.Equal(PrintLogEventRole.Completed, operational![307]);
        Assert.Equal(PrintLogEventRole.Paused, operational[308]);
        Assert.Equal(PrintLogEventRole.Resumed, operational[309]);
        Assert.Equal(PrintLogEventRole.Deleted, operational[310]);
        Assert.Equal(PrintLogEventRole.Deleting, operational[802]);
        Assert.True(bindings.TryGetValue(profile.FailureLogName, out var admin));
        Assert.Equal(PrintLogEventRole.Failed, admin![372]);

        var clone = profile.Clone();
        clone.CompletedEventIds.Clear();
        Assert.NotEmpty(profile.CompletedEventIds);
    }

    [Fact]
    public async Task SettingsService_RoundTripsAndNormalizesAppSettings()
    {
        using var db = TestDatabase.Create();
        var paths = new LabelPrintCounter.Windows.Services.AppPaths(db.DirectoryPath, db.DirectoryPath);
        var service = new LabelPrintCounter.Windows.Services.SettingsService(db.SettingsRepo, paths);
        var settings = service.CreateDefault();
        Assert.Equal(7, settings.CacheRetentionDays);
        Assert.True(settings.AutoCleanCacheEnabled);
        Assert.False(settings.FirstRunCompleted);
        Assert.Equal(200, settings.PollIntervalMs);
        Assert.Equal(1000, settings.EventLogPollIntervalMs);
        settings.PollIntervalMs = 10;
        settings.EventLogPollIntervalMs = 10;
        settings.CacheRetentionDays = 999;
        settings.AutoCleanCacheEnabled = false;
        settings.FirstRunCompleted = true;
        settings.EventLogProfileShouldNormalize();
        await service.SaveAsync(settings);
        var loaded = await service.LoadAsync();
        Assert.Equal(100, loaded.PollIntervalMs);
        Assert.Equal(1000, loaded.EventLogPollIntervalMs);
        Assert.Equal(365, loaded.CacheRetentionDays);
        Assert.False(loaded.AutoCleanCacheEnabled);
        Assert.True(loaded.FirstRunCompleted);
        Assert.Equal(paths.DefaultExportDirectory, loaded.ExportDirectory);
        Assert.Contains(307, loaded.EventLog.CompletedEventIds);
    }

    [Fact]
    public async Task SettingsService_LegacyDefaultRetention_MigratesOnceTo30DaysAndAllScopes()
    {
        using var db = TestDatabase.Create();
        var paths = new LabelPrintCounter.Windows.Services.AppPaths(db.DirectoryPath, db.DirectoryPath);
        var service = new LabelPrintCounter.Windows.Services.SettingsService(db.SettingsRepo, paths);
        // 模拟 v1.8.5–v1.8.9 旧默认：业务范围全不勾选、保留 180 天，JSON 中没有 CleanupDefaultsVersion。
        const string legacy = """
            {"DataRetentionDays":180,"AutoCleanBusinessEnabled":true,"AutoCleanCacheEnabled":true,
             "BackupBeforeCleanup":true,"CleanHistoryEnabled":false,"CleanEventsEnabled":false,
             "CleanAuditEnabled":false}
            """;
        await db.SettingsRepo.SetAsync(SettingsKeys.AppSettings, legacy, default);

        var migrated = await service.LoadAsync();

        Assert.Equal(30, migrated.DataRetentionDays);
        Assert.True(migrated.CleanHistoryEnabled);
        Assert.True(migrated.CleanEventsEnabled);
        Assert.True(migrated.CleanAuditEnabled);
        Assert.True(migrated.AutoCleanBusinessEnabled);
        Assert.True(migrated.AutoCleanCacheEnabled);
        Assert.True(migrated.BackupBeforeCleanup);
        Assert.Equal(LabelPrintCounter.Windows.Services.SettingsService.CurrentCleanupDefaultsVersion,
            migrated.CleanupDefaultsVersion);
        var persisted = await db.SettingsRepo.GetAsync(SettingsKeys.AppSettings, default);
        Assert.NotNull(persisted);
        Assert.Contains("\"CleanupDefaultsVersion\":2", persisted);

        // 用户迁移后主动关闭历史清理并改为 45 天；再次加载不得被默认迁移重新打开。
        migrated.CleanHistoryEnabled = false;
        migrated.DataRetentionDays = 45;
        await service.SaveAsync(migrated);
        var reloaded = await service.LoadAsync();
        Assert.False(reloaded.CleanHistoryEnabled);
        Assert.Equal(45, reloaded.DataRetentionDays);
        Assert.True(reloaded.CleanEventsEnabled);
    }

    [Fact]
    public async Task SettingsService_LegacyCustomRetention_EnablesDefaultScopesButKeepsCustomDays()
    {
        using var db = TestDatabase.Create();
        var paths = new LabelPrintCounter.Windows.Services.AppPaths(db.DirectoryPath, db.DirectoryPath);
        var service = new LabelPrintCounter.Windows.Services.SettingsService(db.SettingsRepo, paths);
        const string legacy = """
            {"DataRetentionDays":90,"AutoCleanBusinessEnabled":false,"AutoCleanCacheEnabled":false,
             "BackupBeforeCleanup":false,"CleanHistoryEnabled":false,"CleanEventsEnabled":false,
             "CleanAuditEnabled":false}
            """;
        await db.SettingsRepo.SetAsync(SettingsKeys.AppSettings, legacy, default);

        var migrated = await service.LoadAsync();

        Assert.Equal(90, migrated.DataRetentionDays);
        Assert.True(migrated.CleanHistoryEnabled);
        Assert.True(migrated.CleanEventsEnabled);
        Assert.True(migrated.CleanAuditEnabled);
        Assert.True(migrated.AutoCleanBusinessEnabled);
        Assert.True(migrated.AutoCleanCacheEnabled);
        Assert.True(migrated.BackupBeforeCleanup);
        Assert.Equal(LabelPrintCounter.Windows.Services.SettingsService.CurrentCleanupDefaultsVersion,
            migrated.CleanupDefaultsVersion);
    }

    [Fact]
    public async Task SettingsService_PersistsExportFieldPreferences_AndCloneIsIndependent()
    {
        using var db = TestDatabase.Create();
        var paths = new LabelPrintCounter.Windows.Services.AppPaths(db.DirectoryPath, db.DirectoryPath);
        var service = new LabelPrintCounter.Windows.Services.SettingsService(db.SettingsRepo, paths);
        var settings = service.CreateDefault();
        Assert.Empty(settings.ExportJobFields);
        Assert.Empty(settings.ExportStatisticsSheets);

        settings.ExportJobFields = new List<string> { " label ", "quantity", "label", "" };
        settings.ExportEventFields = new List<string> { "time", "document" };
        settings.ExportLabelFields = new List<string> { "label", "quantity" };
        settings.ExportCategoryFields = new List<string> { "category", "quantity" };
        settings.ExportPrinterFields = new List<string> { "printer", "quantity" };
        settings.ExportStatisticsSheets = new List<string> { "sheet:label" };
        var clone = settings.Clone();
        clone.ExportJobFields.Clear();
        clone.ExportStatisticsSheets.Add("sheet:category");

        await service.SaveAsync(settings);
        var loaded = await service.LoadAsync();

        Assert.Equal(new[] { "label", "quantity" }, loaded.ExportJobFields);
        Assert.Equal(new[] { "time", "document" }, loaded.ExportEventFields);
        Assert.Equal(new[] { "label", "quantity" }, loaded.ExportLabelFields);
        Assert.Equal(new[] { "category", "quantity" }, loaded.ExportCategoryFields);
        Assert.Equal(new[] { "printer", "quantity" }, loaded.ExportPrinterFields);
        Assert.Equal(new[] { "sheet:label" }, loaded.ExportStatisticsSheets);
        Assert.Equal(new[] { "label", "quantity" }, settings.ExportJobFields);
    }

    [Fact]
    public async Task DatabaseInitializer_MigratesV1Database_AddsTemplateColumnAndPreservesRows()
    {
        using var db = TestDatabase.Create();
        var job = BuildJob(
            printer: "P1",
            jobId: 50,
            document: "旧版本任务",
            total: 2,
            peak: 2,
            status: JobLifecycleState.Completed,
            isTerminal: true,
            firstSeen: new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc),
            ended: new DateTime(2026, 12, 17, 2, 1, 0, DateTimeKind.Utc),
            category: "A品类",
            registeredQuantity: 2,
            needsReview: false);
        var jobId = await db.Jobs.InsertAsync(job, default);

        // 模拟 v1 数据库：移除 v2 的列与索引，并把 user_version 回退为 1。
        using (var connection = db.Factory.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                DROP INDEX IF EXISTS ix_print_jobs_template;
                ALTER TABLE print_jobs DROP COLUMN template_name;
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
        }

        DatabaseInitializer.Initialize(db.Factory);

        using (var connection = db.Factory.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal(3L, Convert.ToInt64(command.ExecuteScalar()));

            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('print_jobs') WHERE name = 'template_name';";
            Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar()));

            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_print_jobs_template';";
            Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar()));
        }

        var migrated = await db.Jobs.GetByIdAsync(jobId, default);
        Assert.NotNull(migrated);
        Assert.Equal("旧版本任务", migrated!.DocumentName);
        Assert.Equal(string.Empty, migrated.TemplateName);
        Assert.Equal("A品类", migrated.Category);
        Assert.Equal(2, migrated.RegisteredQuantity);
    }

    private static PrintJobRecord BuildJob(
        string printer,
        int jobId,
        string document,
        int total,
        int peak,
        JobLifecycleState status,
        bool isTerminal,
        DateTime firstSeen,
        DateTime? ended,
        string category,
        int registeredQuantity,
        bool needsReview)
    {
        return new PrintJobRecord
        {
            JobKey = JobIdentity.BuildKey(printer, jobId, firstSeen),
            PrinterName = printer,
            JobId = jobId,
            DocumentName = document,
            UserName = "tester",
            SubmittedAtUtc = firstSeen,
            FirstSeenUtc = firstSeen,
            LastUpdatedUtc = ended ?? firstSeen,
            EndedAtUtc = ended,
            DisappearedAtUtc = ended,
            TotalPages = total,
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
            QuantityConfidence = quantityConfidenceFor(needsReview),
            NeedsReview = needsReview,
            Source = JobRecordSource.Spooler,
            ErrorMessage = string.Empty,
        };

        static QuantityConfidence quantityConfidenceFor(bool review) =>
            review ? QuantityConfidence.Estimated : QuantityConfidence.Confirmed;
    }

    private static string ReadEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }
}

internal static class SettingsTestExtensions
{
    public static void EventLogProfileShouldNormalize(this AppSettings settings)
    {
        settings.EventLog.CompletedEventIds.Add(-1);
        settings.EventLog.CompletedEventIds.Add(307);
        settings.MonitoredPrinters = new List<string> { " P1 ", "p1", "" };
    }
}

internal static class TestPaths
{
    public static string NewFile(string extension)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "test-temp");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"lpc-{Guid.NewGuid():N}.{extension}");
    }
}
