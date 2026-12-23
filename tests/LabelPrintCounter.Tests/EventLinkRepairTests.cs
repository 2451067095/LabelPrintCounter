using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Persistence;

namespace LabelPrintCounter.Tests;

public sealed class EventLinkRepairTests
{
    private static readonly DateTime Origin = new(2026, 12, 23, 7, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Repair_MovesLateCompletedEventToCurrentPendingJob_AndRestoresOldJob()
    {
        using var db = TestDatabase.Create();
        var oldFirst = Origin.AddDays(-1);
        var oldEnd = oldFirst.AddSeconds(1);
        var eventTime = Origin.AddHours(2);
        var currentFirst = eventTime.AddSeconds(-1.2);
        var oldJob = Job(
            jobId: 900,
            document: "打印文档",
            first: oldFirst,
            end: oldEnd,
            ended: eventTime,
            copies: 294,
            quantity: 294,
            status: JobLifecycleState.Completed,
            eventLogOutcome: EventLogOutcome.Completed,
            eventLogPages: 1,
            eventLogRecordId: 9001,
            source: JobRecordSource.EventLog);
        var oldId = await db.Jobs.InsertAsync(oldJob, default);
        await InsertEventAsync(db, oldId, oldJob, PrintEventType.Deleted, oldEnd, pages: null,
            notes: "结局由事件日志验证/补录；打印队列轮询未捕获该任务，由事件日志补录删除/取消", sourceKey: "Microsoft-Windows-PrintService/Operational|8999|Deleted");
        await InsertEventAsync(db, oldId, oldJob, PrintEventType.Completed, eventTime, pages: 1,
            notes: "结局由事件日志验证/补录；份数 294，模板每份页数 未知，估算需复核；由打印操作日志修订完成页数",
            sourceKey: "Microsoft-Windows-PrintService/Operational|9001|Completed");

        var currentJob = Job(
            jobId: 900,
            document: "示例标签20261223.xlsx",
            first: currentFirst,
            end: eventTime,
            ended: eventTime,
            copies: 3,
            quantity: 1,
            status: JobLifecycleState.PendingConfirmation,
            eventLogOutcome: EventLogOutcome.None,
            eventLogPages: null,
            eventLogRecordId: null,
            templateName: "水牛乳新",
            totalPages: 1,
            source: JobRecordSource.Spooler,
            errorMessage: "任务未出现完成或取消信号就从队列消失，页数不可靠，需人工确认。");
        currentJob.QuantityConfidence = QuantityConfidence.Pending;
        currentJob.QuantitySource = QuantitySource.TotalPagesEstimate;
        var currentId = await db.Jobs.InsertAsync(currentJob, default);
        await InsertEventAsync(db, currentId, currentJob, PrintEventType.PendingConfirmation, eventTime, pages: null,
            notes: "任务已从打印队列消失", sourceKey: null);

        var service = new EventLinkRepairService(db.Jobs, db.Events, db.SettingsRepo);
        var report = await service.RepairAsync();

        Assert.Equal(1, report.MovedEvents);
        Assert.Equal(1, report.RestoredJobs);
        Assert.Equal(1, report.RepairedTargetJobs);

        var current = await db.Jobs.GetByIdAsync(currentId, default);
        Assert.NotNull(current);
        Assert.Equal(JobLifecycleState.Completed, current!.Status);
        Assert.Equal(3, current.RegisteredQuantity);
        Assert.Equal(3, current.Copies);
        Assert.Equal(QuantitySource.EventLogPages, current.QuantitySource);
        Assert.Equal(QuantityConfidence.Estimated, current.QuantityConfidence);
        Assert.Equal(EventLogOutcome.Completed, current.EventLogOutcome);
        Assert.Equal(1, current.EventLogPages);
        Assert.Equal(9001, current.EventLogRecordId);
        Assert.Equal(string.Empty, current.ErrorMessage);
        var movedEvents = await db.Events.GetByJobAsync(currentId, default);
        var completed = Assert.Single(movedEvents, e => e.EventType == PrintEventType.Completed && e.Source == EventSource.EventLog);
        Assert.Contains("9001", completed.SourceEventKey);
        Assert.Contains("事件归属自动修复", completed.Notes);
        Assert.Equal("示例标签20261223.xlsx", completed.DocumentName);

        var oldAfter = await db.Jobs.GetByIdAsync(oldJob.Id, default);
        Assert.NotNull(oldAfter);
        Assert.Equal(1, oldAfter!.Copies);
        Assert.Equal(0, oldAfter.RegisteredQuantity);
        Assert.Equal(JobLifecycleState.Cancelled, oldAfter.Status);
        Assert.Equal(EventLogOutcome.Cancelled, oldAfter.EventLogOutcome);
        Assert.Equal(oldEnd, oldAfter.EndedAtUtc);
        Assert.DoesNotContain(await db.Events.GetByJobAsync(oldJob.Id, default),
            e => e.SourceEventKey != null && e.SourceEventKey.Contains("|9001|"));

        // 幂等：再次运行不会重复移动。
        var second = await service.RepairAsync();
        Assert.Equal(0, second.MovedEvents);
        Assert.Equal(0, second.RestoredJobs);
        var currentAfterSecond = await db.Jobs.GetByIdAsync(currentId, default);
        Assert.Equal(3, currentAfterSecond!.RegisteredQuantity);
        Assert.Equal(JobLifecycleState.Completed, currentAfterSecond.Status);
    }

    [Fact]
    public async Task Repair_PreservesOriginalCopiesForValidFallbackJob_AndRepairsCurrentTarget()
    {
        using var db = TestDatabase.Create();
        var originalTime = Origin;
        var lateEventTime = Origin.AddHours(2);
        var currentFirst = lateEventTime.AddSeconds(-10);
        var oldJob = Job(
            jobId: 901,
            document: "打印文档",
            first: originalTime,
            end: originalTime,
            ended: lateEventTime,
            copies: 718,
            quantity: 718,
            status: JobLifecycleState.Completed,
            eventLogOutcome: EventLogOutcome.Completed,
            eventLogPages: 1,
            eventLogRecordId: 9003,
            source: JobRecordSource.EventLog);
        var oldId = await db.Jobs.InsertAsync(oldJob, default);
        // 最早事件是创建时的补录事件，备注里有原始份数 718；后面的 307 才是错挂事件。
        await InsertEventAsync(db, oldId, oldJob, PrintEventType.Completed, originalTime, pages: 1,
            notes: "结局由事件日志验证/补录；份数 718，模板每份页数 未知，估算需复核；打印队列轮询未捕获该任务，由事件日志补录完成",
            sourceKey: "Microsoft-Windows-PrintService/Operational|9002|Completed",
            errorDescription: "事件日志：文档已打印，页数 1。");
        // 旧任务把峰值 24 写进了事件 Pages；原始 307 是 1 页（ErrorDescription）——修复必须取 1。
        await InsertEventAsync(db, oldId, oldJob, PrintEventType.Completed, lateEventTime, pages: 24,
            notes: "完成日志已匹配，保留原登记数量。", sourceKey: "Microsoft-Windows-PrintService/Operational|9003|Completed",
            errorDescription: "事件日志：文档已打印，页数 1。");

        var currentJob = Job(
            jobId: 901,
            document: "示例标签20261223.xlsx",
            first: currentFirst,
            end: lateEventTime,
            ended: lateEventTime,
            copies: 5,
            quantity: 1,
            status: JobLifecycleState.PendingConfirmation,
            eventLogOutcome: EventLogOutcome.None,
            eventLogPages: null,
            eventLogRecordId: null,
            templateName: "爆浆马斯卡彭蛋糕",
            totalPages: 1,
            source: JobRecordSource.Spooler,
            errorMessage: "任务未出现完成或取消信号就从队列消失，页数不可靠，需人工确认。");
        currentJob.QuantityConfidence = QuantityConfidence.Pending;
        currentJob.QuantitySource = QuantitySource.TotalPagesEstimate;
        var currentId = await db.Jobs.InsertAsync(currentJob, default);

        var service = new EventLinkRepairService(db.Jobs, db.Events, db.SettingsRepo);
        var report = await service.RepairAsync();

        Assert.Equal(1, report.MovedEvents);
        var oldAfter = await db.Jobs.GetByIdAsync(oldId, default);
        Assert.NotNull(oldAfter);
        Assert.Equal(718, oldAfter!.Copies);
        Assert.Equal(718, oldAfter.RegisteredQuantity);
        Assert.Equal(JobLifecycleState.Completed, oldAfter.Status);
        Assert.Equal(originalTime, oldAfter.EndedAtUtc);
        var oldEvents = await db.Events.GetByJobAsync(oldId, default);
        Assert.Single(oldEvents, e => e.SourceEventKey != null && e.SourceEventKey.Contains("|9002|"));
        Assert.DoesNotContain(oldEvents, e => e.SourceEventKey != null && e.SourceEventKey.Contains("|9003|"));

        var current = await db.Jobs.GetByIdAsync(currentId, default);
        Assert.NotNull(current);
        Assert.Equal(JobLifecycleState.Completed, current!.Status);
        Assert.Equal(5, current.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Estimated, current.QuantityConfidence);
        Assert.Equal(EventLogOutcome.Completed, current.EventLogOutcome);
        Assert.Equal(9003, current.EventLogRecordId);
    }

    [Fact]
    public async Task RepairOnce_WritesMarker_AndSkipsSecondRun()
    {
        using var db = TestDatabase.Create();
        var service = new EventLinkRepairService(db.Jobs, db.Events, db.SettingsRepo);
        var first = await service.RepairOnceAsync();
        Assert.False(first.AlreadyDone);
        Assert.NotNull(await db.SettingsRepo.GetAsync(EventLinkRepairService.MarkerKey, default));

        var second = await service.RepairOnceAsync();
        Assert.True(second.AlreadyDone);
        Assert.Equal(0, second.MovedEvents);
    }

    [Fact]
    public async Task Repair_DoesNotMoveEventWithinOriginalLifecycle()
    {
        using var db = TestDatabase.Create();
        var end = Origin.AddMinutes(5);
        var job = Job(
            jobId: 902,
            document: "打印文档",
            first: Origin,
            end: end,
            ended: end,
            copies: 9,
            quantity: 9,
            status: JobLifecycleState.Completed,
            eventLogOutcome: EventLogOutcome.Completed,
            eventLogPages: 1,
            eventLogRecordId: 9010,
            source: JobRecordSource.EventLog);
        var id = await db.Jobs.InsertAsync(job, default);
        await InsertEventAsync(db, id, job, PrintEventType.Completed, end.AddSeconds(-0.3), pages: 1,
            notes: "结局由事件日志验证/补录；份数 9，模板每份页数 未知，估算需复核；由打印操作日志补录/校验完成",
            sourceKey: "Microsoft-Windows-PrintService/Operational|9010|Completed");

        var report = await new EventLinkRepairService(db.Jobs, db.Events, db.SettingsRepo).RepairAsync();
        Assert.Equal(0, report.MovedEvents);
        var after = await db.Jobs.GetByIdAsync(id, default);
        Assert.Equal(9, after!.RegisteredQuantity);
        Assert.Equal(JobLifecycleState.Completed, after.Status);
    }

    private static PrintJobRecord Job(
        int jobId,
        string document,
        DateTime first,
        DateTime end,
        DateTime ended,
        int copies,
        int quantity,
        JobLifecycleState status,
        EventLogOutcome eventLogOutcome,
        int? eventLogPages,
        long? eventLogRecordId,
        JobRecordSource source,
        string templateName = "",
        int totalPages = 0,
        string errorMessage = "")
    {
        return new PrintJobRecord
        {
            JobKey = JobIdentity.BuildKey(TestData.PrinterName, jobId, first),
            PrinterName = TestData.PrinterName,
            JobId = jobId,
            DocumentName = document,
            TemplateName = templateName,
            FirstSeenUtc = first,
            DisappearedAtUtc = end,
            EndedAtUtc = ended,
            LastUpdatedUtc = ended,
            TotalPages = totalPages,
            Copies = copies,
            Status = status,
            IsTerminal = true,
            EventLogOutcome = eventLogOutcome,
            EventLogPages = eventLogPages,
            EventLogRecordId = eventLogRecordId,
            RegisteredQuantity = quantity,
            QuantitySource = eventLogOutcome == EventLogOutcome.Completed
                ? QuantitySource.EventLogPages
                : QuantitySource.TotalPagesEstimate,
            QuantityConfidence = copies > 1 ? QuantityConfidence.Estimated : QuantityConfidence.Confirmed,
            NeedsReview = true,
            ErrorMessage = errorMessage,
            Source = source,
        };
    }

    private static async Task InsertEventAsync(
        TestDatabase db,
        long jobDbId,
        PrintJobRecord job,
        PrintEventType type,
        DateTime time,
        int? pages,
        string notes,
        string? sourceKey,
        string errorDescription = "")
    {
        await db.Events.InsertAsync(new PrintEventRecord
        {
            JobDbId = jobDbId,
            JobKey = job.JobKey,
            PrinterName = job.PrinterName,
            JobId = job.JobId,
            DocumentName = job.DocumentName,
            EventType = type,
            EventTimeUtc = time,
            Pages = pages,
            ErrorDescription = errorDescription,
            Notes = notes,
            Source = sourceKey is null ? EventSource.Spooler : EventSource.EventLog,
            SourceEventKey = sourceKey,
            RecordedAtUtc = time,
        }, default);
    }
}
