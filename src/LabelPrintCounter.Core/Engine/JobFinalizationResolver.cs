using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Engine;

public sealed class JobFinalization
{
    public JobLifecycleState Status { get; init; }
    public PrintEventType EventType { get; init; }
    public int RegisteredQuantity { get; init; }
    public QuantitySource QuantitySource { get; init; }
    public QuantityConfidence QuantityConfidence { get; init; }
    public bool NeedsReview { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
    public string EventNotes { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
}

/// <summary>任务从活动状态结束时，根据最后状态、页数和事件日志证据判定最终结局。</summary>
public static class JobFinalizationResolver
{
    /// <summary>队列最后一次快照是否已报告“已打印/已提交完成”。</summary>
    public static bool HasPrintedOrCompleteFlag(PrintJobRecord job) =>
        (job.LastJobStatusFlags & (JobStatusFlags.Printed | JobStatusFlags.Complete)) != 0;

    /// <summary>最后一次观察没有错误、缺纸、离线、暂停、删除等异常状态。</summary>
    public static bool HasCleanLastObservation(PrintJobRecord job) =>
        !job.DeletingSeen &&
        JobStateMachine.StateFromJobFlags(job.LastJobStatusFlags) is null &&
        JobStateMachine.StateFromPrinterFlags(job.LastPrinterStatusFlags) is null;

    public static JobFinalization Resolve(PrintJobRecord job)
    {
        var finalState = ResolveFinalState(job);
        var decision = PageCountResolver.ResolveFinal(finalState, job);
        var preserveManual = job.QuantitySource == QuantitySource.Manual;
        var quantity = decision.Quantity;
        // 份数来自 DEVMODE/805 推断时，即使页数对齐也按“估算/需复核”，不标为已确认。
        var confidence = job.Copies > 1 && decision.Confidence == QuantityConfidence.Confirmed
            ? QuantityConfidence.Estimated
            : decision.Confidence;
        // 大份数任务尾页常来不及刷新（如 800 份只采到 786/799 页，实际已打印完）：
        // 已采到 90% 以上且非取消/失败时，按份数补足，并标记估算待复核。
        if (!preserveManual &&
            job.Copies > 1 &&
            quantity > 0 &&
            quantity < job.Copies &&
            quantity * 10L >= job.Copies * 9L &&
            finalState is JobLifecycleState.Completed or JobLifecycleState.CompletedAfterRecovery or JobLifecycleState.PendingConfirmation)
        {
            quantity = job.Copies;
            confidence = QuantityConfidence.Estimated;
        }

        var needsReview = finalState is JobLifecycleState.Completed or JobLifecycleState.CompletedAfterRecovery
            ? confidence != QuantityConfidence.Confirmed
            : true;
        if (preserveManual)
        {
            needsReview = false;
        }

        var title = finalState switch
        {
            JobLifecycleState.Completed => "任务已完成",
            JobLifecycleState.CompletedAfterRecovery => "恢复后完成",
            JobLifecycleState.Cancelled => "任务已取消",
            JobLifecycleState.PartiallyPrinted => "任务部分打印",
            JobLifecycleState.Failed => "任务失败",
            JobLifecycleState.NotPrinted => "任务未打印",
            JobLifecycleState.PendingConfirmation => "任务待确认",
            _ => "任务结束",
        };

        var errorMessage = job.ErrorMessage;
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            errorMessage = finalState switch
            {
                JobLifecycleState.Cancelled => "任务被取消或从队列删除，已打印页数需确认。",
                JobLifecycleState.PartiallyPrinted => $"仅登记 {decision.Quantity} / {job.TotalPages} 页，任务未完成即从队列消失。",
                JobLifecycleState.NotPrinted => "任务未打印即从队列消失。",
                JobLifecycleState.Failed => "任务打印失败。",
                JobLifecycleState.PendingConfirmation => "任务未出现完成或取消信号就从队列消失，页数不可靠，需人工确认。",
                _ => errorMessage,
            };
        }

        return new JobFinalization
        {
            Status = finalState,
            EventType = EventForFinalState(finalState),
            RegisteredQuantity = quantity,
            QuantitySource = decision.Source,
            QuantityConfidence = confidence,
            NeedsReview = needsReview,
            ErrorMessage = errorMessage,
            EventNotes = BuildEventNotes(finalState, job),
            Title = title,
        };
    }

    public static JobLifecycleState ResolveFinalState(PrintJobRecord job)
    {
        var peak = Math.Max(job.PagesPrinted, job.PagesPrintedPeak);
        var total = job.TotalPages;

        // 1. 事件日志证据：完成 > 取消 > 失败。
        if (job.EventLogOutcome == EventLogOutcome.Completed)
        {
            return job.HadInterruption || job.Recovered
                ? JobLifecycleState.CompletedAfterRecovery
                : JobLifecycleState.Completed;
        }

        if (job.EventLogOutcome == EventLogOutcome.Cancelled)
        {
            return JobLifecycleState.Cancelled;
        }

        // 2. 观察到 DELETING，随后消失：已取消。
        if (job.Status == JobLifecycleState.Deleting || job.DeletingSeen)
        {
            return JobLifecycleState.Cancelled;
        }

        // 3. 队列状态位已报告“已打印/已提交完成”，且最后一次观察无错误/缺纸/离线/暂停/删除：
        //    大任务中已打印页数常滞后于总页数（例如 890/1000、999/1000），应判定完成并按总页数登记。
        if (HasPrintedOrCompleteFlag(job) && HasCleanLastObservation(job))
        {
            return job.HadInterruption && job.Recovered
                ? JobLifecycleState.CompletedAfterRecovery
                : JobLifecycleState.Completed;
        }

        // 3.1 页数已足够：完成/恢复后完成。队列快照的直接证据优先于管理日志的失败证据，
        //    因为打印服务可能在失败事件之后由重试/重新提交完成任务。
        if (total > 0 && peak >= total)
        {
            return job.HadInterruption && job.Recovered
                ? JobLifecycleState.CompletedAfterRecovery
                : JobLifecycleState.Completed;
        }

        if (job.EventLogOutcome == EventLogOutcome.Failed)
        {
            return JobLifecycleState.Failed;
        }

        // 4. 正常消失且已采到至少 80% 总页数：常见于任务从队列移除、末尾页数尚未刷新，
        //    在没有错误/删除/中断/失败证据时按总页数估算完成（标记为估算/需复核），避免 890/999 被定格。
        if (total > 0 && peak > 0 && peak * 5 >= total * 4 &&
            job.EventLogOutcome == EventLogOutcome.None &&
            HasCleanLastObservation(job) &&
            (!job.HadInterruption || job.Recovered))
        {
            return job.HadInterruption && job.Recovered
                ? JobLifecycleState.CompletedAfterRecovery
                : JobLifecycleState.Completed;
        }

        // 5. 已打印部分页数但未完成：部分打印。
        if (total > 0 && peak > 0 && peak < total)
        {
            return JobLifecycleState.PartiallyPrinted;
        }

        // 5. 页数缺失或总页数为 0。
        if (total > 0)
        {
            if (JobStateMachine.IsFatalErrorState(job.Status))
            {
                return JobLifecycleState.Failed;
            }

            if (job.Status is JobLifecycleState.PaperOut or JobLifecycleState.Offline or
                JobLifecycleState.Blocked or JobLifecycleState.Paused)
            {
                return JobLifecycleState.NotPrinted;
            }

            return JobLifecycleState.PendingConfirmation;
        }

        // TotalPages = 0：Windows 可能不提供页分隔信息，不能仅凭 0 页判定失败。
        if (JobStateMachine.IsFatalErrorState(job.Status))
        {
            return JobLifecycleState.Failed;
        }

        if (peak == 0 && job.Status is JobLifecycleState.PaperOut or JobLifecycleState.Offline or
            JobLifecycleState.Blocked or JobLifecycleState.Paused or JobLifecycleState.Queued or JobLifecycleState.Discovered)
        {
            return job.Status == JobLifecycleState.Queued || job.Status == JobLifecycleState.Discovered
                ? JobLifecycleState.PendingConfirmation
                : JobLifecycleState.NotPrinted;
        }

        return JobLifecycleState.PendingConfirmation;
    }

    private static PrintEventType EventForFinalState(JobLifecycleState state) => state switch
    {
        JobLifecycleState.Completed or JobLifecycleState.CompletedAfterRecovery => PrintEventType.Completed,
        JobLifecycleState.Cancelled => PrintEventType.Cancelled,
        JobLifecycleState.PartiallyPrinted => PrintEventType.PartiallyPrinted,
        JobLifecycleState.Failed => PrintEventType.Failed,
        JobLifecycleState.NotPrinted => PrintEventType.NotPrinted,
        JobLifecycleState.PendingConfirmation => PrintEventType.PendingConfirmation,
        _ => PrintEventType.Created,
    };

    private static string BuildEventNotes(JobLifecycleState state, PrintJobRecord job)
    {
        var parts = new List<string>();
        if (state == JobLifecycleState.CompletedAfterRecovery)
        {
            parts.Add("恢复后完成");
        }
        if (job.EventLogOutcome != EventLogOutcome.None)
        {
            parts.Add("结局由事件日志验证/补录");
        }
        if (job.HadInterruption && state is not JobLifecycleState.CompletedAfterRecovery)
        {
            parts.Add("任务曾中断且未观察到恢复");
        }
        if (state is JobLifecycleState.Completed or JobLifecycleState.CompletedAfterRecovery)
        {
            if (HasPrintedOrCompleteFlag(job))
            {
                parts.Add("队列状态已报告打印完成，按总页数登记");
            }
            else if (job.TotalPages > 0 &&
                     Math.Max(job.PagesPrinted, job.PagesPrintedPeak) is var observed &&
                     observed > 0 && observed < job.TotalPages && observed * 5 >= job.TotalPages * 4)
            {
                parts.Add("末尾页数未采全，按总页数估算完成");
            }
        }
        return string.Join("；", parts);
    }
}
