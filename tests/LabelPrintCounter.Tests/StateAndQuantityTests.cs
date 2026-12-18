using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Tests;

public sealed class StateAndQuantityTests
{
    [Fact]
    public void DetermineObservedState_PrefersPaperOutOverError()
    {
        var job = Snapshot(JobStatusFlags.PaperOut | JobStatusFlags.Error | JobStatusFlags.Printing);
        var printer = TestData.Printer();

        var state = JobStateMachine.DetermineObservedState(job, printer, JobLifecycleState.Printing, isNew: false);

        Assert.Equal(JobLifecycleState.PaperOut, state);
    }

    [Fact]
    public void DetermineObservedState_UsesPrinterStatusWhenJobFlagsAreEmpty()
    {
        var job = Snapshot(0);
        var printer = TestData.Printer(PrinterStatusFlags.Offline);

        var state = JobStateMachine.DetermineObservedState(job, printer, JobLifecycleState.Queued, isNew: false);

        Assert.Equal(JobLifecycleState.Offline, state);
    }

    [Fact]
    public void DetermineObservedState_DeletingWins()
    {
        var job = Snapshot(JobStatusFlags.Deleting | JobStatusFlags.Error | JobStatusFlags.Printing);
        var printer = TestData.Printer(PrinterStatusFlags.PaperOut);

        var state = JobStateMachine.DetermineObservedState(job, printer, JobLifecycleState.Printing, isNew: false);

        Assert.Equal(JobLifecycleState.Deleting, state);
    }

    [Fact]
    public void EvaluateTransition_MarksInterruptionAndRecovery()
    {
        var toPaperOut = JobStateMachine.EvaluateTransition(JobLifecycleState.Printing, JobLifecycleState.PaperOut);
        Assert.True(toPaperOut.Changed);
        Assert.Equal(PrintEventType.PaperOut, toPaperOut.EventType);
        Assert.True(toPaperOut.EnteredInterruption);
        Assert.False(toPaperOut.IsRecovery);

        var recovered = JobStateMachine.EvaluateTransition(JobLifecycleState.PaperOut, JobLifecycleState.Printing);
        Assert.Equal(PrintEventType.Recovered, recovered.EventType);
        Assert.True(recovered.IsRecovery);
        Assert.False(recovered.EnteredInterruption);

        var started = JobStateMachine.EvaluateTransition(JobLifecycleState.Queued, JobLifecycleState.Printing);
        Assert.Equal(PrintEventType.Started, started.EventType);
        Assert.False(started.IsRecovery);
    }

    [Fact]
    public void Finalize_DirectComplete_ConfirmsQuantityFromPagesPrinted()
    {
        var job = Job(JobLifecycleState.Printing, total: 4, peak: 4);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Completed, result.Status);
        Assert.Equal(PrintEventType.Completed, result.EventType);
        Assert.Equal(4, result.RegisteredQuantity);
        Assert.Equal(QuantitySource.ActualPagesPrinted, result.QuantitySource);
        Assert.Equal(QuantityConfidence.Confirmed, result.QuantityConfidence);
        Assert.False(result.NeedsReview);
    }

    [Fact]
    public void Finalize_InterruptedButNotRecovered_IsCompletedNotRecoveredComplete()
    {
        var job = Job(JobLifecycleState.Error, total: 4, peak: 4);
        job.HadInterruption = true;
        job.Recovered = false;

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Completed, result.Status);
    }

    [Fact]
    public void Finalize_RecoveredAndComplete_IsCompletedAfterRecovery()
    {
        var job = Job(JobLifecycleState.Printing, total: 4, peak: 4);
        job.HadInterruption = true;
        job.Recovered = true;

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.CompletedAfterRecovery, result.Status);
        Assert.Equal(QuantitySource.ActualPagesPrinted, result.QuantitySource);
        Assert.False(result.NeedsReview);
        Assert.Equal("恢复后完成", result.Title);
    }

    [Fact]
    public void Finalize_EventLogCompleted_UsesEventPagesAndFlagsEstimate()
    {
        var job = Job(JobLifecycleState.Error, total: 4, peak: 2);
        job.HadInterruption = true;
        job.EventLogOutcome = EventLogOutcome.Completed;
        job.EventLogPages = 3;

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.CompletedAfterRecovery, result.Status);
        Assert.Equal(3, result.RegisteredQuantity);
        Assert.Equal(QuantitySource.EventLogPages, result.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, result.QuantityConfidence);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void Finalize_PaperOutWithNoPages_IsNotPrintedAndNotConfirmed()
    {
        var job = Job(JobLifecycleState.PaperOut, total: 5, peak: 0, statusFlags: JobStatusFlags.PaperOut);
        job.HadInterruption = true;

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.NotPrinted, result.Status);
        Assert.Equal(0, result.RegisteredQuantity);
        Assert.Equal(QuantitySource.Unknown, result.QuantitySource);
        Assert.Equal(QuantityConfidence.Pending, result.QuantityConfidence);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void Finalize_DeletingWithPartialPages_IsCancelledWithEstimate()
    {
        var job = Job(JobLifecycleState.Deleting, total: 5, peak: 2);
        job.DeletingSeen = true;

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Cancelled, result.Status);
        Assert.Equal(PrintEventType.Cancelled, result.EventType);
        Assert.Equal(2, result.RegisteredQuantity);
        Assert.Equal(QuantitySource.ActualPagesPrinted, result.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, result.QuantityConfidence);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void Finalize_MissingPageInformation_UsesTotalPagesAndPending()
    {
        var job = Job(JobLifecycleState.Queued, total: 5, peak: 0);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.PendingConfirmation, result.Status);
        Assert.Equal(5, result.RegisteredQuantity);
        Assert.Equal(QuantitySource.TotalPagesEstimate, result.QuantitySource);
        Assert.Equal(QuantityConfidence.Pending, result.QuantityConfidence);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void Finalize_FailedEvidence_DoesNotOverrideDirectPageCompletion()
    {
        var job = Job(JobLifecycleState.Error, total: 3, peak: 3);
        job.EventLogOutcome = EventLogOutcome.Failed;
        job.EventLogPages = 0;

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Completed, result.Status);
        Assert.Equal(3, result.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Confirmed, result.QuantityConfidence);
    }

    [Fact]
    public void Finalize_FailedEvidence_IncompleteJobIsFailed()
    {
        var job = Job(JobLifecycleState.Error, total: 4, peak: 1);
        job.EventLogOutcome = EventLogOutcome.Failed;
        job.EventLogPages = 1;

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Failed, result.Status);
        Assert.Equal(1, result.RegisteredQuantity);
        Assert.Equal(QuantitySource.EventLogPages, result.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, result.QuantityConfidence);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void ProvisionalQuantity_PrefersPagesPrintedThenTotalPages()
    {
        var withPrinted = Job(JobLifecycleState.Printing, total: 5, peak: 2);
        var first = PageCountResolver.ResolveProvisional(withPrinted);
        Assert.Equal(2, first.Quantity);
        Assert.Equal(QuantitySource.ActualPagesPrinted, first.Source);
        Assert.Equal(QuantityConfidence.Pending, first.Confidence);

        var noPrinted = Job(JobLifecycleState.Queued, total: 5, peak: 0);
        var second = PageCountResolver.ResolveProvisional(noPrinted);
        Assert.Equal(5, second.Quantity);
        Assert.Equal(QuantitySource.TotalPagesEstimate, second.Source);
        Assert.Equal(QuantityConfidence.Pending, second.Confidence);
    }

    [Fact]
    public void ManualQuantity_IsNotOverwrittenByAutomaticResolution()
    {
        var job = Job(JobLifecycleState.Completed, total: 2, peak: 2);
        job.RegisteredQuantity = 99;
        job.QuantitySource = QuantitySource.Manual;
        job.QuantityConfidence = QuantityConfidence.Confirmed;
        job.NeedsReview = false;

        PageCountResolver.ApplyAutomatic(job, new QuantityDecision
        {
            Quantity = 2,
            Source = QuantitySource.ActualPagesPrinted,
            Confidence = QuantityConfidence.Estimated,
        });

        Assert.Equal(99, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.Manual, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Confirmed, job.QuantityConfidence);
    }

    [Fact]
    public void Finalize_PrintedFlag_CompletesWithTotalWhenPagesCountLags()
    {
        var job = Job(JobLifecycleState.Printing, total: 1000, peak: 890,
            statusFlags: JobStatusFlags.Printing | JobStatusFlags.Printed);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Completed, result.Status);
        Assert.Equal(1000, result.RegisteredQuantity);
        Assert.Equal(QuantitySource.TotalPagesEstimate, result.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, result.QuantityConfidence);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void Finalize_CompleteFlag_SupportsLargeQuantitiesAboveThousand()
    {
        var job = Job(JobLifecycleState.Printing, total: 2500, peak: 2400,
            statusFlags: JobStatusFlags.Printing | JobStatusFlags.Complete);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Completed, result.Status);
        Assert.Equal(2500, result.RegisteredQuantity);
        Assert.Equal(QuantitySource.TotalPagesEstimate, result.QuantitySource);
    }

    [Fact]
    public void Finalize_PrintedFlagWithError_DoesNotPromoteToCompleted()
    {
        var job = Job(JobLifecycleState.Error, total: 1000, peak: 890,
            statusFlags: JobStatusFlags.Error | JobStatusFlags.Printed);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.PartiallyPrinted, result.Status);
        Assert.Equal(890, result.RegisteredQuantity);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void Finalize_CleanDisappearanceWithMostPages_UsesTotalPages()
    {
        var job = Job(JobLifecycleState.Printing, total: 1000, peak: 890,
            statusFlags: JobStatusFlags.Printing);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Completed, result.Status);
        Assert.Equal(1000, result.RegisteredQuantity);
        Assert.Equal(QuantitySource.TotalPagesEstimate, result.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, result.QuantityConfidence);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void Finalize_CleanDisappearanceWithLowRatio_RemainsPartiallyPrinted()
    {
        var job = Job(JobLifecycleState.Printing, total: 1000, peak: 700,
            statusFlags: JobStatusFlags.Printing);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.PartiallyPrinted, result.Status);
        Assert.Equal(700, result.RegisteredQuantity);
    }

    [Fact]
    public void Finalize_EventLogCompleted_DoesNotUseLowerEventPagesOverPeak()
    {
        var job = Job(JobLifecycleState.Printing, total: 1000, peak: 999,
            statusFlags: JobStatusFlags.Printing);
        job.EventLogOutcome = EventLogOutcome.Completed;
        job.EventLogPages = 890;

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Completed, result.Status);
        Assert.Equal(1000, result.RegisteredQuantity);
        Assert.Equal(QuantitySource.TotalPagesEstimate, result.QuantitySource);
    }

    [Fact]
    public void ProvisionalQuantity_PrintedFlag_UsesTotalPages()
    {
        var job = Job(JobLifecycleState.Printing, total: 1000, peak: 890,
            statusFlags: JobStatusFlags.Printing | JobStatusFlags.Printed);

        var decision = PageCountResolver.ResolveProvisional(job);

        Assert.Equal(1000, decision.Quantity);
        Assert.Equal(QuantitySource.TotalPagesEstimate, decision.Source);
        Assert.Equal(QuantityConfidence.Pending, decision.Confidence);
    }

    [Fact]
    public void Classifier_UsesPriorityAndCaseInsensitiveContains()
    {
        var classifier = new KeywordCategoryClassifier();
        var rules = new List<CategoryRule>
        {
            new() { Id = 1, Category = "A品类", Keyword = "A标签", Priority = 100, Enabled = true },
            new() { Id = 2, Category = "B品类", Keyword = "B标签", Priority = 10, Enabled = true },
            new() { Id = 3, Category = "禁用品类", Keyword = "A标签", Priority = 1, Enabled = false },
        };

        var matchB = classifier.Classify("订单_b标签_2026", rules, DisplayText.DefaultCategory);
        Assert.Equal("B品类", matchB.Category);
        Assert.True(matchB.MatchedRule);
        Assert.Equal(2, matchB.RuleId);

        var matchA = classifier.Classify("出货-A标签", rules, DisplayText.DefaultCategory);
        Assert.Equal("A品类", matchA.Category);

        var fallback = classifier.Classify("普通文档", rules, DisplayText.DefaultCategory);
        Assert.Equal(DisplayText.DefaultCategory, fallback.Category);
        Assert.False(fallback.MatchedRule);
    }

    [Fact]
    public void JobKey_UsesNormalizedPrinterJobIdAndSubmittedTime()
    {
        var submitted = new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc);
        var key1 = JobIdentity.BuildKey(" PrinterA ", 12, submitted);
        var key2 = JobIdentity.BuildKey("printera", 12, submitted);
        var key3 = JobIdentity.BuildKey("printera", 12, submitted.AddSeconds(1));
        var key4 = JobIdentity.BuildKey("printera", 12, null);

        Assert.Equal(key1, key2);
        Assert.NotEqual(key1, key3);
        Assert.EndsWith("|na", key4);
        Assert.True(JobIdentity.UserNamesCompatible(@"DOMAIN\alice", "alice"));
        Assert.False(JobIdentity.UserNamesCompatible(@"DOMAIN\alice", "bob"));
    }

    [Fact]
    public void EventKinds_ClassifiesAnomalies()
    {
        Assert.True(EventKinds.IsAnomaly(PrintEventType.PaperOut));
        Assert.True(EventKinds.IsAnomaly(PrintEventType.Cancelled));
        Assert.True(EventKinds.IsAnomaly(PrintEventType.Reprint));
        Assert.False(EventKinds.IsAnomaly(PrintEventType.Completed));
        Assert.False(EventKinds.IsAnomaly(PrintEventType.Started));
    }

    [Fact]
    public void ResolveQuantity_CopiesInDevMode_ExpandsWhenPagesNotExpanded()
    {
        // 某些驱动把 800 份放在 DEVMODE，队列只报告每份页数 1；登记数量应为 800。
        var singlePage = Job(JobLifecycleState.Completed, total: 1, peak: 0);
        singlePage.Copies = 800;
        singlePage.TemplateExpectedPages = 1;
        var single = PageCountResolver.ResolveFinal(JobLifecycleState.Completed, singlePage);
        Assert.Equal(800, single.Quantity);
        Assert.Equal(QuantityConfidence.Estimated, single.Confidence);

        // 队列未报告任何页数，但 DEVMODE 明确 800 份：按每份 1 页兜底，不能登记为 0/1。
        var noPages = Job(JobLifecycleState.Completed, total: 0, peak: 0);
        noPages.Copies = 800;
        var fallback = PageCountResolver.ResolveFinal(JobLifecycleState.Completed, noPages);
        Assert.Equal(800, fallback.Quantity);

        // 多页模板 × 份数：2 页 × 800 份。
        var multiPage = Job(JobLifecycleState.Completed, total: 2, peak: 0);
        multiPage.Copies = 800;
        multiPage.TemplateExpectedPages = 2;
        var multi = PageCountResolver.ResolveFinal(JobLifecycleState.Completed, multiPage);
        Assert.Equal(1600, multi.Quantity);
    }

    [Fact]
    public void ResolveQuantity_CopiesInDevMode_DoesNotDoubleCountExpandedPages()
    {
        // WPS 等应用已把 800 份展开为 TotalPages=800；即使 DEVMODE 仍保留 800，也不能再乘一次。
        var expanded = Job(JobLifecycleState.Completed, total: 800, peak: 800);
        expanded.Copies = 800;
        expanded.TemplateExpectedPages = 1;
        PageCountResolver.ApplyAutomatic(expanded, PageCountResolver.ResolveFinal(JobLifecycleState.Completed, expanded));
        Assert.Equal(800, expanded.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Estimated, expanded.QuantityConfidence);

        // 未设置份数（WPS 常规路径：dmCopies=1，TotalPages 已展开）保持原行为。
        var wps = Job(JobLifecycleState.Completed, total: 800, peak: 800);
        PageCountResolver.ApplyAutomatic(wps, PageCountResolver.ResolveFinal(JobLifecycleState.Completed, wps));
        Assert.Equal(800, wps.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Confirmed, wps.QuantityConfidence);
    }

    [Fact]
    public void ResolveQuantity_LargeCopies_NearExpandedTotal_DoesNotMultiplyAgain()
    {
        // 800 份展开为 786/799 页时，不能把 786/799 当成“每份页数”再乘 800（会变成 60 多万）。
        var withEvent = Job(JobLifecycleState.Completed, total: 799, peak: 0);
        withEvent.Copies = 800;
        withEvent.EventLogOutcome = EventLogOutcome.Completed;
        withEvent.EventLogPages = 1;
        var eventDecision = PageCountResolver.ResolveFinal(JobLifecycleState.Completed, withEvent);
        Assert.Equal(800, eventDecision.Quantity);

        // 尾页未刷新（采到 786/800，98%），按份数补足为 800 并标记估算/待复核。
        var nearComplete = Job(JobLifecycleState.Completed, total: 786, peak: 0);
        nearComplete.Copies = 800;
        var finalization = JobFinalizationResolver.Resolve(nearComplete);
        Assert.Equal(JobLifecycleState.PendingConfirmation, finalization.Status);
        Assert.Equal(800, finalization.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Estimated, finalization.QuantityConfidence);
        Assert.True(finalization.NeedsReview);
    }

    private static PrintJobRecord Job(
        JobLifecycleState state,
        int total,
        int peak,
        uint statusFlags = 0)
    {
        return new PrintJobRecord
        {
            Status = state,
            TotalPages = total,
            PagesPrinted = peak,
            PagesPrintedPeak = peak,
            LastJobStatusFlags = statusFlags,
            FirstSeenUtc = DateTime.UtcNow,
            LastUpdatedUtc = DateTime.UtcNow,
        };
    }

    private static PrintJobSnapshot Snapshot(uint statusFlags) => new()
    {
        PrinterName = TestData.PrinterName,
        JobId = 1,
        DocumentName = "doc",
        TotalPages = 3,
        PagesPrinted = 0,
        StatusFlags = statusFlags,
    };
}
