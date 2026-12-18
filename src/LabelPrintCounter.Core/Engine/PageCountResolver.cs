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
        var peak = Math.Max(job.PagesPrinted, job.PagesPrintedPeak);
        if (JobFinalizationResolver.HasPrintedOrCompleteFlag(job) && job.TotalPages > 0)
        {
            return new QuantityDecision
            {
                Quantity = job.TotalPages,
                Source = QuantitySource.TotalPagesEstimate,
                Confidence = QuantityConfidence.Pending,
            };
        }

        if (peak > 0)
        {
            return new QuantityDecision
            {
                Quantity = peak,
                Source = QuantitySource.ActualPagesPrinted,
                Confidence = QuantityConfidence.Pending,
            };
        }

        if (job.TotalPages > 0)
        {
            return new QuantityDecision
            {
                Quantity = job.TotalPages,
                Source = QuantitySource.TotalPagesEstimate,
                Confidence = QuantityConfidence.Pending,
            };
        }

        return new QuantityDecision
        {
            Quantity = 0,
            Source = QuantitySource.Unknown,
            Confidence = QuantityConfidence.Pending,
        };
    }

    public static QuantityDecision ResolveFinal(JobLifecycleState finalStatus, PrintJobRecord job)
    {
        var peak = Math.Max(job.PagesPrinted, job.PagesPrintedPeak);
        var total = job.TotalPages;
        var eventPages = job.EventLogPages.GetValueOrDefault();
        var directComplete = total > 0 && peak >= total && peak > 0;
        var completionFlag = JobFinalizationResolver.HasPrintedOrCompleteFlag(job);

        switch (finalStatus)
        {
            case JobLifecycleState.Completed:
            case JobLifecycleState.CompletedAfterRecovery:
                if (directComplete)
                {
                    return new QuantityDecision
                    {
                        Quantity = peak,
                        Source = QuantitySource.ActualPagesPrinted,
                        Confidence = QuantityConfidence.Confirmed,
                    };
                }

                // 队列状态已报告已打印/完成但页数统计滞后：以总页数为准（估算，需复核）。
                if (completionFlag && total > 0)
                {
                    var quantity = Math.Max(total, eventPages);
                    return new QuantityDecision
                    {
                        Quantity = quantity,
                        Source = quantity > total && quantity == eventPages
                            ? QuantitySource.EventLogPages
                            : QuantitySource.TotalPagesEstimate,
                        Confidence = QuantityConfidence.Estimated,
                    };
                }

                if (job.EventLogOutcome == EventLogOutcome.Completed && eventPages > 0)
                {
                    var observed = Math.Max(peak, eventPages);
                    if (total > 0 && peak > 0 && observed * 5 >= total * 4)
                    {
                        var quantity = Math.Max(total, observed);
                        return new QuantityDecision
                        {
                            Quantity = quantity,
                            Source = quantity == eventPages
                                ? QuantitySource.EventLogPages
                                : quantity == peak
                                    ? QuantitySource.ActualPagesPrinted
                                    : QuantitySource.TotalPagesEstimate,
                            Confidence = QuantityConfidence.Estimated,
                        };
                    }

                    return new QuantityDecision
                    {
                        Quantity = eventPages,
                        Source = QuantitySource.EventLogPages,
                        Confidence = QuantityConfidence.Estimated,
                    };
                }

                // 正常消失且已采到至少 80% 总页数：末段页数未刷新，按总页数估算完成。
                if (total > 0 && peak > 0 && peak * 5 >= total * 4)
                {
                    return new QuantityDecision
                    {
                        Quantity = total,
                        Source = QuantitySource.TotalPagesEstimate,
                        Confidence = QuantityConfidence.Estimated,
                    };
                }

                if (peak > 0)
                {
                    return new QuantityDecision
                    {
                        Quantity = peak,
                        Source = QuantitySource.ActualPagesPrinted,
                        Confidence = QuantityConfidence.Estimated,
                    };
                }

                if (eventPages > 0)
                {
                    return new QuantityDecision
                    {
                        Quantity = eventPages,
                        Source = QuantitySource.EventLogPages,
                        Confidence = QuantityConfidence.Estimated,
                    };
                }

                if (total > 0)
                {
                    return new QuantityDecision
                    {
                        Quantity = total,
                        Source = QuantitySource.TotalPagesEstimate,
                        Confidence = QuantityConfidence.Estimated,
                    };
                }

                return new QuantityDecision
                {
                    Quantity = 0,
                    Source = QuantitySource.Unknown,
                    Confidence = QuantityConfidence.Pending,
                };

            case JobLifecycleState.PendingConfirmation:
                if (total > 0)
                {
                    return new QuantityDecision
                    {
                        Quantity = total,
                        Source = QuantitySource.TotalPagesEstimate,
                        Confidence = QuantityConfidence.Pending,
                    };
                }

                if (peak > 0)
                {
                    return new QuantityDecision
                    {
                        Quantity = peak,
                        Source = QuantitySource.ActualPagesPrinted,
                        Confidence = QuantityConfidence.Pending,
                    };
                }

                return new QuantityDecision
                {
                    Quantity = 0,
                    Source = QuantitySource.Unknown,
                    Confidence = QuantityConfidence.Pending,
                };

            default:
                // Cancelled / PartiallyPrinted / Failed / NotPrinted
                if (eventPages > 0)
                {
                    return new QuantityDecision
                    {
                        Quantity = eventPages,
                        Source = QuantitySource.EventLogPages,
                        Confidence = QuantityConfidence.Estimated,
                    };
                }

                if (peak > 0)
                {
                    return new QuantityDecision
                    {
                        Quantity = peak,
                        Source = QuantitySource.ActualPagesPrinted,
                        Confidence = QuantityConfidence.Estimated,
                    };
                }

                return new QuantityDecision
                {
                    Quantity = 0,
                    Source = QuantitySource.Unknown,
                    Confidence = QuantityConfidence.Pending,
                };
        }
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
        job.QuantityConfidence = decision.Confidence;
    }
}
