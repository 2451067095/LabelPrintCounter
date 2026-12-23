using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Engine;

/// <summary>
/// 多工作表批次处理（v1.8.13）：
/// - Excel 同时选中 K 个工作表并设置 C 份时，会拆成 C 个物理任务（每个任务 copies=1、K 页）；
/// - WPS 同时选中 K 个工作表并设置 C 份时，可能合成 1 个物理任务（copies=C、每份 K 页、共 C×K 页）；
/// - 也可能两边都按工作表分别提交任务（此时每个任务只有 1 页，不能用本逻辑）。
/// 本类在物理任务终态且批次空闲后：
/// - 把“一份包含多个选中表”的任务拆成 K 行（每表一行），数量 = C × 该表页数；
/// - Excel 的多份拆任务按批次合并：C 个物理任务 → K 行，每行数量 = C × 该表页数；多余物理行删除；
/// - 每个拆分行保留标签名、分类、结束时间、数量来源/估算标记，并补一条完成事件用于任务事件查看。
/// 仅当能从选中工作表页数或“每份页数=表数（每个表 1 页）”可靠推导时才拆分，否则保持原物理记录，避免误拆。
/// 批次元数据仅保留在内存中；应用在批次完成前退出时按原物理记录保留（不丢数据）。
/// </summary>
public sealed partial class PrintMonitorService
{
    internal const string MultiSheetSplitNoteMarker = "多工作表批次";
    private static readonly TimeSpan MultiSheetBatchGap = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan MultiSheetBatchIdle = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan MultiSheetCombinedMinIdle = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MultiSheetSplitRetryTimeout = TimeSpan.FromSeconds(90);
    private const double MultiSheetMaxEventWaitSeconds = 6;

    private readonly Dictionary<long, MultiSheetJobMeta> _multiSheetMetas = new();
    private readonly Dictionary<string, MultiSheetBatchState> _multiSheetBatches = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MultiSheetMergedJobAlias> _multiSheetMergedAliases = new();

    private sealed class MultiSheetJobMeta
    {
        public IReadOnlyList<JobSheetInfo> Sheets { get; init; } = Array.Empty<JobSheetInfo>();
        public string BatchKey { get; init; } = string.Empty;
    }

    private sealed class MultiSheetBatchState
    {
        public string Key { get; init; } = string.Empty;
        public List<long> JobIds { get; } = new();
        public IReadOnlyList<JobSheetInfo> Sheets { get; init; } = Array.Empty<JobSheetInfo>();
        public int[] SheetPages { get; init; } = Array.Empty<int>();
        public bool Combined { get; init; }
        public DateTime LastEndedUtc { get; set; }
        public DateTime LastActivityUtc { get; set; }
    }

    private sealed class MultiSheetMergedJobAlias
    {
        public string PrinterNorm { get; init; } = string.Empty;
        public int JobId { get; init; }
        public DateTime FirstSeenUtc { get; init; }
        public DateTime DisappearedAtUtc { get; init; }
        public long MasterJobId { get; init; }
        public DateTime RecordedAtUtc { get; init; }
    }

    /// <summary>新物理任务出现时清除同打印机+JobId 的旧合并别名，避免 JobId 回绕时把新任务日志误认成旧批次。</summary>
    private void ClearMergedAliasesForJob(string printerName, int jobId)
    {
        if (_multiSheetMergedAliases.Count == 0)
        {
            return;
        }

        var printerNorm = JobIdentity.NormalizePrinter(printerName);
        _multiSheetMergedAliases.RemoveAll(alias =>
            alias.JobId == jobId && string.Equals(alias.PrinterNorm, printerNorm, StringComparison.Ordinal));
    }

    private void RememberMergedAliases(IEnumerable<PrintJobRecord> removedJobs, PrintJobRecord master, DateTime now)
    {
        foreach (var job in removedJobs)
        {
            _multiSheetMergedAliases.Add(new MultiSheetMergedJobAlias
            {
                PrinterNorm = JobIdentity.NormalizePrinter(job.PrinterName),
                JobId = job.JobId,
                FirstSeenUtc = job.FirstSeenUtc,
                DisappearedAtUtc = job.DisappearedAtUtc ?? job.EndedAtUtc ?? now,
                MasterJobId = master.Id,
                RecordedAtUtc = now,
            });
        }

        if (_multiSheetMergedAliases.Count > 4096)
        {
            _multiSheetMergedAliases.RemoveRange(0, _multiSheetMergedAliases.Count - 2048);
        }
    }

    /// <summary>
    /// 合并 Excel 多份任务后，被删除物理任务迟到的 307/310：按生命周期找到拆分后的主记录，
    /// 只补核对事件，绝不重新生成一条重复任务。别名只在内存保留 2 分钟。
    /// </summary>
    private async Task<PrintJobRecord?> FindMergedMultiSheetAliasJobAsync(
        PrintLogEvent logEvent,
        CancellationToken cancellationToken)
    {
        if (logEvent.JobId is not > 0 || string.IsNullOrWhiteSpace(logEvent.PrinterName))
        {
            return null;
        }

        var now = _clock.UtcNow;
        var printerNorm = JobIdentity.NormalizePrinter(logEvent.PrinterName);
        var eventTime = logEvent.TimeCreatedUtc;
        _multiSheetMergedAliases.RemoveAll(alias => now - alias.RecordedAtUtc > TimeSpan.FromMinutes(2));
        var matches = _multiSheetMergedAliases
            .Where(alias =>
                alias.JobId == logEvent.JobId.Value &&
                string.Equals(alias.PrinterNorm, printerNorm, StringComparison.Ordinal) &&
                eventTime >= alias.FirstSeenUtc.AddSeconds(-2) &&
                eventTime <= alias.DisappearedAtUtc.AddSeconds(60))
            .OrderBy(alias => Math.Abs((alias.DisappearedAtUtc - eventTime).TotalSeconds))
            .ToList();
        foreach (var alias in matches)
        {
            var master = await _jobs.GetByIdAsync(alias.MasterJobId, cancellationToken).ConfigureAwait(false);
            if (master is not null && master.IsTerminal)
            {
                return master;
            }
        }

        return null;
    }

    /// <summary>在任务创建/模板识别时登记“本次打印选中的多个工作表”。</summary>
    private void CaptureMultiSheetResolution(PrintJobRecord record, JobTemplateResolution? resolution)
    {
        var selected = resolution?.SelectedSheets?
            .Where(sheet => !string.IsNullOrWhiteSpace(sheet.Name))
            .Select(sheet => new JobSheetInfo(sheet.Name.Trim(), sheet.PageCount > 0 ? sheet.PageCount : 0))
            .ToList();
        if (selected is null || selected.Count < 2)
        {
            return;
        }

        _multiSheetMetas[record.Id] = new MultiSheetJobMeta
        {
            Sheets = selected,
            BatchKey = BuildMultiSheetKey(record.PrinterName, record.DocumentName, selected),
        };
    }

    private static string BuildMultiSheetKey(string printerName, string documentName, IReadOnlyList<JobSheetInfo> sheets)
    {
        var sheetPart = string.Join("\u001f", sheets.Select(sheet =>
            $"{sheet.Name.Trim().ToLowerInvariant()}:{Math.Max(0, sheet.PageCount)}"));
        return $"{JobIdentity.NormalizePrinter(printerName)}|{JobIdentity.NormalizeDocument(documentName)}|{sheetPart}";
    }

    /// <summary>
    /// 判断一个终态物理任务是否属于“一份包含多个选中表”的批次，并算出每表页数。
    /// 兼容：copies=1（每份一个任务）与 copies=C（一个任务包含全部 C 份）。
    /// </summary>
    private static bool TryBuildMultiSheetPlan(
        PrintJobRecord job,
        MultiSheetJobMeta meta,
        out int[] sheetPages)
    {
        sheetPages = Array.Empty<int>();
        if (!job.IsTerminal || meta.Sheets.Count < 2)
        {
            return false;
        }

        var count = meta.Sheets.Count;
        var perCopyPages = 0;
        if (job.Copies > 1)
        {
            // WPS 可能只报告每份页数（total=2, copies=3），也可能把份数展开进总页数；
            // 事件日志页数/高频峰值可能比队列总页数更完整，统一取可推导的“每份页数”最大值。
            var fromTotal = job.TotalPages <= 0
                ? 0
                : (job.TotalPages % job.Copies == 0 ? job.TotalPages / job.Copies : job.TotalPages);
            var fromPeak = job.PagesPrintedPeak > 0 && job.PagesPrintedPeak % job.Copies == 0
                ? job.PagesPrintedPeak / job.Copies
                : 0;
            var fromEvent = job.EventLogPages is > 0 && job.EventLogPages.Value % job.Copies == 0
                ? job.EventLogPages.Value / job.Copies
                : 0;
            perCopyPages = Math.Max(fromTotal, Math.Max(fromPeak, fromEvent));
            if (perCopyPages < count)
            {
                return false;
            }
        }
        else
        {
            // Excel 多份拆任务时，单份总页数常被队列低报为 1（实际 2 页）；以峰值/事件页数兜底。
            perCopyPages = Math.Max(
                Math.Max(job.TotalPages, job.PagesPrintedPeak),
                Math.Max(job.PagesPrinted, job.EventLogPages ?? 0));
            if (perCopyPages < count)
            {
                return false;
            }
        }

        if (meta.Sheets.All(sheet => sheet.PageCount > 0))
        {
            var known = meta.Sheets.Select(sheet => sheet.PageCount).ToArray();
            if (known.Sum() != perCopyPages)
            {
                return false;
            }

            sheetPages = known;
            return true;
        }

        // WPS 桥接只上报表名不上报页数：仅当“每份总页数=选中表数”时按每个表 1 页处理；
        // 有表多页时无法可靠分配，保持原记录。
        if (perCopyPages != count)
        {
            return false;
        }

        sheetPages = Enumerable.Repeat(1, count).ToArray();
        return true;
    }

    /// <summary>每个监控周期末尾调用：登记终态多表任务、在批次空闲后拆分/合并。</summary>
    private async Task ProcessMultiSheetBatchesAsync(DateTime now, CancellationToken cancellationToken)
    {
        if (_multiSheetMetas.Count == 0 && _multiSheetBatches.Count == 0)
        {
            return;
        }

        foreach (var (jobId, meta) in _multiSheetMetas.ToList())
        {
            var job = await _jobs.GetByIdAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (job is null)
            {
                _multiSheetMetas.Remove(jobId);
                continue;
            }

            if (!job.IsTerminal)
            {
                continue;
            }

            var eligible = TryBuildMultiSheetPlan(job, meta, out var sheetPages);
            if (!eligible)
            {
                // Excel 的 307 事件往往比队列终态晚 1–2 秒到达；终态瞬间总页数/峰值可能还只有 1，
                // 保留候选等事件日志把页数补齐后再重试；事件日志也确认完成仍不够、或超过 2 分钟才放弃。
                var ended = job.EndedAtUtc ?? job.DisappearedAtUtc ?? job.LastUpdatedUtc;
                var eventConclusive = job.EventLogOutcome == EventLogOutcome.Completed;
                if (eventConclusive ||
                    now - ended > TimeSpan.FromMinutes(2))
                {
                    _multiSheetMetas.Remove(jobId);
                }
                continue;
            }

            _multiSheetMetas.Remove(jobId);
            if (job.Copies > 1)
            {
                var combinedKey = $"combined|{job.Id}";
                var combined = new MultiSheetBatchState
                {
                    Key = combinedKey,
                    Combined = true,
                    Sheets = meta.Sheets,
                    SheetPages = sheetPages,
                    LastEndedUtc = job.EndedAtUtc ?? now,
                    LastActivityUtc = now,
                };
                combined.JobIds.Add(job.Id);
                _multiSheetBatches[combinedKey] = combined;
                continue;
            }

            var key = meta.BatchKey;
            if (_multiSheetBatches.TryGetValue(key, out var existing) &&
                existing.JobIds.Count > 0 &&
                job.FirstSeenUtc > existing.LastEndedUtc.Add(MultiSheetBatchGap))
            {
                await FlushOrDropMultiSheetBatchAsync(existing, now, cancellationToken).ConfigureAwait(false);
                _multiSheetBatches.Remove(key);
                existing = null;
            }

            if (existing is null)
            {
                existing = new MultiSheetBatchState
                {
                    Key = key,
                    Combined = false,
                    Sheets = meta.Sheets,
                    SheetPages = sheetPages,
                    LastEndedUtc = job.EndedAtUtc ?? now,
                    LastActivityUtc = now,
                };
                _multiSheetBatches[key] = existing;
            }

            if (!existing.JobIds.Contains(job.Id))
            {
                existing.JobIds.Add(job.Id);
            }

            if (job.EndedAtUtc.HasValue && job.EndedAtUtc.Value > existing.LastEndedUtc)
            {
                existing.LastEndedUtc = job.EndedAtUtc.Value;
            }

            existing.LastActivityUtc = now;
        }

        if (_multiSheetBatches.Count == 0)
        {
            return;
        }

        foreach (var state in _multiSheetBatches.Values.ToList())
        {
            var idleSeconds = state.Combined
                ? MultiSheetCombinedMinIdle.TotalSeconds +
                  (_settings.EventLogEnabled
                      ? Math.Min(_settings.EventLogPollIntervalMs / 1000.0, MultiSheetMaxEventWaitSeconds)
                      : 0)
                : MultiSheetBatchIdle.TotalSeconds;
            if ((now - state.LastActivityUtc).TotalSeconds < idleSeconds)
            {
                continue;
            }

            var handled = await FlushOrDropMultiSheetBatchAsync(state, now, cancellationToken).ConfigureAwait(false);
            if (handled || now - state.LastActivityUtc >= MultiSheetSplitRetryTimeout)
            {
                _multiSheetBatches.Remove(state.Key);
            }
        }
    }

    private async Task<bool> FlushOrDropMultiSheetBatchAsync(
        MultiSheetBatchState state,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var jobs = new List<PrintJobRecord>();
        foreach (var id in state.JobIds)
        {
            var job = await _jobs.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            if (job is not null)
            {
                jobs.Add(job);
            }
        }

        if (jobs.Count == 0 || jobs.Any(job => !job.IsTerminal))
        {
            return false;
        }

        if (jobs.Any(job => job.Status is not (JobLifecycleState.Completed or JobLifecycleState.CompletedAfterRecovery)))
        {
            // 队列已终态但 307 尚未到/仍待确认：再等一个周期；Process 会在重试超时后放弃。
            return false;
        }

        var ordered = jobs.OrderBy(job => job.FirstSeenUtc).ThenBy(job => job.Id).ToList();
        var sheetCount = state.Sheets.Count;
        var sheetPages = state.SheetPages;
        if (sheetCount < 2 || sheetPages.Length != sheetCount)
        {
            return true;
        }

        var perCopyPages = sheetPages.Sum();
        var copies = state.Combined ? ordered[0].Copies : ordered.Count;
        if (copies <= 0)
        {
            return true;
        }

        if (state.Combined)
        {
            if (ordered.Count != 1)
            {
                return true;
            }

            var combinedJob = ordered[0];
            var totalMatches = combinedJob.TotalPages == perCopyPages ||
                               combinedJob.TotalPages == copies * perCopyPages;
            var peakMatches = combinedJob.PagesPrintedPeak >= copies * perCopyPages;
            if (!totalMatches && !peakMatches)
            {
                return false;
            }
        }
        else if (ordered.Any(job => job.Copies > 1 || job.TotalPages != perCopyPages))
        {
            var anyShort = ordered.Any(job => job.Copies > 1);
            if (anyShort)
            {
                return true;
            }

            // 队列总页数仍被低报（实际 2 页显示 1 页）时，用峰值核对；峰值也不够则等下一轮。
            if (ordered.Any(job => job.PagesPrintedPeak < perCopyPages))
            {
                return false;
            }
        }

        var master = ordered[0];
        var masterKey = master.JobKey;
        var firstSeen = ordered.Min(job => job.FirstSeenUtc);
        var submittedAt = master.SubmittedAtUtc;
        var endedAt = ordered.Max(job => job.EndedAtUtc ?? job.DisappearedAtUtc ?? job.LastUpdatedUtc);
        var disappearedAt = ordered.Max(job => job.DisappearedAtUtc ?? job.EndedAtUtc ?? job.LastUpdatedUtc);
        var anyEventCompleted = ordered.Any(job => job.EventLogOutcome == EventLogOutcome.Completed);
        var eventTime = ordered
            .Select(job => job.EventLogEventTimeUtc)
            .Where(time => time.HasValue)
            .Select(time => time!.Value)
            .DefaultIfEmpty(endedAt)
            .Max();
        var masterEventRecordId = master.EventLogRecordId;
        var originalNotes = master.Notes;
        var baseClone = CloneJobForMultiSheet(master);
        var batchJobIds = ordered.Select(job => job.Id).ToHashSet();

        // 名称来源=始终用文件名：不再按表拆行，而是把整个多表批次合并为一条（文件名 + 总数量）。
        if (_settings.LabelNameSource == LabelNameSource.FileNameFirst &&
            IsMeaningfulFileName(master.DocumentName))
        {
            var fileName = GetFileNameLabel(master.DocumentName);
            var totalQuantity = copies * perCopyPages;
            master.TemplateName = fileName;
            master.TemplateExpectedPages = perCopyPages;
            master.TotalPages = perCopyPages;
            master.PagesPrinted = perCopyPages;
            master.PagesPrintedPeak = perCopyPages;
            master.Copies = copies;
            master.RegisteredQuantity = totalQuantity;
            master.QuantitySource = copies > 1
                ? (anyEventCompleted ? QuantitySource.EventLogPages : QuantitySource.ActualPagesPrinted)
                : QuantitySource.ActualPagesPrinted;
            master.QuantityConfidence = copies > 1
                ? QuantityConfidence.Estimated
                : QuantityConfidence.Confirmed;
            master.NeedsReview = copies > 1;
            master.Status = master.Status == JobLifecycleState.CompletedAfterRecovery
                ? JobLifecycleState.CompletedAfterRecovery
                : JobLifecycleState.Completed;
            master.IsTerminal = true;
            master.EventLogOutcome = anyEventCompleted ? EventLogOutcome.Completed : master.EventLogOutcome;
            master.EventLogPages = perCopyPages;
            master.EventLogEventTimeUtc = eventTime;
            master.EventLogRecordId = masterEventRecordId;
            master.ErrorMessage = string.Empty;
            master.IsReprint = false;
            master.ReprintOfJobId = null;
            master.HadInterruption = false;
            master.Recovered = false;
            master.DeletingSeen = false;
            master.FirstSeenUtc = firstSeen;
            master.SubmittedAtUtc = submittedAt;
            master.EndedAtUtc = endedAt;
            master.DisappearedAtUtc = disappearedAt;
            master.LastUpdatedUtc = now;
            master.Notes = BuildMultiSheetFileNameNotes(originalNotes, sheetCount, copies, perCopyPages, totalQuantity);
            var fileNameClassification = _classifier.Classify(fileName, _rules, DisplayText.DefaultCategory);
            master.Category = fileNameClassification.Category;
            master.CategorySource = fileNameClassification.MatchedRule ? CategorySource.Auto : CategorySource.Default;
            await ApplyMultiSheetReprintAsync(master, batchJobIds, now, cancellationToken).ConfigureAwait(false);
            await _jobs.UpdateAsync(master, cancellationToken).ConfigureAwait(false);
            await RemoveMergedMultiSheetJobsAsync(ordered.Skip(1), master, now, cancellationToken).ConfigureAwait(false);
            _multiSheetMetas.Remove(master.Id);
            return true;
        }

        for (var index = 0; index < sheetCount; index++)
        {
            var sheet = state.Sheets[index];
            var pages = Math.Max(1, sheetPages[index]);
            var quantity = copies * pages;
            var isMaster = index == 0;
            var row = isMaster ? master : baseClone;
            if (!isMaster)
            {
                row.Id = 0;
                row.JobKey = $"{masterKey}|ms{index}";
            }

            row.PrinterName = master.PrinterName;
            row.JobId = master.JobId;
            row.DocumentName = master.DocumentName;
            row.UserName = master.UserName;
            row.MachineName = master.MachineName;
            row.TemplateName = sheet.Name.Trim();
            row.TemplateExpectedPages = pages;
            row.TotalPages = pages;
            row.PagesPrinted = pages;
            row.PagesPrintedPeak = pages;
            row.Copies = copies;
            row.RegisteredQuantity = quantity;
            row.QuantitySource = copies > 1
                ? (anyEventCompleted ? QuantitySource.EventLogPages : QuantitySource.ActualPagesPrinted)
                : QuantitySource.ActualPagesPrinted;
            row.QuantityConfidence = copies > 1
                ? QuantityConfidence.Estimated
                : QuantityConfidence.Confirmed;
            row.NeedsReview = copies > 1;
            row.Status = master.Status;
            row.IsTerminal = true;
            row.EventLogOutcome = anyEventCompleted ? EventLogOutcome.Completed : master.EventLogOutcome;
            row.EventLogPages = pages;
            row.EventLogEventTimeUtc = eventTime;
            row.EventLogRecordId = isMaster ? masterEventRecordId : null;
            row.ErrorMessage = string.Empty;
            row.IsReprint = false;
            row.ReprintOfJobId = null;
            row.HadInterruption = false;
            row.Recovered = false;
            row.DeletingSeen = false;
            row.FirstSeenUtc = firstSeen;
            row.SubmittedAtUtc = submittedAt;
            row.EndedAtUtc = endedAt;
            row.DisappearedAtUtc = disappearedAt;
            row.LastUpdatedUtc = now;
            row.Notes = BuildMultiSheetNotes(originalNotes, sheetCount, copies, pages, quantity);
            var classification = _classifier.Classify(sheet.Name, _rules, DisplayText.DefaultCategory);
            row.Category = classification.Category;
            row.CategorySource = classification.MatchedRule ? CategorySource.Auto : CategorySource.Default;
            await ApplyMultiSheetReprintAsync(row, batchJobIds, now, cancellationToken).ConfigureAwait(false);

            if (isMaster)
            {
                await _jobs.UpdateAsync(row, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _jobs.InsertAsync(row, cancellationToken).ConfigureAwait(false);
                await _events.InsertAsync(new PrintEventRecord
                {
                    JobDbId = row.Id,
                    JobKey = row.JobKey,
                    PrinterName = row.PrinterName,
                    JobId = row.JobId,
                    DocumentName = row.DocumentName,
                    EventType = PrintEventType.Completed,
                    EventTimeUtc = endedAt,
                    Pages = pages,
                    Notes = BuildMultiSheetNotes(string.Empty, sheetCount, copies, pages, quantity),
                    Source = EventSource.Spooler,
                    RecordedAtUtc = now,
                }, cancellationToken).ConfigureAwait(false);
                if (row.IsReprint)
                {
                    await InsertEventAsync(BuildReprintEvent(row, now, EventSource.Spooler, null), cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        await RemoveMergedMultiSheetJobsAsync(ordered.Skip(1), master, now, cancellationToken).ConfigureAwait(false);

        _multiSheetMetas.Remove(master.Id);
        return true;
    }

    private async Task RemoveMergedMultiSheetJobsAsync(
        IEnumerable<PrintJobRecord> removedJobs,
        PrintJobRecord master,
        DateTime now,
        CancellationToken cancellationToken)
    {
        foreach (var removed in removedJobs)
        {
            RememberMergedAliases(new[] { removed }, master, now);
            _multiSheetMetas.Remove(removed.Id);
            _active.Remove(removed.Id);
            _lastActivePersistUtc.Remove(removed.Id);
            _lastTemplateAttemptUtc.Remove(removed.Id);
            _missingSince.Remove(removed.Id);
            _absentAtDiscovery.Remove(removed.Id);
            await _jobs.DeleteAsync(removed.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 多工作表批次拆行后，按每个标签模板重新识别补打：仅在之前的异常终态任务中找到同模板原任务时标记。
    /// </summary>
    private async Task ApplyMultiSheetReprintAsync(
        PrintJobRecord row,
        IReadOnlyCollection<long> batchJobIds,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(row.DocumentName) && string.IsNullOrWhiteSpace(row.TemplateName))
        {
            return;
        }

        var since = now.AddHours(-_settings.ReprintLookbackHours);
        var candidates = await _jobs.FindReprintCandidatesAsync(
                row.PrinterName, row.DocumentName, row.TemplateName, since, cancellationToken)
            .ConfigureAwait(false);
        var original = candidates
            .Where(candidate =>
                !batchJobIds.Contains(candidate.Id) &&
                candidate.JobId != row.JobId &&
                JobIdentity.PrinterEquals(candidate.PrinterName, row.PrinterName) &&
                ReprintTemplateCompatible(candidate, row) &&
                candidate.Status is JobLifecycleState.Cancelled or JobLifecycleState.Failed or
                    JobLifecycleState.NotPrinted or JobLifecycleState.PartiallyPrinted or
                    JobLifecycleState.PendingConfirmation)
            .OrderByDescending(candidate => candidate.EndedAtUtc ?? candidate.LastUpdatedUtc)
            .FirstOrDefault();
        if (original is not null)
        {
            row.IsReprint = true;
            row.ReprintOfJobId = original.Id;
        }
    }

    private static PrintJobRecord CloneJobForMultiSheet(PrintJobRecord source)
    {
        return new PrintJobRecord
        {
            Id = source.Id,
            JobKey = source.JobKey,
            PrinterName = source.PrinterName,
            JobId = source.JobId,
            DocumentName = source.DocumentName,
            TemplateName = source.TemplateName,
            UserName = source.UserName,
            MachineName = source.MachineName,
            SubmittedAtUtc = source.SubmittedAtUtc,
            FirstSeenUtc = source.FirstSeenUtc,
            LastUpdatedUtc = source.LastUpdatedUtc,
            DisappearedAtUtc = source.DisappearedAtUtc,
            EndedAtUtc = source.EndedAtUtc,
            TotalPages = source.TotalPages,
            PagesPrinted = source.PagesPrinted,
            PagesPrintedPeak = source.PagesPrintedPeak,
            Copies = source.Copies,
            TemplateExpectedPages = source.TemplateExpectedPages,
            Status = source.Status,
            IsTerminal = source.IsTerminal,
            LastJobStatusFlags = source.LastJobStatusFlags,
            LastPrinterStatusFlags = source.LastPrinterStatusFlags,
            JobSizeBytes = source.JobSizeBytes,
            PortName = source.PortName,
            DriverName = source.DriverName,
            Comment = source.Comment,
            Category = source.Category,
            CategorySource = source.CategorySource,
            RegisteredQuantity = source.RegisteredQuantity,
            QuantitySource = source.QuantitySource,
            QuantityConfidence = source.QuantityConfidence,
            NeedsReview = source.NeedsReview,
            IsReprint = source.IsReprint,
            ReprintOfJobId = source.ReprintOfJobId,
            HadInterruption = source.HadInterruption,
            Recovered = source.Recovered,
            DeletingSeen = source.DeletingSeen,
            ErrorMessage = source.ErrorMessage,
            Notes = source.Notes,
            Source = source.Source,
            EventLogOutcome = source.EventLogOutcome,
            EventLogPages = source.EventLogPages,
            EventLogEventTimeUtc = source.EventLogEventTimeUtc,
            EventLogRecordId = source.EventLogRecordId,
        };
    }

    private static string BuildMultiSheetNotes(
        string? originalNotes,
        int sheetCount,
        int copies,
        int sheetPages,
        int quantity)
    {
        var batchNote = $"{MultiSheetSplitNoteMarker}自动拆分：{sheetCount} 个工作表 × {copies} 份；本表 {sheetPages} 页 × {copies} 份 = 登记 {quantity}。";
        return string.IsNullOrWhiteSpace(originalNotes) ? batchNote : batchNote + " " + originalNotes.Trim();
    }

    private static string BuildMultiSheetFileNameNotes(
        string? originalNotes,
        int sheetCount,
        int copies,
        int perCopyPages,
        int totalQuantity)
    {
        var batchNote = $"{MultiSheetSplitNoteMarker}按文件名合并：{sheetCount} 个工作表 × {copies} 份；每份 {perCopyPages} 页，共登记 {totalQuantity}。";
        return string.IsNullOrWhiteSpace(originalNotes) ? batchNote : batchNote + " " + originalNotes.Trim();
    }

    /// <summary>拆分行已按工作表重新分配数量；迟到的 307/310 只能作为核对证据，不能再按原始总页数改写数量。</summary>
    private static bool IsMultiSheetSplitRecord(PrintJobRecord record)
    {
        return record.Notes.Contains(MultiSheetSplitNoteMarker, StringComparison.Ordinal);
    }
}
