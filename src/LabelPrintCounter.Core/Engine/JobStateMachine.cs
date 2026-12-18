using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Engine;

public readonly record struct JobTransition(
    bool Changed,
    PrintEventType? EventType,
    bool EnteredInterruption,
    bool IsRecovery);

/// <summary>任务状态机的纯判定逻辑。</summary>
public static class JobStateMachine
{
    public static bool IsTerminal(JobLifecycleState state) => state is
        JobLifecycleState.Cancelled or
        JobLifecycleState.PartiallyPrinted or
        JobLifecycleState.Completed or
        JobLifecycleState.CompletedAfterRecovery or
        JobLifecycleState.Failed or
        JobLifecycleState.NotPrinted or
        JobLifecycleState.PendingConfirmation;

    /// <summary>会中断打印、之后恢复时需记录“恢复”的状态。</summary>
    public static bool IsInterruptedState(JobLifecycleState state) => state is
        JobLifecycleState.Paused or
        JobLifecycleState.PaperOut or
        JobLifecycleState.Offline or
        JobLifecycleState.Blocked or
        JobLifecycleState.Error or
        JobLifecycleState.UserIntervention;

    public static bool IsFatalErrorState(JobLifecycleState state) => state is
        JobLifecycleState.Error or
        JobLifecycleState.UserIntervention;

    /// <summary>
    /// 根据任务状态位、打印机状态位和上一状态推导最新的活动状态。
    /// 优先级：正在删除 &gt; 缺纸 &gt; 离线 &gt; 错误 &gt; 需人工干预 &gt; 阻塞 &gt; 暂停 &gt; 打印中 &gt; 排队。
    /// </summary>
    public static JobLifecycleState DetermineObservedState(
        PrintJobSnapshot job,
        PrinterSnapshot printer,
        JobLifecycleState? previous,
        bool isNew)
    {
        var jobState = StateFromJobFlags(job.StatusFlags);
        if (jobState.HasValue)
        {
            return jobState.Value;
        }

        var printerState = StateFromPrinterFlags(printer.StatusFlags);
        if (printerState.HasValue)
        {
            return printerState.Value;
        }

        if ((job.StatusFlags & (JobStatusFlags.Printing | JobStatusFlags.RenderingLocally)) != 0)
        {
            return JobLifecycleState.Printing;
        }

        if ((job.StatusFlags & JobStatusFlags.Spooling) != 0)
        {
            return JobLifecycleState.Queued;
        }

        if (isNew || previous is null || previous == JobLifecycleState.Discovered)
        {
            return isNew ? JobLifecycleState.Discovered : JobLifecycleState.Queued;
        }

        if (previous == JobLifecycleState.Printing)
        {
            return JobLifecycleState.Printing;
        }

        if (IsInterruptedState(previous.Value))
        {
            return JobLifecycleState.Queued;
        }

        return JobLifecycleState.Queued;
    }

    public static JobLifecycleState? StateFromJobFlags(uint flags)
    {
        if ((flags & JobStatusFlags.Deleting) != 0) return JobLifecycleState.Deleting;
        if ((flags & JobStatusFlags.PaperOut) != 0) return JobLifecycleState.PaperOut;
        if ((flags & JobStatusFlags.Offline) != 0) return JobLifecycleState.Offline;
        if ((flags & JobStatusFlags.Error) != 0) return JobLifecycleState.Error;
        if ((flags & JobStatusFlags.UserIntervention) != 0) return JobLifecycleState.UserIntervention;
        if ((flags & JobStatusFlags.BlockedDevQ) != 0) return JobLifecycleState.Blocked;
        if ((flags & JobStatusFlags.Paused) != 0) return JobLifecycleState.Paused;
        return null;
    }

    public static JobLifecycleState? StateFromPrinterFlags(uint flags)
    {
        if (PrinterStatusFlags.IsPaperOut(flags)) return JobLifecycleState.PaperOut;
        if (PrinterStatusFlags.IsOffline(flags)) return JobLifecycleState.Offline;
        if (PrinterStatusFlags.IsError(flags)) return JobLifecycleState.Error;
        if (PrinterStatusFlags.IsUserIntervention(flags)) return JobLifecycleState.UserIntervention;
        if (PrinterStatusFlags.IsPaused(flags)) return JobLifecycleState.Paused;
        return null;
    }

    /// <summary>打印机状态位中本次需要登记到打印事件表的异常状态（按优先级去重）。</summary>
    public static IReadOnlyList<JobLifecycleState> GetPrinterIssueStates(uint flags)
    {
        var result = new List<JobLifecycleState>();
        if (PrinterStatusFlags.IsPaperOut(flags)) result.Add(JobLifecycleState.PaperOut);
        if (PrinterStatusFlags.IsOffline(flags)) result.Add(JobLifecycleState.Offline);
        if (PrinterStatusFlags.IsError(flags)) result.Add(JobLifecycleState.Error);
        if (PrinterStatusFlags.IsUserIntervention(flags)) result.Add(JobLifecycleState.UserIntervention);
        if (PrinterStatusFlags.IsPaused(flags)) result.Add(JobLifecycleState.Paused);
        return result;
    }

    /// <summary>计算从 previous 到 current 的状态变化及应记录的事件。</summary>
    public static JobTransition EvaluateTransition(JobLifecycleState previous, JobLifecycleState current)
    {
        if (previous == current)
        {
            return new JobTransition(false, null, false, false);
        }

        if (IsInterruptedState(current))
        {
            return new JobTransition(true, EventForState(current), true, false);
        }

        if (IsInterruptedState(previous) &&
            current is JobLifecycleState.Queued or JobLifecycleState.Printing)
        {
            return new JobTransition(true, PrintEventType.Recovered, false, true);
        }

        return current switch
        {
            JobLifecycleState.Printing => new JobTransition(true, PrintEventType.Started, false, false),
            JobLifecycleState.Queued => new JobTransition(true, PrintEventType.Queued, false, false),
            JobLifecycleState.Deleting => new JobTransition(true, PrintEventType.Deleting, false, false),
            JobLifecycleState.Discovered => new JobTransition(true, null, false, false),
            _ => new JobTransition(true, EventForState(current), false, false),
        };
    }

    public static PrintEventType EventForState(JobLifecycleState state) => state switch
    {
        JobLifecycleState.Queued => PrintEventType.Queued,
        JobLifecycleState.Printing => PrintEventType.Started,
        JobLifecycleState.Paused => PrintEventType.Paused,
        JobLifecycleState.PaperOut => PrintEventType.PaperOut,
        JobLifecycleState.Offline => PrintEventType.Offline,
        JobLifecycleState.Blocked => PrintEventType.Blocked,
        JobLifecycleState.Error => PrintEventType.Error,
        JobLifecycleState.UserIntervention => PrintEventType.UserIntervention,
        JobLifecycleState.Deleting => PrintEventType.Deleting,
        JobLifecycleState.Cancelled => PrintEventType.Cancelled,
        JobLifecycleState.PartiallyPrinted => PrintEventType.PartiallyPrinted,
        JobLifecycleState.Completed => PrintEventType.Completed,
        JobLifecycleState.CompletedAfterRecovery => PrintEventType.Completed,
        JobLifecycleState.Failed => PrintEventType.Failed,
        JobLifecycleState.NotPrinted => PrintEventType.NotPrinted,
        JobLifecycleState.PendingConfirmation => PrintEventType.PendingConfirmation,
        _ => PrintEventType.Created,
    };
}
