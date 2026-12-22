using System.Reflection;
using System.Runtime.InteropServices;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Printing;

namespace LabelPrintCounter.Tests;

public sealed class HighVolumeQuantityTests
{
    [Fact]
    public void Finalize_TwentyThousandCopies_PrintedFlagWithTinyQueuePages_UsesTarget()
    {
        // 高份数 + 队列 TotalPages/PagesPrinted 仍停在 1/2（未展开或滞后）+ Printed 标志：
        // 旧逻辑 completionFlag 分支只取 total=2，直接登记 2；现应补齐到 20000。
        var job = Job(total: 2, peak: 2, copies: 20000, expectedPages: 1,
            statusFlags: JobStatusFlags.Printing | JobStatusFlags.Printed);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Completed, result.Status);
        Assert.Equal(20000, result.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Estimated, result.QuantityConfidence);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void Finalize_TwentyThousandCopies_OnePageUnexpanded_UsesTarget()
    {
        var job = Job(total: 1, peak: 1, copies: 20000, expectedPages: 1,
            statusFlags: JobStatusFlags.Printing | JobStatusFlags.Printed);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(20000, result.RegisteredQuantity);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void Finalize_MaxDevModeCopies_IsAccepted()
    {
        var job = Job(total: 1, peak: 1, copies: 32767, expectedPages: 1,
            statusFlags: JobStatusFlags.Printing | JobStatusFlags.Printed);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(32767, result.RegisteredQuantity);
    }

    [Fact]
    public void Finalize_FiveThousandCopies_TwoPagesPerCopy_TailMissing_UsesTemplateTarget()
    {
        // 每份 2 页、5000 份 → 目标 10000；尾页只采到 9000，应补齐为 10000（估算）。
        var job = Job(total: 0, peak: 9000, copies: 5000, expectedPages: 2,
            statusFlags: JobStatusFlags.Printing | JobStatusFlags.Printed);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Completed, result.Status);
        Assert.Equal(10000, result.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Estimated, result.QuantityConfidence);
    }

    [Fact]
    public void Finalize_FiveThousandCopies_EightyEightPercentTail_KeepsObserved()
    {
        // 没有明确完成信号，88% 不能补满。
        var job = Job(total: 0, peak: 4400, copies: 5000, expectedPages: 1);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.PendingConfirmation, result.Status);
        Assert.Equal(4400, result.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Pending, result.QuantityConfidence);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void Finalize_FiveThousandCopies_BelowEightyPercent_IsNotInflated()
    {
        // 仅采到 3000/10000（30%）且无完成信号：不能硬补成 10000，保持实测值待确认。
        var job = Job(total: 0, peak: 3000, copies: 5000, expectedPages: 2);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.PendingConfirmation, result.Status);
        Assert.Equal(3000, result.RegisteredQuantity);
    }

    [Fact]
    public void Finalize_CancelledJob_IsNotToppedUpToCopies()
    {
        var job = Job(total: 0, peak: 4000, copies: 5000, expectedPages: 1);
        job.Status = JobLifecycleState.Deleting;
        job.DeletingSeen = true;

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Cancelled, result.Status);
        Assert.Equal(4000, result.RegisteredQuantity);
    }

    [Fact]
    public void Finalize_ExpandedTwentyThousandPages_DoesNotDoubleCountCopies()
    {
        var job = Job(total: 20000, peak: 20000, copies: 20000, expectedPages: 1);

        var result = JobFinalizationResolver.Resolve(job);

        Assert.Equal(JobLifecycleState.Completed, result.Status);
        Assert.Equal(20000, result.RegisteredQuantity);
        Assert.Equal(QuantityConfidence.Estimated, result.QuantityConfidence);
    }

    [Fact]
    public async Task HighVolume_ActiveUpdatesAndPrinterUpserts_AreThrottled()
    {
        using var db = TestDatabase.Create();
        var harness = new EngineHarness(db);
        await harness.StartAsync();
        var submitted = harness.Clock.UtcNow;
        var jobs = Enumerable.Range(1, 3)
            .Select(id => TestData.Job(id, $"批量标签{id}.xlsx", totalPages: 50000, pagesPrinted: 0,
                submittedAtUtc: submitted))
            .ToArray();

        harness.Collector.Next = TestData.Collection(TestData.Printer(jobs: jobs));
        await harness.Service.RunCycleAsync();
        var activeBaseline = harness.Service.ActivePersistCount;
        var printerBaseline = harness.Service.PrinterPersistCount;

        // 300 个 60ms 周期 = 18 秒模拟；页数持续增长，状态不变。
        for (var cycle = 0; cycle < 300; cycle++)
        {
            harness.Clock.Advance(TimeSpan.FromMilliseconds(60));
            var snapshots = Enumerable.Range(1, 3)
                .Select(id => TestData.Job(id, $"批量标签{id}.xlsx", totalPages: 50000,
                    pagesPrinted: Math.Min(50000, (cycle + 1) * 10), submittedAtUtc: submitted))
                .ToArray();
            harness.Collector.Next = TestData.Collection(TestData.Printer(jobs: snapshots));
            await harness.Service.RunCycleAsync();
        }

        var activeWrites = harness.Service.ActivePersistCount - activeBaseline;
        var printerWrites = harness.Service.PrinterPersistCount - printerBaseline;

        // 无节流时约 900 次活动写库 + 300 次打印机写库；节流后活动写库约 1 次/任务/秒，打印机约 1 次/15 秒。
        Assert.True(activeWrites <= 80, $"活动任务写库过多：{activeWrites}");
        Assert.True(printerWrites <= 3, $"打印机状态写库过多：{printerWrites}");
        var terminalOrActive = await db.Jobs.GetActiveAsync(default);
        Assert.Equal(3, terminalOrActive.Count);
    }

    [Fact]
    public void ReadJobCopies_AcceptsUpToSignedShortMax_AndRejectsInvalidValues()
    {
        // DEVMODE.dmCopies 是 signed short；旧版上限 9999 会把 10000–32767 份直接当成 1 份。
        var method = typeof(WinSpoolPrinterCollector).GetMethod(
            "ReadJobCopies", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            Marshal.WriteInt16(buffer, 68, 220); // dmSize

            Marshal.WriteInt16(buffer, 86, 10000);
            Assert.Equal(10000, (int)method!.Invoke(null, new object[] { buffer })!);

            Marshal.WriteInt16(buffer, 86, 20000);
            Assert.Equal(20000, (int)method.Invoke(null, new object[] { buffer })!);

            Marshal.WriteInt16(buffer, 86, short.MaxValue);
            Assert.Equal(32767, (int)method.Invoke(null, new object[] { buffer })!);

            Marshal.WriteInt16(buffer, 86, 1);
            Assert.Equal(1, (int)method.Invoke(null, new object[] { buffer })!);

            Marshal.WriteInt16(buffer, 86, -1);
            Assert.Equal(1, (int)method.Invoke(null, new object[] { buffer })!);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static PrintJobRecord Job(
        int total,
        int peak,
        int copies,
        int expectedPages,
        uint statusFlags = 0)
    {
        return new PrintJobRecord
        {
            Status = JobLifecycleState.Printing,
            TotalPages = total,
            PagesPrinted = peak,
            PagesPrintedPeak = peak,
            Copies = copies,
            TemplateExpectedPages = expectedPages,
            LastJobStatusFlags = statusFlags,
            FirstSeenUtc = DateTime.UtcNow,
            LastUpdatedUtc = DateTime.UtcNow,
        };
    }
}
