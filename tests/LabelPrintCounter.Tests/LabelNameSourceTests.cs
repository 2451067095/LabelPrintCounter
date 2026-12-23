using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Tests;

/// <summary>标签名称来源：自动 / 单表用文件名 / 始终用文件名。</summary>
public sealed class LabelNameSourceTests
{
    [Fact]
    public async Task Auto_Default_StillUsesSheetNameForSingleSheet()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, templateResolver: new FixedSheetsResolver(new[] { new JobSheetInfo("产品甲", 1) }));
        await harness.StartAsync();

        await CompleteSingleAsync(harness, Job(1001, "客户标签.xlsx", 1, 1, copies: 1));

        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default));
        Assert.Equal("产品甲", job.TemplateName);
    }

    [Fact]
    public async Task SingleSheetFileName_WhenOneSheetSelected_UsesWorkbookFileName()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(
            db,
            s => s.LabelNameSource = LabelNameSource.SingleSheetFileName,
            templateResolver: new FixedSheetsResolver(new[] { new JobSheetInfo("Sheet1", 1) }));
        await harness.StartAsync();

        await CompleteSingleAsync(harness, Job(1002, "客户标签.xlsx", 1, 1, copies: 1));

        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default));
        Assert.Equal("客户标签.xlsx", job.TemplateName);
        Assert.Equal("客户标签.xlsx", job.DocumentName);
        Assert.Equal(1, job.RegisteredQuantity);
    }

    [Fact]
    public async Task SingleSheetFileName_WhenMultipleSheetsSelected_KeepsSheetSplit()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(
            db,
            s => s.LabelNameSource = LabelNameSource.SingleSheetFileName,
            templateResolver: new FixedSheetsResolver(new[] { new JobSheetInfo("产品甲", 1), new JobSheetInfo("产品乙", 1) }));
        await harness.StartAsync();

        await CompleteCombinedAsync(harness, Job(1003, "客户标签.xlsx", 2, 4, copies: 2));

        var jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        Assert.Equal(2, jobs.Count);
        Assert.Contains(jobs, job => job.TemplateName == "产品甲" && job.RegisteredQuantity == 2);
        Assert.Contains(jobs, job => job.TemplateName == "产品乙" && job.RegisteredQuantity == 2);
    }

    [Fact]
    public async Task FileNameFirst_SingleSheet_UsesFileName()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(
            db,
            s => s.LabelNameSource = LabelNameSource.FileNameFirst,
            templateResolver: new FixedSheetsResolver(new[] { new JobSheetInfo("工作表1", 1) }));
        await harness.StartAsync();

        await CompleteSingleAsync(harness, Job(1004, "客户订单标签.xlsx", 1, 1, copies: 1));

        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default));
        Assert.Equal("客户订单标签.xlsx", job.TemplateName);
        Assert.Equal(1, job.RegisteredQuantity);
    }

    [Fact]
    public async Task FileNameFirst_CombinedMultiSheet_CollapsesToSingleRowWithTotalQuantity()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(
            db,
            s => s.LabelNameSource = LabelNameSource.FileNameFirst,
            templateResolver: new FixedSheetsResolver(new[] { new JobSheetInfo("产品甲", 1), new JobSheetInfo("产品乙", 1) }));
        await harness.StartAsync();

        await CompleteCombinedAsync(harness, Job(1005, "客户标签.xlsx", 2, 6, copies: 3));

        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default));
        Assert.Equal("客户标签.xlsx", job.TemplateName);
        Assert.Equal(3, job.Copies);
        Assert.Equal(6, job.RegisteredQuantity);
        Assert.Equal(2, job.TotalPages);
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Contains("按文件名合并", job.Notes);
        Assert.Equal(QuantityConfidence.Estimated, job.QuantityConfidence);
        Assert.True(job.NeedsReview);
    }

    [Fact]
    public async Task FileNameFirst_ExcelPerCopyBatch_CollapsesToSingleRow()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(
            db,
            s => s.LabelNameSource = LabelNameSource.FileNameFirst,
            templateResolver: new FixedSheetsResolver(new[] { new JobSheetInfo("产品甲", 1), new JobSheetInfo("产品乙", 1) }));
        await harness.StartAsync();

        var printing = new[]
        {
            Job(1006, "客户标签.xlsx", 2, 0, copies: 1, flags: JobStatusFlags.Printing),
            Job(1007, "客户标签.xlsx", 2, 0, copies: 1, flags: JobStatusFlags.Printing),
        };
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: printing)));
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: printing.Select(job => WithFlags(job, JobStatusFlags.Printed)).ToArray())));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        for (var i = 0; i < 5; i++)
        {
            await harness.CycleAsync();
        }

        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default));
        Assert.Equal("客户标签.xlsx", job.TemplateName);
        Assert.Equal(2, job.Copies);
        Assert.Equal(4, job.RegisteredQuantity);
        Assert.Equal(2, job.TotalPages);
        Assert.Contains("按文件名合并", job.Notes);
    }

    [Fact]
    public async Task FileNameFirst_DesensitizedPrintDocument_FallsBackToSheetName()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(
            db,
            s => s.LabelNameSource = LabelNameSource.FileNameFirst,
            templateResolver: new FixedSheetsResolver(new[] { new JobSheetInfo("产品甲", 1) }));
        await harness.StartAsync();

        await CompleteSingleAsync(harness, Job(1008, "打印文档", 1, 1, copies: 1));

        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default));
        Assert.Equal("产品甲", job.TemplateName);
    }

    [Fact]
    public async Task Settings_RoundTripsLabelNameSourceAndNormalizesInvalidValue()
    {
        using var db = TestDatabase.Create();
        var paths = new LabelPrintCounter.Windows.Services.AppPaths(db.DirectoryPath, db.DirectoryPath);
        var service = new LabelPrintCounter.Windows.Services.SettingsService(db.SettingsRepo, paths);
        var settings = service.CreateDefault();
        Assert.Equal(LabelNameSource.Auto, settings.LabelNameSource);
        settings.LabelNameSource = LabelNameSource.SingleSheetFileName;
        await service.SaveAsync(settings);
        var raw = await db.SettingsRepo.GetAsync(SettingsKeys.AppSettings, default);
        Assert.Contains("\"LabelNameSource\":\"SingleSheetFileName\"", raw);
        var loaded = await service.LoadAsync();
        Assert.Equal(LabelNameSource.SingleSheetFileName, loaded.LabelNameSource);

        var invalid = new AppSettings { LabelNameSource = (LabelNameSource)99 };
        invalid.Normalize();
        Assert.Equal(LabelNameSource.Auto, invalid.LabelNameSource);
        Assert.Equal(LabelNameSource.Auto, invalid.Clone().LabelNameSource);
    }

    private static PrintJobSnapshot Job(
        int jobId,
        string document,
        int total,
        int printed,
        int copies,
        uint flags = 0)
    {
        var snapshot = TestData.Job(jobId, document, total, printed, flags);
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

    private static async Task CompleteSingleAsync(EngineHarness harness, PrintJobSnapshot completed)
    {
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: WithFlags(completed, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: completed)));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        await harness.CycleAsync();
    }

    private static async Task CompleteCombinedAsync(EngineHarness harness, PrintJobSnapshot completed)
    {
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: WithFlags(completed, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: completed)));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        for (var i = 0; i < 4; i++)
        {
            await harness.CycleAsync();
        }
    }

    private sealed class FixedSheetsResolver : ILabelTemplateResolver
    {
        private readonly IReadOnlyList<JobSheetInfo> _sheets;

        public FixedSheetsResolver(IReadOnlyList<JobSheetInfo> sheets) => _sheets = sheets;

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
