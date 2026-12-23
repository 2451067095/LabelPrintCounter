using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Tests;

/// <summary>多工作表批次：Excel 按份拆任务、WPS 多表合任务时按标签拆行/合并数量。</summary>
public sealed class MultiSheetBatchTests
{
    [Fact]
    public async Task WpsCombinedMultiSheetJob_SplitsIntoOneRowPerSheet_WithCopiesTimesPages()
    {
        using var db = TestDatabase.Create();
        var sheets = new[] { new JobSheetInfo("产品甲OK", 1), new JobSheetInfo("产品乙OK", 1) };
        var harness = new EngineHarness(db, templateResolver: new FixedSheetsResolver(sheets));
        await harness.StartAsync();

        await CompleteCombinedAsync(harness, Job(900, total: 2, printed: 6, copies: 3));

        var jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        Assert.Equal(2, jobs.Count);
        var first = jobs.Single(j => j.TemplateName == "产品甲OK");
        var second = jobs.Single(j => j.TemplateName == "产品乙OK");
        Assert.Equal(3, first.RegisteredQuantity);
        Assert.Equal(3, second.RegisteredQuantity);
        Assert.Equal(3, first.Copies);
        Assert.Equal(3, second.Copies);
        Assert.Equal(1, first.TotalPages);
        Assert.Equal(1, second.TotalPages);
        Assert.Equal(JobLifecycleState.Completed, first.Status);
        Assert.Equal(JobLifecycleState.Completed, second.Status);
        Assert.Equal(QuantityConfidence.Estimated, first.QuantityConfidence);
        Assert.True(first.NeedsReview);
        Assert.Contains("多工作表批次自动拆分", first.Notes);
        Assert.Contains("多工作表批次自动拆分", second.Notes);
        Assert.Equal(6, jobs.Sum(j => j.RegisteredQuantity));
        var childEvents = await db.Events.GetByJobAsync(second.Id, default);
        Assert.Contains(childEvents, e => e.EventType == PrintEventType.Completed && e.Notes.Contains("多工作表批次", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExcelMultiCopyBatch_MergesPerCopyJobs_IntoOneRowPerSheet()
    {
        using var db = TestDatabase.Create();
        var sheets = new[] { new JobSheetInfo("产品甲OK", 1), new JobSheetInfo("产品乙OK", 1) };
        var harness = new EngineHarness(db, templateResolver: new FixedSheetsResolver(sheets));
        await harness.StartAsync();

        // Excel 2 表 × 3 份：三份各提交一个 copies=1、2 页的物理任务（同一批，可能短暂重叠）。
        var copies = new[]
        {
            Job(910, total: 2, printed: 0, copies: 1, flags: JobStatusFlags.Printing),
            Job(911, total: 2, printed: 0, copies: 1, flags: JobStatusFlags.Printing),
            Job(912, total: 2, printed: 0, copies: 1, flags: JobStatusFlags.Printing),
        };
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: copies)));
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: copies.Select(s => WithFlags(s, JobStatusFlags.Printed)).ToArray())));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        await harness.CycleAsync();
        await harness.CycleAsync();
        await harness.CycleAsync();
        await harness.CycleAsync();

        var jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        Assert.Equal(2, jobs.Count);
        var first = jobs.Single(j => j.TemplateName == "产品甲OK");
        var second = jobs.Single(j => j.TemplateName == "产品乙OK");
        Assert.Equal(3, first.RegisteredQuantity);
        Assert.Equal(3, second.RegisteredQuantity);
        Assert.Equal(3, first.Copies);
        Assert.Equal(3, second.Copies);
        Assert.Equal(1, first.TotalPages);
        Assert.Equal(1, second.TotalPages);
        Assert.Equal(6, jobs.Sum(j => j.RegisteredQuantity));
        Assert.Contains("多工作表批次自动拆分", first.Notes);
        Assert.Contains("多工作表批次自动拆分", second.Notes);
    }

    [Fact]
    public async Task SingleCopyMultiSheetJob_SplitsIntoOnePerSheet_QuantityOne()
    {
        using var db = TestDatabase.Create();
        var sheets = new[] { new JobSheetInfo("产品甲OK", 1), new JobSheetInfo("产品乙OK", 1) };
        var harness = new EngineHarness(db, templateResolver: new FixedSheetsResolver(sheets));
        await harness.StartAsync();

        await CompleteCombinedAsync(harness, Job(920, total: 2, printed: 2, copies: 1));

        var jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, job =>
        {
            Assert.Equal(1, job.RegisteredQuantity);
            Assert.Equal(1, job.Copies);
            Assert.Equal(1, job.TotalPages);
            Assert.Equal(QuantityConfidence.Confirmed, job.QuantityConfidence);
            Assert.False(job.NeedsReview);
        });
        Assert.Equal(new[] { "产品甲OK", "产品乙OK" }, jobs.OrderBy(j => j.Id).Select(j => j.TemplateName).ToArray());
    }

    [Fact]
    public async Task MultiSheetWithDifferentPageCounts_AllocatesQuantityPerSheetPages()
    {
        using var db = TestDatabase.Create();
        var sheets = new[] { new JobSheetInfo("单页模板", 1), new JobSheetInfo("双页模板", 2) };
        var harness = new EngineHarness(db, templateResolver: new FixedSheetsResolver(sheets));
        await harness.StartAsync();

        await CompleteCombinedAsync(harness, Job(930, total: 3, printed: 6, copies: 2));

        var jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        Assert.Equal(2, jobs.Count);
        Assert.Equal(2, jobs.Single(j => j.TemplateName == "单页模板").RegisteredQuantity);
        Assert.Equal(4, jobs.Single(j => j.TemplateName == "双页模板").RegisteredQuantity);
        Assert.Equal(6, jobs.Sum(j => j.RegisteredQuantity));
    }

    [Fact]
    public async Task WpsSeparatePerSheetJobs_AreNotSplit()
    {
        using var db = TestDatabase.Create();
        var sheets = new[] { new JobSheetInfo("产品甲OK", 1), new JobSheetInfo("产品乙OK", 1) };
        var harness = new EngineHarness(db, templateResolver: new FixedSheetsResolver(sheets));
        await harness.StartAsync();

        // WPS 逐表提交：每个任务只有 1 页、copies=3；即使桥接上报选中的 2 个表，也不能误拆。
        await CompleteCombinedAsync(harness, Job(940, total: 1, printed: 3, copies: 3));

        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default));
        Assert.Equal(3, job.RegisteredQuantity);
        Assert.Equal(1, job.TotalPages);
        Assert.Equal(3, job.Copies);
        Assert.DoesNotContain("多工作表批次自动拆分", job.Notes);
    }

    [Fact]
    public async Task PendingMultiSheetJob_IsNotSplitUntilCompleted()
    {
        using var db = TestDatabase.Create();
        var sheets = new[] { new JobSheetInfo("产品甲OK", 1), new JobSheetInfo("产品乙OK", 1) };
        var harness = new EngineHarness(db, templateResolver: new FixedSheetsResolver(sheets));
        await harness.StartAsync();
        var printing = Job(950, total: 2, printed: 0, copies: 3, flags: JobStatusFlags.Printing);

        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: printing)));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        await harness.CycleAsync();
        await harness.CycleAsync();

        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default));
        Assert.Equal(JobLifecycleState.PendingConfirmation, job.Status);
        Assert.Equal(2, job.RegisteredQuantity);
        Assert.DoesNotContain("多工作表批次自动拆分", job.Notes);
    }

    [Fact]
    public async Task LateCompletedEvent_AfterMultiSheetSplit_OnlyAddsEvidence()
    {
        using var db = TestDatabase.Create();
        var sheets = new[] { new JobSheetInfo("产品甲OK", 1), new JobSheetInfo("产品乙OK", 1) };
        var harness = new EngineHarness(db, s => s.EventLogEnabled = true, templateResolver: new FixedSheetsResolver(sheets));
        await harness.StartAsync();

        var completed = Job(960, total: 2, printed: 6, copies: 3);
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: WithFlags(completed, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: completed)));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        for (var i = 0; i < 8; i++)
        {
            await harness.CycleAsync();
        }

        var jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, job => Assert.Equal(3, job.RegisteredQuantity));

        var late = TestData.CompletedEvent(
            harness.Clock.UtcNow.AddSeconds(-1),
            960,
            TestData.PrinterName,
            "多表模板.xlsx",
            "tester",
            6,
            recordId: 900);
        late.Copies = 3;
        harness.EventLog.Batches.Enqueue(new[] { late });
        await harness.CycleAsync();
        await harness.CycleAsync();

        jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, job => Assert.Equal(3, job.RegisteredQuantity));
        Assert.Equal(6, jobs.Sum(job => job.RegisteredQuantity));
    }

    [Fact]
    public async Task LateCompletedEvent_ForMergedExcelJob_DoesNotCreateDuplicateRow()
    {
        using var db = TestDatabase.Create();
        var sheets = new[] { new JobSheetInfo("产品甲OK", 1), new JobSheetInfo("产品乙OK", 1) };
        var harness = new EngineHarness(db, s => s.EventLogEnabled = true, templateResolver: new FixedSheetsResolver(sheets));
        await harness.StartAsync();

        var printing = new[]
        {
            Job(970, total: 2, printed: 0, copies: 1, flags: JobStatusFlags.Printing),
            Job(971, total: 2, printed: 0, copies: 1, flags: JobStatusFlags.Printing),
        };
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: printing)));
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: printing.Select(job => WithFlags(job, JobStatusFlags.Printed)).ToArray())));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        for (var i = 0; i < 8; i++)
        {
            await harness.CycleAsync();
        }

        var jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, job => Assert.Equal(2, job.RegisteredQuantity));

        // jobId=971 的物理任务已合并删除；迟到的 307 只能作为核对证据，不能再补一条任务。
        var late = TestData.CompletedEvent(
            harness.Clock.UtcNow.AddSeconds(-8),
            971,
            TestData.PrinterName,
            "多表模板.xlsx",
            "tester",
            2,
            recordId: 901);
        harness.EventLog.Batches.Enqueue(new[] { late });
        await harness.CycleAsync();
        await harness.CycleAsync();

        jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        Assert.Equal(2, jobs.Count);
        Assert.Equal(4, jobs.Sum(job => job.RegisteredQuantity));
        Assert.All(jobs, job => Assert.Equal(2, job.RegisteredQuantity));
    }

    private static PrintJobSnapshot Job(
        int jobId,
        int total,
        int printed,
        int copies,
        uint flags = 0)
    {
        var snapshot = TestData.Job(jobId, "多表模板.xlsx", total, printed, flags);
        snapshot.Copies = copies;
        return snapshot;
    }

    private static PrintJobSnapshot WithFlags(PrintJobSnapshot source, uint flags)
    {
        return new PrintJobSnapshot
        {
            PrinterName = source.PrinterName,
            JobId = source.JobId,
            DocumentName = source.DocumentName,
            UserName = source.UserName,
            TotalPages = source.TotalPages,
            PagesPrinted = source.PagesPrinted,
            StatusFlags = flags,
            SubmittedAtUtc = source.SubmittedAtUtc,
            PortName = source.PortName,
            DriverName = source.DriverName,
            Copies = source.Copies,
        };
    }

    /// <summary>先打印中、再已打印、再消失，让任务按真实生命周期完成；随后空转等待批次空闲并拆分。</summary>
    private static async Task CompleteCombinedAsync(EngineHarness harness, PrintJobSnapshot completed)
    {
        var printing = WithFlags(completed, JobStatusFlags.Printing);
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: printing)));
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: completed)));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        await harness.CycleAsync();
        await harness.CycleAsync();
        await harness.CycleAsync();
        await harness.CycleAsync();
    }

    private sealed class FixedSheetsResolver : ILabelTemplateResolver
    {
        private readonly IReadOnlyList<JobSheetInfo> _sheets;

        public FixedSheetsResolver(IReadOnlyList<JobSheetInfo> sheets)
        {
            _sheets = sheets;
        }

        public Task<string?> ResolveAsync(JobTemplateResolutionRequest request, CancellationToken cancellationToken)
            => Task.FromResult<string?>(_sheets[request.BatchOrdinal % _sheets.Count].Name);

        public Task<JobTemplateResolution?> ResolveDetailedAsync(
            JobTemplateResolutionRequest request,
            CancellationToken cancellationToken)
        {
            var index = request.BatchOrdinal < 0 ? 0 : request.BatchOrdinal % _sheets.Count;
            var sheet = _sheets[index];
            return Task.FromResult<JobTemplateResolution?>(new JobTemplateResolution(
                sheet.Name,
                sheet.PageCount > 0 ? sheet.PageCount : null,
                _sheets.Count,
                _sheets));
        }
    }
}
