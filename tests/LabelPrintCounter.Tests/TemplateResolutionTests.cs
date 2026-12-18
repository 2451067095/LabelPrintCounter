using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Tests;

public sealed class TemplateResolutionTests
{
    private const string WorkbookDocument = "示例标签模板.xlsm.xlsx";

    [Fact]
    public async Task TemplateResolution_SetsTemplateName_AndUsesItForCategoryClassification()
    {
        using var db = TestDatabase.Create();
        await db.Rules.ReplaceAllAsync(new[]
        {
            new CategoryRule { Category = "产品E", Keyword = "产品E", Priority = 10, Enabled = true },
        }, default);
        var resolver = new FakeTemplateResolver
        {
            Handler = _ => "产品E蛋糕",
        };
        var harness = new EngineHarness(db, templateResolver: resolver);
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(801, WorkbookDocument, 3, 1, JobStatusFlags.Printing))));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(WorkbookDocument, job.DocumentName);
        Assert.Equal("产品E蛋糕", job.TemplateName);
        Assert.Equal("产品E", job.Category);
        Assert.Equal(CategorySource.Auto, job.CategorySource);
        var request = Assert.Single(resolver.Requests);
        Assert.Equal(WorkbookDocument, request.DocumentName);
        Assert.Equal(TestData.PrinterName, request.PrinterName);
    }

    [Fact]
    public async Task TemplateResolution_WhenInitiallyUnavailable_RetriesOnActiveUpdate()
    {
        using var db = TestDatabase.Create();
        var resolver = new FakeTemplateResolver();
        resolver.Results.Enqueue(null);
        resolver.Results.Enqueue("模板B");
        var harness = new EngineHarness(db, templateResolver: resolver);
        await harness.StartAsync();

        var job = TestData.Job(802, WorkbookDocument, 3, 1, JobStatusFlags.Printing);
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: job)));
        var first = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(string.Empty, first.TemplateName);

        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: job)));
        var second = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal("模板B", second.TemplateName);
        Assert.True(resolver.Requests.Count >= 2);
    }

    [Fact]
    public async Task TemplateResolution_WhenResolverThrows_DoesNotBlockRegistration()
    {
        using var db = TestDatabase.Create();
        var resolver = new FakeTemplateResolver { Throw = true };
        var harness = new EngineHarness(db, templateResolver: resolver);
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(803, WorkbookDocument, 2, 1, JobStatusFlags.Printing))));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(string.Empty, job.TemplateName);
        Assert.Equal(WorkbookDocument, job.DocumentName);
        Assert.Equal(JobLifecycleState.Printing, job.Status);
    }

    [Fact]
    public async Task ReprintDetection_UsesTemplateName_ToSeparateTemplatesInSameWorkbook()
    {
        using var db = TestDatabase.Create();
        var resolver = new FakeTemplateResolver();
        resolver.Results.Enqueue("模板B");
        resolver.Results.Enqueue("模板A");
        resolver.Results.Enqueue("模板B");
        var harness = new EngineHarness(db, templateResolver: resolver);
        await harness.StartAsync();

        // 任务 901：模板 B，打印部分页后消失（异常终态，可作为补打原任务）。
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(901, WorkbookDocument, 3, 1, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        var original = (await GetAllJobsAsync(db)).Single(j => j.JobId == 901);
        Assert.Equal("模板B", original.TemplateName);
        Assert.Equal(JobLifecycleState.PartiallyPrinted, original.Status);

        // 任务 902：同一工作簿但模板 A，不能误判为模板 B 的补打。
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(902, WorkbookDocument, 3, 1, JobStatusFlags.Printing))));
        var templateAJob = (await GetAllJobsAsync(db)).Single(j => j.JobId == 902);
        Assert.Equal("模板A", templateAJob.TemplateName);
        Assert.False(templateAJob.IsReprint);
        Assert.Null(templateAJob.ReprintOfJobId);
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        // 任务 903：模板 B 再次打印，应关联原任务 901。
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(903, WorkbookDocument, 3, 1, JobStatusFlags.Printing))));
        var reprint = (await GetAllJobsAsync(db)).Single(j => j.JobId == 903);
        Assert.Equal("模板B", reprint.TemplateName);
        Assert.True(reprint.IsReprint);
        Assert.Equal(original.Id, reprint.ReprintOfJobId);
    }

    [Fact]
    public async Task EventLogFallback_ResolvesTemplateNameForMissedJob()
    {
        using var db = TestDatabase.Create();
        var resolver = new FakeTemplateResolver { Handler = _ => "模板B" };
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        }, templateResolver: resolver);
        await harness.StartAsync();
        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            TestData.CompletedEvent(eventTime, 910, TestData.PrinterName, WorkbookDocument, "tester", 3, recordId: 9101),
        });

        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Equal("模板B", job.TemplateName);
        Assert.NotEmpty(resolver.Requests);
        Assert.Equal(eventTime, resolver.Requests[^1].SubmittedAtUtc);
    }

    private static async Task<IReadOnlyList<PrintJobRecord>> GetAllJobsAsync(TestDatabase db)
    {
        return await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 200 }, default);
    }
}
