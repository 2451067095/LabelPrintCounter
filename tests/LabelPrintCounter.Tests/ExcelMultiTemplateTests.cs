using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Tests;

/// <summary>
/// Excel 2016 多模板工作簿：打印队列总页数为 0 时按模板页数兜底，并按同批次任务顺序
/// 将选中的多个子表依次对应到各自产品/模板名。
/// </summary>
public sealed class ExcelMultiTemplateTests
{
    [Fact]
    public async Task ExcelJob_WithZeroQueuePages_UsesTemplatePagesAndProductName()
    {
        using var db = TestDatabase.Create();
        var resolver = new DetailedTemplateResolver(_ =>
            new JobTemplateResolution("产品B", ExpectedPages: 1, SelectedSheetCount: 1));
        var harness = new EngineHarness(db, templateResolver: resolver);
        await harness.StartAsync();
        var submitted = harness.Clock.UtcNow;
        const string document = "示例模板.xlsx";

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(301, document, 0, 0, JobStatusFlags.Printing, submittedAtUtc: submitted))));

        var active = Assert.Single(await db.Jobs.GetActiveAsync(default));
        Assert.Equal("产品B", active.TemplateName);
        Assert.Equal(1, active.TotalPages);
        Assert.Equal(1, active.RegisteredQuantity);
        Assert.Equal(QuantitySource.TotalPagesEstimate, active.QuantitySource);
        Assert.Equal(QuantityConfidence.Pending, active.QuantityConfidence);
        Assert.Equal(0, resolver.Ordinals.Single());

        // Excel 2016 队列页数一直为 0，但状态已报告完成：按模板页数登记完成，数量不能是 0。
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(301, document, 0, 0, JobStatusFlags.Printed, submittedAtUtc: submitted))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await db.Jobs.FindRecentByDocumentAsync(
            TestData.PrinterName, document, harness.Clock.UtcNow.AddMinutes(-10), default));
        Assert.True(job.IsTerminal);
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Equal("产品B", job.TemplateName);
        Assert.Equal(1, job.TotalPages);
        Assert.Equal(1, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.TotalPagesEstimate, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, job.QuantityConfidence);
        Assert.True(job.NeedsReview);
        var events = await db.Events.GetByJobAsync(job.Id, default);
        Assert.Contains(events, e =>
            e.EventType == PrintEventType.Created && e.Notes.Contains("按模板页数估算", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MultiSheetBatch_MapsSelectedSheetsToConsecutiveJobs_AndKeepsRealPages()
    {
        using var db = TestDatabase.Create();
        var resolver = new DetailedTemplateResolver(request =>
        {
            var name = request.BatchOrdinal % 2 == 0 ? "产品C" : "产品B";
            return new JobTemplateResolution(name, ExpectedPages: 1, SelectedSheetCount: 2);
        });
        var harness = new EngineHarness(db, templateResolver: resolver);
        await harness.StartAsync();
        var submitted = harness.Clock.UtcNow;
        const string document = "示例模板.xlsx";

        // 两个选中子表：第一张队列页数 0（用模板 1 页兜底）；第二张队列报告 2 页（保留真实页数）。
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: new[]
            {
                TestData.Job(401, document, 0, 0, JobStatusFlags.Printing, submittedAtUtc: submitted),
                TestData.Job(402, document, 2, 0, JobStatusFlags.Printing, submittedAtUtc: submitted),
            })));

        var jobs = (await db.Jobs.GetActiveAsync(default)).OrderBy(job => job.JobId).ToList();
        Assert.Equal(2, jobs.Count);
        Assert.Equal(new[] { 0, 1 }, resolver.Ordinals);
        Assert.Equal("产品C", jobs[0].TemplateName);
        Assert.Equal("产品B", jobs[1].TemplateName);
        Assert.Equal(1, jobs[0].TotalPages);
        Assert.Equal(2, jobs[1].TotalPages);
        Assert.Equal(1, jobs[0].RegisteredQuantity);
        Assert.Equal(2, jobs[1].RegisteredQuantity);
    }

    private sealed class DetailedTemplateResolver : ILabelTemplateResolver
    {
        private readonly Func<JobTemplateResolutionRequest, JobTemplateResolution?> _handler;

        public DetailedTemplateResolver(Func<JobTemplateResolutionRequest, JobTemplateResolution?> handler)
        {
            _handler = handler;
        }

        public List<int> Ordinals { get; } = new();

        public Task<string?> ResolveAsync(JobTemplateResolutionRequest request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request)?.TemplateName);
        }

        public Task<JobTemplateResolution?> ResolveDetailedAsync(
            JobTemplateResolutionRequest request,
            CancellationToken cancellationToken)
        {
            Ordinals.Add(request.BatchOrdinal);
            return Task.FromResult(_handler(request));
        }
    }
}
