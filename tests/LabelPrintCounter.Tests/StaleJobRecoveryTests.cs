using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Tests;

public sealed class StaleJobRecoveryTests
{
    [Fact]
    public async Task Startup_ArchivesActiveJobsWhosePrinterNoLongerExists()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        var seenAt = harness.Clock.UtcNow.AddHours(-2);
        var stale = new PrintJobRecord
        {
            JobKey = JobIdentity.BuildKey("已移除打印机", 1, seenAt),
            PrinterName = "已移除打印机",
            JobId = 1,
            DocumentName = "旧任务.xlsx",
            Status = JobLifecycleState.Printing,
            TotalPages = 5,
            PagesPrinted = 5,
            PagesPrintedPeak = 5,
            FirstSeenUtc = seenAt,
            LastUpdatedUtc = seenAt,
        };
        var id = await db.Jobs.InsertAsync(stale, default);
        harness.Collector.Next = TestData.Collection(TestData.Printer(name: "现有打印机"));

        await harness.StartAsync();

        var updated = await db.Jobs.GetByIdAsync(id, default);
        Assert.NotNull(updated);
        Assert.True(updated!.IsTerminal, "打印机已不存在的活动任务不应继续占用活跃轮询。");
        Assert.Equal(JobLifecycleState.Completed, updated.Status);
        Assert.Equal(5, updated.RegisteredQuantity);
        Assert.False(harness.Service.HasActiveJobs);
        var events = await db.Events.GetByJobAsync(id, default);
        Assert.Contains(events, item => item.Notes.Contains("启动恢复", StringComparison.Ordinal) ||
                                        item.Notes.Contains("打印机不在本机", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PeriodicRecovery_ArchivesActiveJobAfterItsPrinterIsRemoved()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();
        var submitted = harness.Clock.UtcNow;
        var oldPrinter = TestData.Printer(name: "将被移除打印机",
            jobs: new[] { TestData.Job(1, "批量标签.xlsx", totalPages: 100, pagesPrinted: 100, submittedAtUtc: submitted, printer: "将被移除打印机") });
        await harness.CycleAsync(TestData.Collection(oldPrinter));
        var activeJobs = await db.Jobs.GetActiveAsync(default);
        var job = Assert.Single(activeJobs);

        // 6 分钟后，该打印机已从本机移除；只剩“现有打印机”。
        harness.Clock.Advance(TimeSpan.FromMinutes(6));
        harness.Collector.Next = TestData.Collection(TestData.Printer(name: "现有打印机"));
        await harness.Service.RunCycleAsync();
        Assert.True(harness.Service.HasActiveJobs);
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        await harness.Service.RunCycleAsync();

        var updated = await db.Jobs.GetByIdAsync(job.Id, default);
        Assert.NotNull(updated);
        Assert.True(updated!.IsTerminal, "运行中被移除的打印机上的任务应在定时恢复中归档。");
        Assert.Equal(100, updated.RegisteredQuantity);
        Assert.False(harness.Service.HasActiveJobs);
    }
}
