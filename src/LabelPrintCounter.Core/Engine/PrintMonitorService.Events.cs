using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Engine;

public sealed partial class PrintMonitorService
{
    private readonly List<RenderingCopyHint> _renderingCopyHints = new();

    /// <summary>
    /// 记录事件 805（RenderJobDiag）中的份数；307 的 PagesPrinted 可能只是单份页数，
    /// 需用同一 JobId 的 805 Copies 才能还原总打印量。仅在 Copies&gt;1 时保留。
    /// </summary>
    private void RememberRenderingCopies(PrintLogEvent logEvent)
    {
        if (logEvent.Role != PrintLogEventRole.Rendering || logEvent.JobId is not > 0 || logEvent.Copies is not > 1)
        {
            return;
        }

        var hint = new RenderingCopyHint(logEvent.JobId.Value, logEvent.Copies.Value,
            logEvent.PrinterName ?? string.Empty, logEvent.TimeCreatedUtc);
        // 批量回读时只合并相同时间的重复提示，保留 JobId 复用前的旧批次。
        _renderingCopyHints.RemoveAll(h => h == hint);
        _renderingCopyHints.Add(hint);
    }

    /// <summary>
    /// 同编号、30 分钟内优先匹配同一打印机，拒绝借用其他打印机的份数。
    /// WPS 等应用把多份展开成多次渲染时，307 的 PagesPrinted 往往只有 1（单份页数）。
    /// </summary>
    private int? TakeRenderingCopies(PrintLogEvent completed)
    {
        if (completed.JobId is not > 0)
        {
            return null;
        }

        var earliest = completed.TimeCreatedUtc.AddMinutes(-30);
        var latest = completed.TimeCreatedUtc.AddSeconds(2);
        var matches = _renderingCopyHints
            .Where(h => h.JobId == completed.JobId && h.TimeUtc >= earliest && h.TimeUtc <= latest)
            .OrderByDescending(h => h.TimeUtc <= completed.TimeCreatedUtc)
            .ThenByDescending(h => h.TimeUtc)
            .ToList();
        if (matches.Count == 0)
        {
            return null;
        }

        var best = matches.FirstOrDefault(h =>
                       !string.IsNullOrWhiteSpace(h.PrinterName) &&
                       !string.IsNullOrWhiteSpace(completed.PrinterName) &&
                       JobIdentity.PrinterEquals(h.PrinterName, completed.PrinterName))
                   ?? (matches.Count == 1 && string.IsNullOrWhiteSpace(matches[0].PrinterName)
                       ? matches[0] : null);
        if (best is null) return null;
        _renderingCopyHints.Remove(best);
        return best.Copies;
    }

    private async Task ProcessLogEventAsync(PrintLogEvent logEvent, DateTime now, CancellationToken cancellationToken)
    {
        switch (logEvent.Role)
        {
            case PrintLogEventRole.Completed:
                await ProcessCompletedEventAsync(logEvent, now, cancellationToken).ConfigureAwait(false);
                break;
            case PrintLogEventRole.Deleted:
                await ProcessDeletedEventAsync(logEvent, now, cancellationToken).ConfigureAwait(false);
                break;
            case PrintLogEventRole.Paused:
                await ProcessPausedEventAsync(logEvent, now, cancellationToken).ConfigureAwait(false);
                break;
            case PrintLogEventRole.Resumed:
                await ProcessResumedEventAsync(logEvent, now, cancellationToken).ConfigureAwait(false);
                break;
            case PrintLogEventRole.Deleting:
                await ProcessDeletingEventAsync(logEvent, now, cancellationToken).ConfigureAwait(false);
                break;
            case PrintLogEventRole.Failed:
                await ProcessFailureEventAsync(logEvent, now, cancellationToken).ConfigureAwait(false);
                break;
            case PrintLogEventRole.Spooling:
            case PrintLogEventRole.Printing:
            case PrintLogEventRole.Rendering:
            case PrintLogEventRole.Unknown:
            default:
                // 800/801/805 是作业诊断事件，不含打印机/文档名；生命周期以快照为主。
                break;
        }
    }

    private static string MakeEventSourceKey(PrintLogEvent logEvent) =>
        $"{logEvent.LogName}|{logEvent.RecordId}|{logEvent.Role}";

    private static EventSource EventSourceFor(PrintLogEvent logEvent) =>
        logEvent.Role == PrintLogEventRole.Failed ? EventSource.AdminEventLog : EventSource.EventLog;

    private static bool IsTemporallyClose(PrintJobRecord record, DateTime eventTimeUtc, DateTime nowUtc)
    {
        var anchor = record.EndedAtUtc ?? record.LastUpdatedUtc;
        return Math.Abs((anchor - eventTimeUtc).TotalHours) <= 24 ||
               Math.Abs((anchor - nowUtc).TotalHours) <= 24;
    }

    /// <summary>
    /// 事件日志匹配终态任务的时间窗口：任务在事件发生时仍处于生命周期内（首次发现后、原始结束前），
    /// 且原始结束时间距事件不超过 2 分钟。JobId 会在高负荷下很快回绕，旧版按“文档名兼容 + 24 小时”匹配
    /// 会把“打印文档”（未开启文档名策略）的 307 事件挂到几天前同 JobId 的旧任务上，留下待确认并污染旧记录。
    /// </summary>
    private static readonly TimeSpan EventLifecycleMatchWindow = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 事件日志找不到活动任务时，按“打印机 + JobId + 事件时间落在任务原始生命周期内”选择终态任务。
    /// 不再用文档名作为硬过滤：未开启文档名策略时 307/310 的文档名统一是“打印文档”，
    /// 旧任务可能恰好同名，而当前任务反而是“天虹标签.xlsx”。优先原始结束时间最近者；
    /// 仅当 2 秒内仍有多个候选时，用文档名做次要判据。
    /// </summary>
    private async Task<PrintJobRecord?> FindRecentTerminalJobForEventAsync(
        PrintLogEvent logEvent,
        CancellationToken cancellationToken)
    {
        if (logEvent.JobId is not > 0 || string.IsNullOrWhiteSpace(logEvent.PrinterName))
        {
            return null;
        }

        var candidates = await _jobs.FindByPrinterAndJobIdAsync(
                logEvent.PrinterName, logEvent.JobId.Value, cancellationToken)
            .ConfigureAwait(false);
        var matches = new List<(PrintJobRecord Job, double EndDistance, double AnchorDistance, bool DocumentCompatible)>();
        foreach (var job in candidates)
        {
            if (!job.IsTerminal)
            {
                continue;
            }

            var firstSeen = job.FirstSeenUtc;
            var originalEnd = job.DisappearedAtUtc ?? job.EndedAtUtc ?? job.LastUpdatedUtc;
            var eventTime = logEvent.TimeCreatedUtc;
            if (eventTime < firstSeen.AddSeconds(-2) || eventTime > originalEnd.Add(EventLifecycleMatchWindow))
            {
                continue;
            }

            var anchor = job.EndedAtUtc ?? job.LastUpdatedUtc;
            matches.Add((
                job,
                Math.Abs((originalEnd - eventTime).TotalSeconds),
                Math.Abs((anchor - eventTime).TotalSeconds),
                JobIdentity.DocumentNamesCompatible(job.DocumentName, logEvent.DocumentName)));
        }

        if (matches.Count == 0)
        {
            return await FindMergedMultiSheetAliasJobAsync(logEvent, cancellationToken).ConfigureAwait(false);
        }

        var nearestEnd = matches.Min(m => m.EndDistance);
        var near = matches.Where(m => m.EndDistance <= nearestEnd + 2).ToList();
        var compatible = near
            .Where(m => m.DocumentCompatible)
            .OrderBy(m => m.EndDistance)
            .ThenBy(m => m.AnchorDistance)
            .FirstOrDefault();
        if (compatible.Job is not null)
        {
            return compatible.Job;
        }

        return matches
            .OrderBy(m => m.EndDistance)
            .ThenBy(m => m.AnchorDistance)
            .First().Job;
    }

    private static bool IsTemporallyCloseWithin(PrintJobRecord record, DateTime eventTimeUtc, TimeSpan tolerance)
    {
        var anchor = record.EndedAtUtc ?? record.LastUpdatedUtc;
        return Math.Abs((anchor - eventTimeUtc).TotalMinutes) <= tolerance.TotalMinutes;
    }

    private PrintJobRecord? MatchActiveByEvent(PrintLogEvent logEvent)
    {
        if (logEvent.JobId is not > 0)
        {
            return null;
        }

        var printerEmpty = string.IsNullOrWhiteSpace(logEvent.PrinterName);
        var candidates = _active.Values
            .Where(j => j.JobId == logEvent.JobId.Value &&
                        (printerEmpty || JobIdentity.PrinterEquals(j.PrinterName, logEvent.PrinterName)))
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(logEvent.DocumentName))
        {
            var exactDocument = candidates
                .Where(j => string.Equals(JobIdentity.NormalizeDocument(j.DocumentName),
                    JobIdentity.NormalizeDocument(logEvent.DocumentName), StringComparison.Ordinal))
                .ToList();
            if (exactDocument.Count > 0)
            {
                candidates = exactDocument;
            }
            else
            {
                var compatible = candidates
                    .Where(j => JobIdentity.DocumentNamesCompatible(j.DocumentName, logEvent.DocumentName))
                    .ToList();
                if (compatible.Count > 0)
                {
                    candidates = compatible;
                }
            }
        }

        if (candidates.Count == 1)
        {
            return candidates[0];
        }

        var userMatch = candidates
            .Where(j => JobIdentity.UserNamesCompatible(j.UserName, logEvent.UserName))
            .ToList();
        if (userMatch.Count == 1)
        {
            return userMatch[0];
        }

        // 同一打印机上相同 JobId 在任一时刻应只有一个活动任务；若仍有多个，则不做猜测。
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private PrintJobRecord? FindActiveJobForFailure(PrintLogEvent logEvent)
    {
        if (string.IsNullOrWhiteSpace(logEvent.PrinterName) || string.IsNullOrWhiteSpace(logEvent.DocumentName))
        {
            return null;
        }

        var candidates = _active.Values
            .Where(j => JobIdentity.PrinterEquals(j.PrinterName, logEvent.PrinterName) &&
                        string.Equals(JobIdentity.NormalizeDocument(j.DocumentName),
                            JobIdentity.NormalizeDocument(logEvent.DocumentName), StringComparison.Ordinal))
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(logEvent.UserName))
        {
            var userMatch = candidates
                .Where(j => JobIdentity.UserNamesCompatible(j.UserName, logEvent.UserName))
                .ToList();
            if (userMatch.Count == 1)
            {
                return userMatch[0];
            }
        }

        return candidates.Count == 1 ? candidates[0] : null;
    }

    private async Task ProcessCompletedEventAsync(PrintLogEvent logEvent, DateTime now, CancellationToken cancellationToken)
    {
        if (logEvent.JobId is not > 0)
        {
            return;
        }

        var active = MatchActiveByEvent(logEvent);
        if (active is not null)
        {
            active.ErrorMessage = string.Empty;
            ApplyCompletedEvidence(active, logEvent);
            await FinalizeTrackedJobAsync(
                active,
                eventTimeUtc: logEvent.TimeCreatedUtc,
                nowUtc: now,
                source: EventSource.EventLog,
                sourceEventKey: MakeEventSourceKey(logEvent),
                eventTypeOverride: PrintEventType.Completed,
                extraNotes: "由打印操作日志确认完成",
                errorCode: $"EVENT={logEvent.EventId}",
                errorDescription: DescribeCompletedEvent(logEvent),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(logEvent.PrinterName))
        {
            return;
        }

        var candidate = await FindRecentTerminalJobForEventAsync(logEvent, cancellationToken).ConfigureAwait(false);
        if (candidate is not null)
        {
            if (candidate.Status is JobLifecycleState.Completed or JobLifecycleState.CompletedAfterRecovery)
            {
                var currentBest = Math.Max(candidate.RegisteredQuantity, Math.Max(candidate.PagesPrinted, candidate.PagesPrintedPeak));
                var incomingPages = logEvent.PagesPrinted.GetValueOrDefault();
                var incomingCopies = logEvent.Copies.GetValueOrDefault();
                if (candidate.QuantitySource == QuantitySource.Manual ||
                    IsMultiSheetSplitRecord(candidate) ||
                    (incomingPages <= currentBest && incomingCopies <= 1))
                {
                    // 补到的 307 也是核对依据。单独保留原始页数，绝不重复增加登记数或覆盖人工修正。
                    var evidence = BuildEventLogJobEvent(candidate, logEvent, PrintEventType.Completed, now,
                        MakeEventSourceKey(logEvent), "完成日志已匹配，保留原登记数量。", DescribeCompletedEvent(logEvent),
                        $"EVENT={logEvent.EventId}");
                    evidence.Pages = logEvent.PagesPrinted;
                    await InsertEventAsync(evidence, cancellationToken).ConfigureAwait(false);
                    return;
                }

                candidate.ErrorMessage = string.Empty;
                ApplyCompletedEvidence(candidate, logEvent);
                await FinalizeTrackedJobAsync(
                    candidate,
                    eventTimeUtc: logEvent.TimeCreatedUtc,
                    nowUtc: now,
                    source: EventSource.EventLog,
                    sourceEventKey: MakeEventSourceKey(logEvent),
                    eventTypeOverride: PrintEventType.Completed,
                    extraNotes: "由打印操作日志修订完成页数",
                    errorCode: $"EVENT={logEvent.EventId}",
                    errorDescription: DescribeCompletedEvent(logEvent),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return;
            }

            candidate.ErrorMessage = string.Empty;
            ApplyCompletedEvidence(candidate, logEvent);
            await FinalizeTrackedJobAsync(
                candidate,
                eventTimeUtc: logEvent.TimeCreatedUtc,
                nowUtc: now,
                source: EventSource.EventLog,
                sourceEventKey: MakeEventSourceKey(logEvent),
                eventTypeOverride: PrintEventType.Completed,
                extraNotes: "由打印操作日志补录/校验完成",
                errorCode: $"EVENT={logEvent.EventId}",
                errorDescription: DescribeCompletedEvent(logEvent),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        await CreateFallbackJobFromEventAsync(
            logEvent,
            EventLogOutcome.Completed,
            PrintEventType.Completed,
            now,
            "打印队列轮询未捕获该任务，由事件日志补录完成",
            cancellationToken).ConfigureAwait(false);
    }

    private static void ApplyCompletedEvidence(PrintJobRecord job, PrintLogEvent logEvent)
    {
        job.EventLogOutcome = EventLogOutcome.Completed;
        job.EventLogPages = logEvent.PagesPrinted;
        job.EventLogEventTimeUtc = logEvent.TimeCreatedUtc;
        job.EventLogRecordId = logEvent.RecordId;
        if (logEvent.Copies is > 1)
        {
            job.Copies = Math.Max(job.Copies, logEvent.Copies.Value);
        }

        if (logEvent.PagesPrinted is > 0)
        {
            job.PagesPrinted = Math.Max(job.PagesPrinted, logEvent.PagesPrinted.Value);
            job.PagesPrintedPeak = Math.Max(job.PagesPrintedPeak, logEvent.PagesPrinted.Value);
        }
    }

    private static string DescribeCompletedEvent(PrintLogEvent logEvent) =>
        logEvent.PagesPrinted.HasValue
            ? $"事件日志：文档已打印，页数 {logEvent.PagesPrinted.Value}。"
            : "事件日志：文档已打印。";

    private async Task ProcessDeletedEventAsync(PrintLogEvent logEvent, DateTime now, CancellationToken cancellationToken)
    {
        if (logEvent.JobId is not > 0)
        {
            return;
        }

        var active = MatchActiveByEvent(logEvent);
        if (active is not null)
        {
            active.EventLogOutcome = EventLogOutcome.Cancelled;
            active.EventLogEventTimeUtc = logEvent.TimeCreatedUtc;
            active.EventLogRecordId = logEvent.RecordId;
            await FinalizeTrackedJobAsync(
                active,
                eventTimeUtc: logEvent.TimeCreatedUtc,
                nowUtc: now,
                source: EventSource.EventLog,
                sourceEventKey: MakeEventSourceKey(logEvent),
                eventTypeOverride: PrintEventType.Deleted,
                extraNotes: "由打印操作日志确认删除/取消",
                errorCode: $"EVENT={logEvent.EventId}",
                errorDescription: "事件日志：文档已从打印队列删除（视为取消）。",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(logEvent.PrinterName))
        {
            return;
        }

        var candidate = await FindRecentTerminalJobForEventAsync(logEvent, cancellationToken).ConfigureAwait(false);
        if (candidate is not null)
        {
            if (candidate.Status is JobLifecycleState.Completed or JobLifecycleState.CompletedAfterRecovery)
            {
                return;
            }

            if (candidate.Status == JobLifecycleState.PendingConfirmation)
            {
                candidate.EventLogOutcome = EventLogOutcome.Cancelled;
                candidate.EventLogEventTimeUtc = logEvent.TimeCreatedUtc;
                candidate.EventLogRecordId = logEvent.RecordId;
                await FinalizeTrackedJobAsync(
                    candidate,
                    eventTimeUtc: logEvent.TimeCreatedUtc,
                    nowUtc: now,
                    source: EventSource.EventLog,
                    sourceEventKey: MakeEventSourceKey(logEvent),
                    eventTypeOverride: PrintEventType.Deleted,
                    extraNotes: "由打印操作日志确认删除/取消",
                    errorCode: $"EVENT={logEvent.EventId}",
                    errorDescription: "事件日志：文档已从打印队列删除（视为取消）。",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return;
            }

            await InsertEventAsync(new PrintEventRecord
            {
                JobDbId = candidate.Id,
                JobKey = candidate.JobKey,
                PrinterName = candidate.PrinterName,
                JobId = candidate.JobId,
                DocumentName = candidate.DocumentName,
                EventType = PrintEventType.Deleted,
                EventTimeUtc = logEvent.TimeCreatedUtc,
                ErrorCode = $"EVENT={logEvent.EventId}",
                ErrorDescription = "事件日志：文档已从打印队列删除。",
                Notes = "任务已有其他终态，保留原判定并补充删除事件。",
                Source = EventSource.EventLog,
                SourceEventKey = MakeEventSourceKey(logEvent),
                RecordedAtUtc = now,
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        await CreateFallbackJobFromEventAsync(
            logEvent,
            EventLogOutcome.Cancelled,
            PrintEventType.Deleted,
            now,
            "打印队列轮询未捕获该任务，由事件日志补录删除/取消",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ProcessPausedEventAsync(PrintLogEvent logEvent, DateTime now, CancellationToken cancellationToken)
    {
        var active = MatchActiveByEvent(logEvent);
        if (active is null)
        {
            return;
        }

        var sourceKey = MakeEventSourceKey(logEvent);
        if (active.Status is JobLifecycleState.PaperOut or JobLifecycleState.Offline or JobLifecycleState.Error
            or JobLifecycleState.UserIntervention or JobLifecycleState.Blocked or JobLifecycleState.Deleting)
        {
            await InsertEventAsync(BuildEventLogJobEvent(active, logEvent, PrintEventType.Paused, now, sourceKey,
                "事件日志报告暂停，但任务当前存在更严重的异常状态，保留现状态。", string.Empty, string.Empty),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (active.Status != JobLifecycleState.Paused)
        {
            var transition = JobStateMachine.EvaluateTransition(active.Status, JobLifecycleState.Paused);
            ApplyStateTransition(active, JobLifecycleState.Paused, transition, "事件日志：任务已暂停。");
            PageCountResolver.ApplyAutomatic(active, PageCountResolver.ResolveProvisional(active));
            active.LastUpdatedUtc = now;
            await _jobs.UpdateAsync(active, cancellationToken).ConfigureAwait(false);
        }

        await InsertEventAsync(BuildEventLogJobEvent(active, logEvent, PrintEventType.Paused, now, sourceKey,
            "由打印操作日志补录暂停", string.Empty, string.Empty), cancellationToken).ConfigureAwait(false);
    }

    private async Task ProcessResumedEventAsync(PrintLogEvent logEvent, DateTime now, CancellationToken cancellationToken)
    {
        var active = MatchActiveByEvent(logEvent);
        if (active is null)
        {
            return;
        }

        if (active.Status != JobLifecycleState.Paused)
        {
            return;
        }

        var sourceKey = MakeEventSourceKey(logEvent);
        var transition = JobStateMachine.EvaluateTransition(JobLifecycleState.Paused, JobLifecycleState.Printing);
        ApplyStateTransition(active, JobLifecycleState.Printing, transition, "事件日志：任务恢复打印。");
        PageCountResolver.ApplyAutomatic(active, PageCountResolver.ResolveProvisional(active));
        active.LastUpdatedUtc = now;
        await _jobs.UpdateAsync(active, cancellationToken).ConfigureAwait(false);
        await InsertEventAsync(BuildEventLogJobEvent(active, logEvent, PrintEventType.Recovered, now, sourceKey,
            "由打印操作日志补录恢复", string.Empty, string.Empty), cancellationToken).ConfigureAwait(false);
    }

    private async Task ProcessDeletingEventAsync(PrintLogEvent logEvent, DateTime now, CancellationToken cancellationToken)
    {
        if (logEvent.JobId is not > 0)
        {
            return;
        }

        var candidates = _active.Values.Where(j => j.JobId == logEvent.JobId.Value).ToList();
        if (candidates.Count != 1)
        {
            // 诊断事件 802 只有 JobId；跨打印机不唯一时不猜测。
            return;
        }

        var active = candidates[0];
        var sourceKey = MakeEventSourceKey(logEvent);
        if (active.Status == JobLifecycleState.Deleting)
        {
            return;
        }

        var transition = JobStateMachine.EvaluateTransition(active.Status, JobLifecycleState.Deleting);
        ApplyStateTransition(active, JobLifecycleState.Deleting, transition, "事件日志：作业正在删除，可能取消。");
        PageCountResolver.ApplyAutomatic(active, PageCountResolver.ResolveProvisional(active));
        active.LastUpdatedUtc = now;
        await _jobs.UpdateAsync(active, cancellationToken).ConfigureAwait(false);
        await InsertEventAsync(BuildEventLogJobEvent(active, logEvent, PrintEventType.Deleting, now, sourceKey,
            "事件日志：正在删除作业，后续消失则登记为已取消", string.Empty, string.Empty),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ProcessFailureEventAsync(PrintLogEvent logEvent, DateTime now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(logEvent.PrinterName))
        {
            return;
        }

        var active = FindActiveJobForFailure(logEvent);
        if (active is not null)
        {
            await ApplyFailureEvidenceToActiveAsync(active, logEvent, now, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(logEvent.DocumentName))
        {
            await InsertEventAsync(new PrintEventRecord
            {
                PrinterName = logEvent.PrinterName,
                EventType = PrintEventType.Error,
                EventTimeUtc = logEvent.TimeCreatedUtc,
                ErrorCode = string.IsNullOrWhiteSpace(logEvent.ErrorCode)
                    ? $"EVENT={logEvent.EventId}"
                    : $"EVENT={logEvent.EventId};{logEvent.ErrorCode}",
                ErrorDescription = DescribeFailure(logEvent),
                Notes = "管理日志报告打印失败（事件不含文档名，无法关联具体任务）",
                Source = EventSource.AdminEventLog,
                SourceEventKey = MakeEventSourceKey(logEvent),
                RecordedAtUtc = now,
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        var candidates = (await _jobs.FindRecentByDocumentAsync(
                logEvent.PrinterName, logEvent.DocumentName, now.AddDays(-1), cancellationToken).ConfigureAwait(false))
            .Where(r => r.IsTerminal &&
                        string.Equals(JobIdentity.NormalizeDocument(r.DocumentName),
                            JobIdentity.NormalizeDocument(logEvent.DocumentName), StringComparison.Ordinal) &&
                        IsTemporallyClose(r, logEvent.TimeCreatedUtc, now))
            .OrderByDescending(r => r.LastUpdatedUtc)
            .ToList();
        if (candidates.Count > 0)
        {
            var candidate = candidates[0];
            var sourceKey = MakeEventSourceKey(logEvent);
            if (candidate.Status is JobLifecycleState.Completed or JobLifecycleState.CompletedAfterRecovery)
            {
                await InsertEventAsync(new PrintEventRecord
                {
                    JobDbId = candidate.Id,
                    JobKey = candidate.JobKey,
                    PrinterName = candidate.PrinterName,
                    JobId = candidate.JobId,
                    DocumentName = candidate.DocumentName,
                    EventType = PrintEventType.Error,
                    EventTimeUtc = logEvent.TimeCreatedUtc,
                    ErrorCode = $"EVENT={logEvent.EventId};{logEvent.ErrorCode}",
                    ErrorDescription = DescribeFailure(logEvent),
                    Notes = "任务已有完成证据，忽略失败事件对结局的修改。",
                    Source = EventSource.AdminEventLog,
                    SourceEventKey = sourceKey,
                    RecordedAtUtc = now,
                }, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (candidate.Status is JobLifecycleState.PendingConfirmation or JobLifecycleState.NotPrinted
                or JobLifecycleState.PartiallyPrinted or JobLifecycleState.Cancelled)
            {
                candidate.EventLogOutcome = EventLogOutcome.Failed;
                candidate.EventLogPages = logEvent.PagesPrinted;
                candidate.EventLogEventTimeUtc = logEvent.TimeCreatedUtc;
                candidate.EventLogRecordId = logEvent.RecordId;
                candidate.ErrorMessage = DescribeFailure(logEvent);
                if (logEvent.PagesPrinted is > 0)
                {
                    candidate.PagesPrinted = Math.Max(candidate.PagesPrinted, logEvent.PagesPrinted.Value);
                    candidate.PagesPrintedPeak = Math.Max(candidate.PagesPrintedPeak, logEvent.PagesPrinted.Value);
                }

                if (logEvent.TotalPages is > 0)
                {
                    candidate.TotalPages = Math.Max(candidate.TotalPages, logEvent.TotalPages.Value);
                }

                await FinalizeTrackedJobAsync(
                    candidate,
                    eventTimeUtc: logEvent.TimeCreatedUtc,
                    nowUtc: now,
                    source: EventSource.AdminEventLog,
                    sourceEventKey: sourceKey,
                    eventTypeOverride: PrintEventType.Failed,
                    extraNotes: "由打印服务管理日志补录/校验失败",
                    errorCode: $"EVENT={logEvent.EventId};{logEvent.ErrorCode}",
                    errorDescription: DescribeFailure(logEvent),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return;
            }

            await InsertEventAsync(new PrintEventRecord
            {
                JobDbId = candidate.Id,
                JobKey = candidate.JobKey,
                PrinterName = candidate.PrinterName,
                JobId = candidate.JobId,
                DocumentName = candidate.DocumentName,
                EventType = PrintEventType.Failed,
                EventTimeUtc = logEvent.TimeCreatedUtc,
                ErrorCode = $"EVENT={logEvent.EventId};{logEvent.ErrorCode}",
                ErrorDescription = DescribeFailure(logEvent),
                Notes = "任务已有其他终态，补充记录失败事件。",
                Pages = logEvent.PagesPrinted,
                Source = EventSource.AdminEventLog,
                SourceEventKey = sourceKey,
                RecordedAtUtc = now,
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        await CreateFallbackJobFromEventAsync(
            logEvent,
            EventLogOutcome.Failed,
            PrintEventType.Failed,
            now,
            "打印队列轮询未捕获该任务，由管理日志补录失败",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyFailureEvidenceToActiveAsync(
        PrintJobRecord active,
        PrintLogEvent logEvent,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var failureDescription = DescribeFailure(logEvent);
        active.EventLogOutcome = EventLogOutcome.Failed;
        active.EventLogPages = logEvent.PagesPrinted;
        active.EventLogEventTimeUtc = logEvent.TimeCreatedUtc;
        active.EventLogRecordId = logEvent.RecordId;
        active.ErrorMessage = failureDescription;
        if (logEvent.PagesPrinted is > 0)
        {
            active.PagesPrinted = Math.Max(active.PagesPrinted, logEvent.PagesPrinted.Value);
            active.PagesPrintedPeak = Math.Max(active.PagesPrintedPeak, logEvent.PagesPrinted.Value);
        }

        if (logEvent.TotalPages is > 0)
        {
            active.TotalPages = Math.Max(active.TotalPages, logEvent.TotalPages.Value);
        }

        if (active.Status != JobLifecycleState.Error)
        {
            var transition = JobStateMachine.EvaluateTransition(active.Status, JobLifecycleState.Error);
            ApplyStateTransition(active, JobLifecycleState.Error, transition, failureDescription);
        }

        PageCountResolver.ApplyAutomatic(active, PageCountResolver.ResolveProvisional(active));
        active.LastUpdatedUtc = now;
        await _jobs.UpdateAsync(active, cancellationToken).ConfigureAwait(false);

        await InsertEventAsync(new PrintEventRecord
        {
            JobDbId = active.Id,
            JobKey = active.JobKey,
            PrinterName = active.PrinterName,
            JobId = active.JobId,
            DocumentName = active.DocumentName,
            EventType = PrintEventType.Error,
            EventTimeUtc = logEvent.TimeCreatedUtc,
            ErrorCode = $"EVENT={logEvent.EventId};{logEvent.ErrorCode}",
            ErrorDescription = failureDescription,
            Pages = active.PagesPrintedPeak,
            Notes = "管理日志报告打印失败；若任务随后完成，完成证据优先。",
            Source = EventSource.AdminEventLog,
            SourceEventKey = MakeEventSourceKey(logEvent),
            RecordedAtUtc = now,
        }, cancellationToken).ConfigureAwait(false);

        if (_settings.NotificationsEnabled)
        {
            await SafeNotifyAsync(new NotificationMessage
            {
                Title = "任务打印失败",
                Message = $"文档「{DocumentForDisplay(active)}」在打印机「{active.PrinterName}」：{failureDescription}",
                Severity = NotificationSeverity.Error,
                EventType = PrintEventType.Error,
                PrinterName = active.PrinterName,
                DocumentName = active.DocumentName,
                JobDbId = active.Id,
                TimestampUtc = now,
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string DescribeFailure(PrintLogEvent logEvent)
    {
        var description = logEvent.ErrorDescription.Trim();
        var code = logEvent.ErrorCode.Trim();
        if (description.Length > 0 && code.Length > 0)
        {
            return $"打印服务报告失败：{description}（错误代码 {code}，事件 {logEvent.EventId}）";
        }

        if (description.Length > 0)
        {
            return $"打印服务报告失败：{description}（事件 {logEvent.EventId}）";
        }

        if (code.Length > 0)
        {
            return $"打印服务报告失败（错误代码 {code}，事件 {logEvent.EventId}）";
        }

        return $"打印服务报告打印失败（事件 {logEvent.EventId}）。";
    }

    private PrintEventRecord BuildEventLogJobEvent(
        PrintJobRecord job,
        PrintLogEvent logEvent,
        PrintEventType eventType,
        DateTime now,
        string sourceKey,
        string notes,
        string errorDescription,
        string errorCode)
    {
        return new PrintEventRecord
        {
            JobDbId = job.Id,
            JobKey = job.JobKey,
            PrinterName = job.PrinterName,
            JobId = job.JobId,
            DocumentName = job.DocumentName,
            EventType = eventType,
            EventTimeUtc = logEvent.TimeCreatedUtc,
            ErrorCode = errorCode,
            ErrorDescription = errorDescription,
            Pages = job.PagesPrintedPeak,
            Notes = notes,
            Source = EventSourceFor(logEvent),
            SourceEventKey = sourceKey,
            RecordedAtUtc = now,
        };
    }

    private async Task CreateFallbackJobFromEventAsync(
        PrintLogEvent logEvent,
        EventLogOutcome outcome,
        PrintEventType eventType,
        DateTime now,
        string extraNotes,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(logEvent.PrinterName))
        {
            return;
        }

        var jobId = logEvent.JobId.GetValueOrDefault();
        var source = EventSourceFor(logEvent);
        var recordSource = source == EventSource.AdminEventLog
            ? JobRecordSource.AdminEventLog
            : JobRecordSource.EventLog;
        var submittedAt = jobId > 0 ? logEvent.TimeCreatedUtc : (DateTime?)null;
        var jobKey = jobId > 0
            ? JobIdentity.BuildKey(logEvent.PrinterName, jobId, submittedAt)
            : JobIdentity.BuildEventOnlyKey(logEvent.LogName, logEvent.RecordId, logEvent.Role);
        var errorMessage = outcome == EventLogOutcome.Failed
            ? DescribeFailure(logEvent)
            : outcome == EventLogOutcome.Cancelled
                ? "事件日志记录任务被删除/取消，已打印页数需确认。"
                : string.Empty;

        var record = new PrintJobRecord
        {
            JobKey = jobKey,
            PrinterName = logEvent.PrinterName,
            JobId = jobId,
            DocumentName = logEvent.DocumentName ?? string.Empty,
            UserName = logEvent.UserName ?? string.Empty,
            MachineName = logEvent.MachineName ?? string.Empty,
            SubmittedAtUtc = submittedAt,
            FirstSeenUtc = logEvent.TimeCreatedUtc,
            LastUpdatedUtc = now,
            TotalPages = Math.Max(0, logEvent.TotalPages ?? 0),
            PagesPrinted = Math.Max(0, logEvent.PagesPrinted ?? 0),
            PagesPrintedPeak = Math.Max(0, logEvent.PagesPrinted ?? 0),
            Copies = Math.Max(1, logEvent.Copies ?? 1),
            Status = JobLifecycleState.Discovered,
            IsTerminal = false,
            PortName = logEvent.PortName ?? string.Empty,
            JobSizeBytes = logEvent.SizeBytes ?? 0,
            Source = recordSource,
            EventLogOutcome = outcome,
            EventLogPages = logEvent.PagesPrinted,
            EventLogEventTimeUtc = logEvent.TimeCreatedUtc,
            EventLogRecordId = logEvent.RecordId,
            ErrorMessage = errorMessage,
        };

        var templateResolution = await ResolveTemplateDetailedAsync(
                record,
                logEvent.TimeCreatedUtc,
                0,
                cancellationToken)
            .ConfigureAwait(false);
        ApplyTemplateResolution(
            record,
            logEvent.TotalPages ?? 0,
            logEvent.PagesPrinted ?? 0,
            templateResolution);
        ApplyCategoryClassification(record);
        await ApplyReprintDetectionAsync(record, now, cancellationToken).ConfigureAwait(false);

        var finalization = JobFinalizationResolver.Resolve(record);
        ApplyFinalization(record, finalization, logEvent.TimeCreatedUtc, now, isTerminal: true);
        record.Source = recordSource;

        await _jobs.InsertAsync(record, cancellationToken).ConfigureAwait(false);
        await InsertEventAsync(new PrintEventRecord
        {
            JobDbId = record.Id,
            JobKey = record.JobKey,
            PrinterName = record.PrinterName,
            JobId = jobId,
            DocumentName = record.DocumentName,
            EventType = eventType,
            EventTimeUtc = logEvent.TimeCreatedUtc,
            ErrorCode = string.IsNullOrWhiteSpace(logEvent.ErrorCode)
                ? $"EVENT={logEvent.EventId}"
                : $"EVENT={logEvent.EventId};{logEvent.ErrorCode}",
            ErrorDescription = outcome == EventLogOutcome.Completed
                ? DescribeCompletedEvent(logEvent)
                : outcome == EventLogOutcome.Failed
                    ? DescribeFailure(logEvent)
                    : "事件日志：文档已从打印队列删除（视为取消）。",
            Pages = record.PagesPrintedPeak > 0 ? record.PagesPrintedPeak : logEvent.PagesPrinted,
            Notes = JoinNotes(finalization.EventNotes, extraNotes),
            Source = source,
            SourceEventKey = MakeEventSourceKey(logEvent),
            RecordedAtUtc = now,
        }, cancellationToken).ConfigureAwait(false);

        if (record.IsReprint)
        {
            await InsertEventAsync(BuildReprintEvent(record, logEvent.TimeCreatedUtc, source,
                    MakeEventSourceKey(logEvent) + "|reprint"), cancellationToken).ConfigureAwait(false);
            await NotifyReprintAsync(record, cancellationToken).ConfigureAwait(false);
        }

        await NotifyFinalizationAsync(record, finalization, cancellationToken).ConfigureAwait(false);
    }
}
