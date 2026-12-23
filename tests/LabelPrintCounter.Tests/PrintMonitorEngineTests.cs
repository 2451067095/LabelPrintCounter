using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Tests;

public sealed class PrintMonitorEngineTests
{
    [Fact]
    public async Task NormalPrint_IsRegisteredAsCompletedWithDocumentPagesAndCategory()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();
        var submitted = harness.Clock.UtcNow;

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(101, "A标签_测试单", 3, 0, JobStatusFlags.Spooling, submittedAtUtc: submitted))));

        var queued = Assert.Single(await db.Jobs.GetActiveAsync(default));
        Assert.Equal(JobLifecycleState.Queued, queued.Status);
        Assert.Equal("A品类", queued.Category);
        Assert.Equal(CategorySource.Auto, queued.CategorySource);

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(101, "A标签_测试单", 3, 1, JobStatusFlags.Printing, submittedAtUtc: submitted))));
        Assert.Equal(JobLifecycleState.Printing, (await db.Jobs.GetActiveAsync(default)).Single().Status);

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(101, "A标签_测试单", 3, 3, JobStatusFlags.Printing, submittedAtUtc: submitted))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.True(job.IsTerminal);
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Equal(3, job.TotalPages);
        Assert.Equal(3, job.PagesPrintedPeak);
        Assert.Equal(3, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.ActualPagesPrinted, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Confirmed, job.QuantityConfidence);
        Assert.False(job.NeedsReview);
        Assert.Equal("A品类", job.Category);
        Assert.Equal("tester", job.UserName);
        Assert.NotNull(job.EndedAtUtc);

        var events = await db.Events.GetByJobAsync(job.Id, default);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Created);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Queued);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Started);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Completed);
    }

    [Fact]
    public async Task CancelledDuringPrinting_IsRegisteredAsCancelledWithPrintedPages()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(102, "A标签_取消单", 5, 1, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(102, "A标签_取消单", 5, 2, JobStatusFlags.Deleting))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.Cancelled, job.Status);
        Assert.Equal(2, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.ActualPagesPrinted, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, job.QuantityConfidence);
        Assert.True(job.NeedsReview);

        var events = await db.Events.GetByJobAsync(job.Id, default);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Deleting);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Cancelled);
    }

    [Fact]
    public async Task PaperOutThenResumeToCompletion_IsCompletedAfterRecovery()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(103, "A标签_缺纸恢复", 4, 0, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            statusFlags: PrinterStatusFlags.PaperOut,
            jobs: TestData.Job(103, "A标签_缺纸恢复", 4, 0))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(103, "A标签_缺纸恢复", 4, 1, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(103, "A标签_缺纸恢复", 4, 4, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.CompletedAfterRecovery, job.Status);
        Assert.True(job.HadInterruption);
        Assert.True(job.Recovered);
        Assert.Equal(4, job.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Confirmed, job.QuantityConfidence);
        Assert.False(job.NeedsReview);

        var events = await db.Events.GetByJobAsync(job.Id, default);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.PaperOut);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Recovered);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Completed);

        var printerEvents = await db.Events.QueryAsync(new EventQuery { OnlyAnomalies = false, Limit = 100 }, default);
        Assert.Contains(printerEvents, evt => evt.JobDbId == null && evt.EventType == PrintEventType.PaperOut);
        Assert.Contains(printerEvents, evt => evt.JobDbId == null && evt.EventType == PrintEventType.Recovered);
        Assert.Contains(harness.Notifier.Messages, message => message.Title == "恢复后完成");
    }

    [Fact]
    public async Task PaperOutThenDisappear_IsNotPrintedOrPartiallyPrinted()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();

        // 0 页时缺纸并消失 → 未打印
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            statusFlags: PrinterStatusFlags.PaperOut,
            jobs: TestData.Job(104, "A标签_缺纸消失", 5, 0))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var zero = (await GetAllJobsAsync(db)).Single(job => job.JobId == 104);
        Assert.Equal(JobLifecycleState.NotPrinted, zero.Status);
        Assert.Equal(0, zero.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Pending, zero.QuantityConfidence);
        Assert.True(zero.NeedsReview);
        var zeroEvents = await db.Events.GetByJobAsync(zero.Id, default);
        Assert.Contains(zeroEvents, evt => evt.EventType == PrintEventType.NotPrinted);

        // 已打印 2 页后缺纸并消失 → 部分打印
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(105, "A标签_缺纸部分", 5, 2, JobStatusFlags.PaperOut))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var partial = (await GetAllJobsAsync(db)).Single(job => job.JobId == 105);
        Assert.Equal(JobLifecycleState.PartiallyPrinted, partial.Status);
        Assert.Equal(2, partial.RegisteredQuantity);
        Assert.Equal(QuantitySource.ActualPagesPrinted, partial.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, partial.QuantityConfidence);
        Assert.True(partial.NeedsReview);
    }

    [Fact]
    public async Task PrinterOfflineThenJobError_RecordsErrorEventsAndFailsWhenUnfinished()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            statusFlags: PrinterStatusFlags.Offline,
            jobs: TestData.Job(106, "A标签_离线错误", 2, 0, JobStatusFlags.Spooling))));
        var offlineJob = Assert.Single(await db.Jobs.GetActiveAsync(default));
        Assert.Equal(JobLifecycleState.Offline, offlineJob.Status);

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(106, "A标签_离线错误", 2, 0, JobStatusFlags.Error))));
        var errorJob = Assert.Single(await db.Jobs.GetActiveAsync(default));
        Assert.Equal(JobLifecycleState.Error, errorJob.Status);

        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        var job = (await GetAllJobsAsync(db)).Single(j => j.JobId == 106);
        Assert.Equal(JobLifecycleState.Failed, job.Status);
        Assert.True(job.NeedsReview);

        var events = await db.Events.QueryAsync(new EventQuery { OnlyAnomalies = false, Limit = 200 }, default);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Offline);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Error);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Failed);
        Assert.Contains(events, evt => evt.JobDbId == null && evt.EventType == PrintEventType.Offline);
        Assert.Contains(events, evt => evt.JobDbId == null && evt.EventType == PrintEventType.Recovered);
    }

    [Fact]
    public async Task Reprint_NewJobIdWithSameDocument_LinksToFailedOriginal()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(201, "A标签_补打样", 2, 0, JobStatusFlags.PaperOut))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        var original = (await GetAllJobsAsync(db)).Single(job => job.JobId == 201);
        Assert.Equal(JobLifecycleState.NotPrinted, original.Status);

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(202, "A标签_补打样", 2, 0, JobStatusFlags.Spooling))));

        var jobs = await GetAllJobsAsync(db);
        var reprint = jobs.Single(job => job.JobId == 202);
        Assert.True(reprint.IsReprint);
        Assert.Equal(original.Id, reprint.ReprintOfJobId);
        Assert.Equal(JobLifecycleState.Queued, reprint.Status);

        var events = await db.Events.GetByJobAsync(reprint.Id, default);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Reprint);
    }

    [Fact]
    public async Task EventLogCompleted_FillsMissedJobAsFallback()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        await harness.StartAsync();
        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            TestData.CompletedEvent(eventTime, 301, TestData.PrinterName, "A标签_漏采任务", "bob", 2, recordId: 5001),
        });

        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        var job = Assert.Single(jobs);
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Equal(301, job.JobId);
        Assert.Equal("A标签_漏采任务", job.DocumentName);
        Assert.Equal("bob", job.UserName);
        Assert.Equal(JobRecordSource.EventLog, job.Source);
        Assert.Equal(EventLogOutcome.Completed, job.EventLogOutcome);
        Assert.Equal(2, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.EventLogPages, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, job.QuantityConfidence);
        Assert.True(job.NeedsReview);
        Assert.Equal("A品类", job.Category);

        var events = await db.Events.GetByJobAsync(job.Id, default);
        var completed = Assert.Single(events, evt => evt.EventType == PrintEventType.Completed);
        Assert.Equal(EventSource.EventLog, completed.Source);
        Assert.Equal(5001, completed.RecordIdOrSourceEventKeyInt());
    }

    [Fact]
    public async Task EventLogCompleted_With805Copies_FillsMissedJobQuantity()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        await harness.StartAsync();
        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            RenderingEvent(eventTime.AddSeconds(-1), 302, 800, TestData.PrinterName, 5000),
            // 307 只记录单份页数 1；份数 800 在 805。
            TestData.CompletedEvent(eventTime, 302, TestData.PrinterName, "A标签_多份打印", "bob", 1, recordId: 5001),
        });

        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        var job = Assert.Single(jobs);
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Equal(302, job.JobId);
        Assert.Equal(800, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.EventLogPages, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, job.QuantityConfidence);
        Assert.Equal(EventLogOutcome.Completed, job.EventLogOutcome);
    }

    [Fact]
    public async Task EventLog307_With805Copies_UpgradesPendingJobQuantity()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        await harness.StartAsync();

        // 第一次：队列只报 1 页 / 0 已打印，随后任务从队列消失，先判为待确认、登记 1。
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(401, "A标签_多份打印", 1, 0, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var pending = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default));
        Assert.Equal(JobLifecycleState.PendingConfirmation, pending.Status);
        Assert.Equal(1, pending.RegisteredQuantity);
        Assert.NotEqual(string.Empty, pending.ErrorMessage);

        // 第二次：805 给出份数 800，307 给出单份页数 1，同一 JobId；应修订为已完成 800，并清除旧“待确认”说明。
        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            RenderingEvent(eventTime.AddSeconds(-1), 401, 800, TestData.PrinterName, 5002),
            TestData.CompletedEvent(eventTime, 401, TestData.PrinterName, "A标签_多份打印", "tester", 1, recordId: 5003),
        });
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default));
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Equal(800, job.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Estimated, job.QuantityConfidence);
        Assert.Equal(EventLogOutcome.Completed, job.EventLogOutcome);
        Assert.Equal(string.Empty, job.ErrorMessage);
    }

    [Fact]
    public async Task EventLogCompleted_WhenOldJobSharesJobIdAndRedactedDocument_CompletesCurrentPendingJob()
    {
        using var db = TestDatabase.Create();
        var oldTime = new DateTime(2026, 12, 15, 2, 0, 0, DateTimeKind.Utc);
        var oldJob = new PrintJobRecord
        {
            JobKey = JobIdentity.BuildKey(TestData.PrinterName, 880, oldTime),
            PrinterName = TestData.PrinterName,
            JobId = 880,
            DocumentName = "打印文档",
            FirstSeenUtc = oldTime,
            DisappearedAtUtc = oldTime.AddSeconds(1),
            EndedAtUtc = oldTime.AddSeconds(1),
            LastUpdatedUtc = oldTime.AddSeconds(1),
            Copies = 9,
            TotalPages = 0,
            PagesPrinted = 1,
            PagesPrintedPeak = 1,
            Status = JobLifecycleState.Completed,
            IsTerminal = true,
            EventLogOutcome = EventLogOutcome.Completed,
            EventLogPages = 1,
            EventLogEventTimeUtc = oldTime.AddSeconds(1),
            RegisteredQuantity = 9,
            QuantitySource = QuantitySource.EventLogPages,
            QuantityConfidence = QuantityConfidence.Estimated,
            NeedsReview = true,
            Source = JobRecordSource.EventLog,
        };
        await db.Jobs.InsertAsync(oldJob, default);
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        await harness.StartAsync();

        // 当前任务：文档名是工作簿名，份数 3，单页模板；队列先消失成待确认（307 尚未轮询到）。
        var snapshot = TestData.Job(880, "示例标签20261223.xlsx", 1, 0, JobStatusFlags.Printing);
        snapshot.Copies = 3;
        await harness.CycleAsync(TestData.Collection(TestData.Printer(jobs: snapshot)));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        var pending = (await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default))
            .Single(job => job.DocumentName == "示例标签20261223.xlsx");
        Assert.Equal(JobLifecycleState.PendingConfirmation, pending.Status);
        Assert.Equal(1, pending.RegisteredQuantity);

        // 307 的文档名被脱敏为“打印文档”；三天前同 JobId 的旧任务不能抢走该事件。
        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            TestData.CompletedEvent(eventTime, 880, TestData.PrinterName, "打印文档", "tester", 1, recordId: 9101),
        });
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        var current = jobs.Single(job => job.DocumentName == "示例标签20261223.xlsx");
        Assert.Equal(JobLifecycleState.Completed, current.Status);
        Assert.Equal(3, current.RegisteredQuantity);
        Assert.Equal(QuantitySource.EventLogPages, current.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, current.QuantityConfidence);
        Assert.Equal(EventLogOutcome.Completed, current.EventLogOutcome);
        Assert.Equal(string.Empty, current.ErrorMessage);
        Assert.Contains(await db.Events.GetByJobAsync(current.Id, default),
            evt => evt.EventType == PrintEventType.Completed && evt.Source == EventSource.EventLog
                   && evt.SourceEventKey != null && evt.SourceEventKey.Contains("|9101|"));

        var oldAfter = await db.Jobs.GetByIdAsync(oldJob.Id, default);
        Assert.NotNull(oldAfter);
        Assert.Equal(9, oldAfter!.Copies);
        Assert.Equal(9, oldAfter.RegisteredQuantity);
        Assert.Equal(oldTime.AddSeconds(1), oldAfter.EndedAtUtc);
        Assert.DoesNotContain(await db.Events.GetByJobAsync(oldAfter.Id, default),
            evt => evt.Source == EventSource.EventLog && evt.EventType == PrintEventType.Completed
                   && evt.SourceEventKey != null && evt.SourceEventKey.Contains("|9101|"));
    }

    [Fact]
    public async Task EventLogCompleted_WhenOnlyOldJobSharesJobId_DoesNotAttachToOldJob()
    {
        using var db = TestDatabase.Create();
        var oldTime = new DateTime(2026, 12, 15, 2, 0, 0, DateTimeKind.Utc);
        var oldJob = new PrintJobRecord
        {
            JobKey = JobIdentity.BuildKey(TestData.PrinterName, 881, oldTime),
            PrinterName = TestData.PrinterName,
            JobId = 881,
            DocumentName = "打印文档",
            FirstSeenUtc = oldTime,
            DisappearedAtUtc = oldTime.AddSeconds(1),
            EndedAtUtc = oldTime.AddSeconds(1),
            LastUpdatedUtc = oldTime.AddSeconds(1),
            Copies = 7,
            TotalPages = 0,
            PagesPrinted = 1,
            PagesPrintedPeak = 1,
            Status = JobLifecycleState.Completed,
            IsTerminal = true,
            EventLogOutcome = EventLogOutcome.Completed,
            EventLogPages = 1,
            EventLogEventTimeUtc = oldTime.AddSeconds(1),
            RegisteredQuantity = 7,
            QuantitySource = QuantitySource.EventLogPages,
            QuantityConfidence = QuantityConfidence.Estimated,
            NeedsReview = true,
            Source = JobRecordSource.EventLog,
        };
        await db.Jobs.InsertAsync(oldJob, default);
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        await harness.StartAsync();
        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            TestData.CompletedEvent(eventTime, 881, TestData.PrinterName, "打印文档", "tester", 1, recordId: 9102),
        });
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var oldAfter = await db.Jobs.GetByIdAsync(oldJob.Id, default);
        Assert.NotNull(oldAfter);
        Assert.Equal(7, oldAfter!.Copies);
        Assert.Equal(7, oldAfter.RegisteredQuantity);
        Assert.Equal(oldTime.AddSeconds(1), oldAfter.EndedAtUtc);

        var jobs = await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default);
        Assert.Equal(2, jobs.Count);
        var fallback = jobs.Single(job => job.Id != oldJob.Id);
        Assert.Equal(JobLifecycleState.Completed, fallback.Status);
        Assert.Equal(JobRecordSource.EventLog, fallback.Source);
        Assert.Equal(1, fallback.RegisteredQuantity);
        Assert.Equal(EventLogOutcome.Completed, fallback.EventLogOutcome);
        Assert.Contains(await db.Events.GetByJobAsync(fallback.Id, default),
            evt => evt.EventType == PrintEventType.Completed && evt.Source == EventSource.EventLog
                   && evt.SourceEventKey != null && evt.SourceEventKey.Contains("|9102|"));
    }

    [Fact]
    public async Task FastPagePeak_RecoversTailPagesWhenQueuePollMissedThem()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(501, "A标签_尾页补采", 1, 0, JobStatusFlags.Printing))));
        var active = Assert.Single(await db.Jobs.GetActiveAsync(default));
        Assert.Equal(1, active.TotalPages);

        // 队列主轮询只来得及看到 1 页；后台高频采样器已看到 800 页峰值。
        harness.Collector.JobPeak = (800, 0, 1);
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 100 }, default));
        Assert.Equal(800, job.TotalPages);
        Assert.Equal(800, job.RegisteredQuantity);
        Assert.Equal(JobLifecycleState.PendingConfirmation, job.Status);
    }

    private static PrintLogEvent RenderingEvent(
        DateTime atUtc,
        int jobId,
        int copies,
        string printer,
        long recordId)
    {
        return new PrintLogEvent
        {
            LogName = "Microsoft-Windows-PrintService/Operational",
            EventId = 805,
            RecordId = recordId,
            TimeCreatedUtc = atUtc,
            Role = PrintLogEventRole.Rendering,
            JobId = jobId,
            Copies = copies,
            PrinterName = printer,
        };
    }

    [Fact]
    public async Task EventLogCompleted_RefinesAlreadyFinalizedPendingTask()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(302, "A标签_日志校验", 3, 0, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        var pending = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.PendingConfirmation, pending.Status);

        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            TestData.CompletedEvent(eventTime, 302, TestData.PrinterName, "A标签_日志校验", "tester", 2, recordId: 5002),
        });
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Equal(2, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.EventLogPages, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, job.QuantityConfidence);
        Assert.True(job.NeedsReview);
        var events = await db.Events.GetByJobAsync(job.Id, default);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Completed && evt.Source == EventSource.EventLog);
    }

    [Fact]
    public async Task EventLogDeleted_CreatesCancelledFallbackJob()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        await harness.StartAsync();
        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            new PrintLogEvent
            {
                LogName = "Microsoft-Windows-PrintService/Operational",
                EventId = 310,
                RecordId = 6001,
                TimeCreatedUtc = eventTime,
                Role = PrintLogEventRole.Deleted,
                JobId = 303,
                PrinterName = TestData.PrinterName,
                DocumentName = "A标签_取消漏采",
                UserName = "tester",
            },
        });

        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.Cancelled, job.Status);
        Assert.Equal(EventLogOutcome.Cancelled, job.EventLogOutcome);
        Assert.Equal(JobRecordSource.EventLog, job.Source);
        var events = await db.Events.GetByJobAsync(job.Id, default);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Deleted && evt.Source == EventSource.EventLog);
    }

    [Fact]
    public async Task JobIdReuse_DifferentSubmittedTime_CreatesDistinctRecords()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();
        var firstSubmitted = harness.Clock.UtcNow;

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(401, "旧任务", 2, 0, JobStatusFlags.Printing, submittedAtUtc: firstSubmitted))));
        var secondSubmitted = firstSubmitted.AddMinutes(1);

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(401, "新任务", 1, 0, JobStatusFlags.Spooling, submittedAtUtc: secondSubmitted))));

        var jobs = await GetAllJobsAsync(db);
        Assert.Equal(2, jobs.Count);
        var oldJob = jobs.Single(job => job.DocumentName == "旧任务");
        var newJob = jobs.Single(job => job.DocumentName == "新任务");
        Assert.NotEqual(oldJob.JobKey, newJob.JobKey);
        Assert.True(oldJob.IsTerminal);
        Assert.Equal(JobLifecycleState.PendingConfirmation, oldJob.Status);
        Assert.False(newJob.IsTerminal);
        Assert.Equal(JobLifecycleState.Queued, newJob.Status);
        Assert.Equal(firstSubmitted, oldJob.SubmittedAtUtc);
        Assert.Equal(secondSubmitted, newJob.SubmittedAtUtc);
    }

    [Fact]
    public async Task Restart_LoadsActiveJobsAndFinalizesWhenMissing()
    {
        using var db = TestDatabase.Create();
        var first = new EngineHarness(db);
        await first.StartAsync();
        await first.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(501, "A标签_重启恢复", 4, 2, JobStatusFlags.Printing))));
        Assert.Single(await db.Jobs.GetActiveAsync(default));

        var second = new EngineHarness(db, startUtc: first.Clock.UtcNow.AddMinutes(5));
        await second.StartAsync();
        Assert.Single(await db.Jobs.GetActiveAsync(default));

        await second.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.True(job.IsTerminal);
        Assert.Equal(JobLifecycleState.PartiallyPrinted, job.Status);
        Assert.Equal(2, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.ActualPagesPrinted, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, job.QuantityConfidence);
    }

    [Fact]
    public async Task PrintedFlag_CompletesLargeJobUsingTotalPages()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(1201, "A标签_大单", 1000, 890,
                JobStatusFlags.Printing | JobStatusFlags.Printed))));
        var active = Assert.Single(await db.Jobs.GetActiveAsync(default));
        Assert.Equal(1000, active.RegisteredQuantity);
        Assert.Equal(QuantitySource.TotalPagesEstimate, active.QuantitySource);

        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.True(job.IsTerminal);
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Equal(1000, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.TotalPagesEstimate, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, job.QuantityConfidence);
        Assert.True(job.NeedsReview);
    }

    [Fact]
    public async Task CleanDisappearanceWithMostPages_KeepsObserved()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(1202, "A标签_大单", 1000, 890, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.PartiallyPrinted, job.Status);
        Assert.Equal(890, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.ActualPagesPrinted, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, job.QuantityConfidence);
        Assert.True(job.NeedsReview);
    }

    [Fact]
    public async Task EventLogCompleted_RevisesCompletedQuantity_WhenDocumentNameRedacted()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        await harness.StartAsync();

        // 先按队列/驱动给出的 890 页完成，之后 307 事件报告 1000 页且文档名被脱敏。
        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(1203, "A标签_1000页", 890, 890, JobStatusFlags.Printing))));
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));
        var before = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.Completed, before.Status);
        Assert.Equal(890, before.RegisteredQuantity);

        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            TestData.CompletedEvent(eventTime, 1203, TestData.PrinterName, "打印文档", "tester", 1000, recordId: 6001),
        });
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Equal(1000, job.RegisteredQuantity);
        Assert.Equal(1000, job.PagesPrintedPeak);
        Assert.Equal(EventLogOutcome.Completed, job.EventLogOutcome);
    }

    [Fact]
    public async Task MissingJob_ForcesEventLogPollBeforeFinalizing()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 5000;
        });
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(1204, "A标签_强制补录", 1000, 700, JobStatusFlags.Printing))));
        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            TestData.CompletedEvent(eventTime, 1204, TestData.PrinterName, "A标签_强制补录", "tester", 1000, recordId: 6002),
        });

        // 事件轮询间隔 5s，但任务刚消失，本轮应立即补读事件日志并以 307 的 1000 页完成。
        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Equal(1000, job.RegisteredQuantity);
        Assert.Equal(EventLogOutcome.Completed, job.EventLogOutcome);
    }

    [Fact]
    public async Task PermissionIssues_AreReportedForAccessDeniedDisabledLogAndMissingPolicy()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        var operationalLog = harness.Settings.EventLog.OperationalLogName;
        harness.EventLog.HealthOverride = new List<EventLogHealth>
        {
            new()
            {
                LogName = operationalLog,
                Exists = true,
                Enabled = false,
                Accessible = true,
                IsAdministrator = false,
                PolicyAllowsJobTitles = false,
            },
        };
        harness.Collector.Next = new PrinterCollectionResult
        {
            SpoolerReachable = false,
            ErrorCode = 5,
            ErrorMessage = "拒绝访问",
        };

        await harness.StartAsync();
        await harness.Service.RunCycleAsync();
        var health = harness.Service.GetHealthSnapshot();

        Assert.False(health.QueueAccessOk);
        Assert.Contains(health.Issues, issue => issue.Code == "queue.access_denied");
        Assert.Contains(health.Issues, issue => issue.Code == "eventlog.disabled");
        Assert.Contains(health.Issues, issue => issue.Code == "eventlog.job_title_policy");
        Assert.Contains(health.Issues, issue => issue.SuggestionMentionsAdministrator());
    }

    [Fact]
    public async Task EventLogReadFailure_IsReportedAndDoesNotStopQueuePolling()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        harness.EventLog.ReadThrows = true;
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(601, "A标签_日志失败仍轮询", 1, 0, JobStatusFlags.Spooling))));

        var active = Assert.Single(await db.Jobs.GetActiveAsync(default));
        Assert.Equal(JobLifecycleState.Queued, active.Status);
        var health = harness.Service.GetHealthSnapshot();
        Assert.True(health.QueueAccessOk);
        Assert.Contains(health.Issues, issue => issue.Title.Contains("事件日志"));
    }

    [Fact]
    public async Task EventLogFailure_FillsMissedJobAsFailedFallback()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        await harness.StartAsync();
        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            new PrintLogEvent
            {
                LogName = harness.Settings.EventLog.FailureLogName,
                EventId = 372,
                RecordId = 7001,
                TimeCreatedUtc = eventTime,
                Role = PrintLogEventRole.Failed,
                PrinterName = TestData.PrinterName,
                DocumentName = "A标签_失败漏采",
                UserName = "tester",
                TotalPages = 3,
                PagesPrinted = 1,
                ErrorCode = "2",
                ErrorDescription = "系统找不到指定的文件。",
            },
        });

        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.Failed, job.Status);
        Assert.Equal(0, job.JobId);
        Assert.Equal(JobRecordSource.AdminEventLog, job.Source);
        Assert.Equal(EventLogOutcome.Failed, job.EventLogOutcome);
        Assert.Equal(3, job.TotalPages);
        Assert.Equal(1, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.EventLogPages, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, job.QuantityConfidence);
        Assert.True(job.NeedsReview);
        Assert.Contains("系统找不到指定的文件", job.ErrorMessage);

        var events = await db.Events.GetByJobAsync(job.Id, default);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Failed && evt.Source == EventSource.AdminEventLog);
    }

    [Fact]
    public async Task EventLogCompleted_FinalizesActiveJobWithoutWaitingForDisappearance()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(703, "A标签_日志确认", 3, 1, JobStatusFlags.Printing))));
        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            TestData.CompletedEvent(eventTime, 703, TestData.PrinterName, "A标签_日志确认", "tester", 3, recordId: 7002),
        });

        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.Completed, job.Status);
        Assert.Equal(3, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.ActualPagesPrinted, job.QuantitySource);
        Assert.Equal(QuantityConfidence.Confirmed, job.QuantityConfidence);
        Assert.Equal(EventLogOutcome.Completed, job.EventLogOutcome);
        var events = await db.Events.GetByJobAsync(job.Id, default);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Completed && evt.Source == EventSource.EventLog);
    }

    [Fact]
    public async Task EventLogFailure_MarksActiveJobFailedWhenItDisappears()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db, settings =>
        {
            settings.EventLogEnabled = true;
            settings.EventLogPollIntervalMs = 1000;
        });
        await harness.StartAsync();

        await harness.CycleAsync(TestData.Collection(TestData.Printer(
            jobs: TestData.Job(704, "A标签_活动失败", 3, 1, JobStatusFlags.Printing))));
        var eventTime = harness.Clock.UtcNow.AddSeconds(2);
        harness.EventLog.Batches.Enqueue(new[]
        {
            new PrintLogEvent
            {
                LogName = harness.Settings.EventLog.FailureLogName,
                EventId = 372,
                RecordId = 7003,
                TimeCreatedUtc = eventTime,
                Role = PrintLogEventRole.Failed,
                PrinterName = TestData.PrinterName,
                DocumentName = "A标签_活动失败",
                UserName = "tester",
                TotalPages = 3,
                PagesPrinted = 1,
                ErrorCode = "2",
                ErrorDescription = "系统找不到指定的文件。",
            },
        });

        await harness.CycleAsync(TestData.Collection(TestData.Printer()));

        var job = Assert.Single(await GetAllJobsAsync(db));
        Assert.Equal(JobLifecycleState.Failed, job.Status);
        Assert.Equal(EventLogOutcome.Failed, job.EventLogOutcome);
        Assert.True(job.IsTerminal);
        var events = await db.Events.GetByJobAsync(job.Id, default);
        Assert.Contains(events, evt => evt.EventType == PrintEventType.Error && evt.Source == EventSource.AdminEventLog);
    }

    private static async Task<IReadOnlyList<PrintJobRecord>> GetAllJobsAsync(TestDatabase db)
    {
        return await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 200 }, default);
    }
}

internal static class TestAssertionExtensions
{
    public static int RecordIdOrSourceEventKeyInt(this PrintEventRecord record)
    {
        var key = record.SourceEventKey ?? string.Empty;
        var parts = key.Split('|');
        return parts.Length >= 2 && int.TryParse(parts[^2], out var recordId) ? recordId : 0;
    }

    public static bool SuggestionMentionsAdministrator(this MonitorIssue issue)
    {
        return (issue.SuggestedAction + issue.Detail + issue.Title).Contains("管理员", StringComparison.Ordinal);
    }
}
