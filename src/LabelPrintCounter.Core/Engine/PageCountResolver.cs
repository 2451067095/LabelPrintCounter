using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Engine;

public sealed class QuantityDecision
{
    public int Quantity { get; init; }
    public QuantitySource Source { get; init; }
    public QuantityConfidence Confidence { get; init; }
}

/// <summary>
/// 登记数量规则。核心原则：优先使用观察到的 PagesPrinted；无法确认时使用 TotalPages
/// 或事件日志页数并显式标记为估算/待确认，绝不假装数据精确。
/// </summary>
public static class PageCountResolver
{
    /// <summary>活动任务的临时登记数量（不修改 NeedsReview）。</summary>
    public static QuantityDecision ResolveProvisional(PrintJobRecord job)
    {
        var peak = Math.Max(0, Math.Max(job.PagesPrinted, job.PagesPrintedPeak));
        var total = Math.Max(0, job.TotalPages);
        if (JobFinalizationResolver.HasPrintedOrCompleteFlag(job) &&
            JobFinalizationResolver.HasCleanLastObservation(job) && job.EventLogOutcome == EventLogOutcome.None)
        {
            var estimate = ResolveFinal(JobLifecycleState.Completed, job);
            return Decision(estimate.Quantity, estimate.Source, QuantityConfidence.Pending);
        }
        // 进度可能是累计张数，不能按份数放大。
        return peak > 0
            ? Decision(peak, QuantitySource.ActualPagesPrinted, QuantityConfidence.Pending)
            : Decision(total, QuantitySource.TotalPagesEstimate, QuantityConfidence.Pending);
    }

    private static QuantityDecision Decision(int value, QuantitySource source, QuantityConfidence confidence) =>
        value > 0 ? new QuantityDecision { Quantity = value, Source = source, Confidence = confidence }
                  : new QuantityDecision { Source = QuantitySource.Unknown, Confidence = QuantityConfidence.Pending };

    public static QuantityDecision ResolveFinal(JobLifecycleState finalStatus, PrintJobRecord job)
    {
        if (job.QuantitySource == QuantitySource.Manual)
            return new QuantityDecision { Quantity = job.RegisteredQuantity, Source = QuantitySource.Manual,
                Confidence = job.QuantityConfidence };

        var peak = Math.Max(0, Math.Max(job.PagesPrinted, job.PagesPrintedPeak));
        var total = Math.Max(0, job.TotalPages);
        var pages = Math.Max(0, job.EventLogPages.GetValueOrDefault());
        var copies = Math.Max(1, job.Copies);
        var expected = Math.Max(0, job.TemplateExpectedPages);
        if (finalStatus is not (JobLifecycleState.Completed or JobLifecycleState.CompletedAfterRecovery))
        {
            // 取消/失败的事件也可能报告页数，但它不是每份页数。
            var pending = finalStatus == JobLifecycleState.PendingConfirmation;
            var observed = Math.Max(peak, pages);
            if (pending && observed == 0)
                return Decision(total, QuantitySource.TotalPagesEstimate, QuantityConfidence.Pending);
            return Decision(observed, pages >= peak ? QuantitySource.EventLogPages : QuantitySource.ActualPagesPrinted,
                pending ? QuantityConfidence.Pending : QuantityConfidence.Estimated);
        }

        var logged = job.EventLogOutcome == EventLogOutcome.Completed && pages > 0;
        var flagged = JobFinalizationResolver.HasPrintedOrCompleteFlag(job) &&
                      JobFinalizationResolver.HasCleanLastObservation(job);
        var direct = total > 0 && peak >= total;
        var quantity = peak;
        var source = QuantitySource.ActualPagesPrinted;
        if (logged && (pages > quantity || (pages == quantity && pages != total)))
        {
            quantity = pages;
            source = QuantitySource.EventLogPages;
        }

        // 仅明确完成时才允许使用计划总页数补尾。冲突较大时保留实测下限。
        if (total > quantity && (flagged || !logged || (peak > 0 && quantity * 5L >= total * 4L)))
        {
            quantity = total;
            source = QuantitySource.TotalPagesEstimate;
        }

        if (copies > 1)
        {
            // 已展开的队列不再乘低页数。模板未知时，只在完成事件给出少量单份页数且
            // 队列没有更高进度时估算多页；单凭 2/20000 这种进度不能推断是双页模板。
            var perCopy = Math.Max(1, expected);
            if (expected == 0 && logged && pages <= Math.Min(16, copies / 10) &&
                Math.Max(total, peak) <= pages)
                perCopy = pages;
            var target = MultiplyClamped(perCopy, copies);
            if (quantity < target)
            {
                quantity = target;
                source = logged && pages == perCopy ? QuantitySource.EventLogPages : QuantitySource.TotalPagesEstimate;
            }
        }

        var confirmed = direct && quantity == peak && copies == 1 && (!logged || pages == total && peak == total);
        return Decision(quantity, source, confirmed ? QuantityConfidence.Confirmed : QuantityConfidence.Estimated);
    }

    /// <summary>人工维护的数量不被自动逻辑覆盖。</summary>
    public static void ApplyAutomatic(PrintJobRecord job, QuantityDecision decision)
    {
        if (job.QuantitySource == QuantitySource.Manual)
        {
            return;
        }

        job.RegisteredQuantity = Math.Max(0, decision.Quantity);
        job.QuantitySource = decision.Source;
        // 份数来自 DEVMODE 推断时，即使页数对齐也按“估算”处理，提示可人工确认。
        job.QuantityConfidence = job.Copies > 1 && decision.Confidence == QuantityConfidence.Confirmed
            ? QuantityConfidence.Estimated
            : decision.Confidence;
    }

    private static int MultiplyClamped(int value, int multiplier)
    {
        if (value <= 0 || multiplier <= 0)
        {
            return 0;
        }

        var product = (long)value * multiplier;
        return product >= int.MaxValue ? int.MaxValue : (int)product;
    }
}
