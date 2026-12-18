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
        var rawPeak = Math.Max(job.PagesPrinted, job.PagesPrintedPeak);
        var (total, peak, _) = ApplyCopies(job.TotalPages, rawPeak, job.Copies, job.TemplateExpectedPages);
        if (JobFinalizationResolver.HasPrintedOrCompleteFlag(job) && total > 0)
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

        if (total > 0)
        {
            return new QuantityDecision
            {
                Quantity = total,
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
        var rawPeak = Math.Max(job.PagesPrinted, job.PagesPrintedPeak);
        var copies = Math.Max(1, job.Copies);
        var expectedPages = Math.Max(0, job.TemplateExpectedPages);
        var rawEventPages = job.EventLogPages.GetValueOrDefault();
        // 307 的页数同样是“单份页数”；805 的份数需在事件页数上生效（若尚未展开）。
        var eventPages = ShouldMultiplyCopies(rawEventPages, copies, expectedPages)
            ? rawEventPages * copies
            : rawEventPages;
        var (total, peak, _) = ApplyCopies(job.TotalPages, rawPeak, copies, expectedPages);
        if (total == 0 && peak == 0 && eventPages == 0 && job.Copies > 1)
        {
            // 完全没有页数信息，但 DEVMODE 明确记录了份数：按“每份 1 页”兜底，避免 800 份被登记为 0。
            total = job.Copies;
        }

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
        // 份数来自 DEVMODE 推断时，即使页数对齐也按“估算”处理，提示可人工确认。
        job.QuantityConfidence = job.Copies > 1 && decision.Confidence == QuantityConfidence.Confirmed
            ? QuantityConfidence.Estimated
            : decision.Confidence;
    }

    /// <summary>
    /// 处理驱动未把份数展开进页数的情况：若 DEVMODE 份数 &gt; 1，且观察到的页数小于份数
    /// （或有模板每份页数时不超过它），则按“每份页数 × 份数”估算。WPS 通常会把副本直接展开成
    /// TotalPages（此时份数=1）；若驱动同时保留 dmCopies 且页数已展开，为避免重复放大，
    /// 页数达到“份数 × 每份页数”时不再相乘。
    /// </summary>
    private static (int Total, int Peak, bool Applied) ApplyCopies(int total, int peak, int copies, int expectedPages)
    {
        copies = Math.Max(1, copies);
        if (copies == 1)
        {
            return (total, peak, false);
        }

        var totalMultiplied = ShouldMultiplyCopies(total, copies, expectedPages);
        var peakMultiplied = ShouldMultiplyCopies(peak, copies, expectedPages);
        if (totalMultiplied)
        {
            total *= copies;
        }

        if (peakMultiplied)
        {
            peak *= copies;
        }

        return (total, peak, totalMultiplied || peakMultiplied);
    }

    private static bool ShouldMultiplyCopies(int value, int copies, int expectedPages)
    {
        if (value <= 0)
        {
            return false;
        }

        if (expectedPages > 0)
        {
            return value <= expectedPages && (long)value < (long)copies * expectedPages;
        }

        // 每份页数未知时，只有“页数明显小”才视为未展开的每份页数。
        // 大份数场景下，WPS 等应用会把副本展开成几百页（例如 800 份对应 786/799/800 页），
        // 若仅凭 value < copies 就相乘，会把 786 页误放大成 60 多万；因此大份数只在
        // 页数不超过少量页（≤16 且 ≤copies/10）时才按每份页数处理。
        if (copies >= 10)
        {
            return value <= Math.Min(16, Math.Max(2, copies / 10));
        }

        return value < copies;
    }
}
