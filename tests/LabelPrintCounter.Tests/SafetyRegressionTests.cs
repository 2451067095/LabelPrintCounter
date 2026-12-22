using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Tests;

public sealed class SafetyRegressionTests
{
    [Fact]
    public void CancelAndFailure_NeverMultiplyProgress()
    {
        foreach (var copies in new[] { 2, 9, 10, 800, 20000, 32767, 50000 })
        foreach (var pages in new[] { 0, 1, 2, 12 })
        foreach (var outcome in new[] { EventLogOutcome.Cancelled, EventLogOutcome.Failed })
        {
            var job = new PrintJobRecord { TotalPages = 50000, PagesPrintedPeak = 1, Copies = copies,
                TemplateExpectedPages = pages, EventLogOutcome = outcome };
            Assert.Equal(1, PageCountResolver.ResolveProvisional(job).Quantity);
            Assert.Equal(1, JobFinalizationResolver.Resolve(job).RegisteredQuantity);
        }
    }

    [Fact]
    public void MissingTail_IsNotProofOfCompletion()
    {
        var job = new PrintJobRecord { TotalPages = 50000, PagesPrintedPeak = 49999, Copies = 50000 };
        Assert.Equal(49999, JobFinalizationResolver.Resolve(job).RegisteredQuantity);
        job.TotalPages = 0;
        Assert.Equal(49999, JobFinalizationResolver.Resolve(job).RegisteredQuantity);
    }

    [Fact]
    public void PartialProgress_WithOnePagePlaceholder_IsNotFullRun()
    {
        var job = new PrintJobRecord { TotalPages = 1, PagesPrintedPeak = 1, Copies = 20000,
            TemplateExpectedPages = 1, Status = JobLifecycleState.Printing };
        var result = JobFinalizationResolver.Resolve(job);
        Assert.Equal(JobLifecycleState.PendingConfirmation, result.Status);
        Assert.Equal(1, result.RegisteredQuantity);
    }

    [Fact]
    public void CompletionEvent_DoesNotShrinkPeakOrMultiplyExpandedQueue()
    {
        var job = new PrintJobRecord { TotalPages = 50000, PagesPrintedPeak = 50000,
            EventLogOutcome = EventLogOutcome.Completed, EventLogPages = 2, Copies = 50000 };
        Assert.Equal(50000, JobFinalizationResolver.Resolve(job).RegisteredQuantity);
        job.Copies = 1;
        job.TotalPages = 50000;
        job.PagesPrintedPeak = 30000;
        Assert.Equal(30000, JobFinalizationResolver.Resolve(job).RegisteredQuantity);
    }

    [Fact]
    public void Manual_IsPreservedInDecision()
    {
        var job = new PrintJobRecord { TotalPages = 100, PagesPrintedPeak = 100,
            QuantitySource = QuantitySource.Manual, RegisteredQuantity = 17, QuantityConfidence = QuantityConfidence.Confirmed };
        var result = JobFinalizationResolver.Resolve(job);
        Assert.Equal(17, result.RegisteredQuantity);
        Assert.Equal(QuantitySource.Manual, result.QuantitySource);
    }

    [Fact]
    public async Task Startup_TransientDisconnectKeepsSameRecord()
    {
        using var db = TestDatabase.Create();
        var first = new EngineHarness(db);
        await first.StartAsync();
        var snapshot = TestData.Job(8, "标签.xlsx", 20, 1, submittedAtUtc: first.Clock.UtcNow);
        await first.CycleAsync(TestData.Collection(TestData.Printer(jobs: snapshot)));
        var original = Assert.Single(await db.Jobs.GetActiveAsync(default));
        var restarted = new EngineHarness(db, startUtc: first.Clock.UtcNow.AddSeconds(15));
        restarted.Collector.Next = TestData.Collection(TestData.Printer(name: "另一台"));
        await restarted.StartAsync();
        Assert.True(restarted.Service.HasActiveJobs);
        snapshot.PagesPrinted = 20;
        await restarted.CycleAsync(TestData.Collection(TestData.Printer(jobs: snapshot)));
        await restarted.CycleAsync(TestData.Collection(TestData.Printer()));
        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 10 }, default));
        Assert.Equal(original.Id, job.Id);
        Assert.Equal(20, job.RegisteredQuantity);
    }

    [Fact]
    public async Task RenderingCopies_DoNotCrossPrinters()
    {
        using var db = TestDatabase.Create();
        var h = new EngineHarness(db, s => s.EventLogEnabled = true);
        await h.StartAsync();
        var time = h.Clock.UtcNow.AddSeconds(2);
        h.EventLog.Batches.Enqueue(new[]
        {
            new PrintLogEvent { LogName = "Microsoft-Windows-PrintService/Operational", EventId = 805,
                RecordId = 8001, TimeCreatedUtc = time.AddSeconds(-1), Role = PrintLogEventRole.Rendering,
                JobId = 401, Copies = 50000, PrinterName = "另一台" },
            TestData.CompletedEvent(time, 401, TestData.PrinterName, "A.xlsx", "tester", 1, recordId: 8002)
        });
        await h.CycleAsync(TestData.Collection(TestData.Printer()));
        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 10 }, default));
        Assert.Equal(1, job.RegisteredQuantity);
    }
}
