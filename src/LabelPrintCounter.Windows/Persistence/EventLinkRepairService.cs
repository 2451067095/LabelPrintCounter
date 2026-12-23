using System.Text.RegularExpressions;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Windows.Persistence;

public sealed class EventLinkRepairReport
{
    public bool AlreadyDone { get; init; }
    public int ScannedEvents { get; init; }
    public int MovedEvents { get; init; }
    public int RestoredJobs { get; init; }
    public int RepairedTargetJobs { get; init; }
    public IReadOnlyList<string> Samples { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 修复历史“事件归属错位”：未开启文档名策略时，307/310 的文档名是“打印文档”，
/// 当当前队列任务已先消失成待确认、事件日志稍后才被读取时，旧版按“文档名兼容 + 24 小时”把事件
/// 挂到了几天前同 JobId 的旧任务上（JobId 在高负荷下会快速回绕）。结果是当前任务留下待确认/数量 1，
/// 旧任务被反复改写、份数和数量被抬高。
///
/// 本服务在新版本首次启动时运行一次：
/// 1) 只移动“事件时间晚于当前任务原始消失时间 + 2 分钟”的事件；原始生命周期内的事件不动（含补录任务）；
/// 2) 目标必须是同打印机+JobId、事件时间落在其 [首次发现, 原始消失+2分钟] 内、且原始消失时间距事件 ≤120 秒的任务；
/// 3) 旧任务按原始生命周期内的事件恢复结局/份数/页数（份数从创建事件备注“份数 N”解析）；
/// 4) 目标任务补上完成/删除证据并重新计算状态/数量。
/// 幂等：再次运行不会重复移动；由设置标记控制仅执行一次。
/// </summary>
public sealed class EventLinkRepairService
{
    public const string MarkerKey = "maintenance.event-link-repair.v1";
    private static readonly TimeSpan LifecycleGrace = TimeSpan.FromMinutes(2);
    private const double TargetEndToleranceSeconds = 120;
    private const int MaxSamples = 12;
    private static readonly Regex CopiesRegex = new(@"份数\s*[=：:]?\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex PagesRegex = new(@"页数\s*(\d+)", RegexOptions.Compiled);

    private readonly SqlitePrintJobRepository _jobs;
    private readonly SqlitePrintEventRepository _events;
    private readonly SqliteSettingsRepository _settings;

    public EventLinkRepairService(
        SqlitePrintJobRepository jobs,
        SqlitePrintEventRepository events,
        SqliteSettingsRepository settings)
    {
        _jobs = jobs;
        _events = events;
        _settings = settings;
    }

    public async Task<EventLinkRepairReport> RepairOnceAsync(CancellationToken cancellationToken = default)
    {
        var done = await _settings.GetAsync(MarkerKey, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(done))
        {
            return new EventLinkRepairReport { AlreadyDone = true };
        }

        var report = await RepairAsync(cancellationToken).ConfigureAwait(false);
        var marker = $"{DateTime.UtcNow:O}|moved={report.MovedEvents}|restored={report.RestoredJobs}|targets={report.RepairedTargetJobs}";
        await _settings.SetAsync(MarkerKey, marker, cancellationToken).ConfigureAwait(false);
        return report;
    }

    public async Task<EventLinkRepairReport> RepairAsync(CancellationToken cancellationToken = default)
    {
        var nowUtc = DateTime.UtcNow;
        var events = await _events.QueryAsync(new EventQuery
        {
            OnlyAnomalies = false,
            Limit = 100_000,
        }, cancellationToken).ConfigureAwait(false);

        var ordered = events
            .Where(e => e.Source == EventSource.EventLog &&
                        e.JobDbId is > 0 &&
                        e.JobId is > 0 &&
                        !string.IsNullOrWhiteSpace(e.PrinterName) &&
                        e.EventType is PrintEventType.Completed or PrintEventType.Deleted)
            .OrderBy(e => e.EventTimeUtc)
            .ThenBy(e => e.Id)
            .ToList();

        var jobCache = new Dictionary<long, PrintJobRecord?>();
        var candidateCache = new Dictionary<string, IReadOnlyList<PrintJobRecord>>(StringComparer.OrdinalIgnoreCase);
        var affectedOld = new HashSet<long>();
        var targets = new Dictionary<long, List<PrintEventRecord>>();
        var samples = new List<string>();
        var moved = 0;

        async Task<PrintJobRecord?> LoadJobAsync(long id)
        {
            if (jobCache.TryGetValue(id, out var cached))
            {
                return cached;
            }

            var loaded = await _jobs.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            jobCache[id] = loaded;
            return loaded;
        }

        foreach (var ev in ordered)
        {
            var current = await LoadJobAsync(ev.JobDbId!.Value).ConfigureAwait(false);
            if (current is null)
            {
                continue;
            }

            var originalEnd = current.DisappearedAtUtc ?? current.EndedAtUtc ?? current.FirstSeenUtc;
            if (ev.EventTimeUtc <= originalEnd.Add(LifecycleGrace))
            {
                // 事件发生在当前任务的原始生命周期内：属于正常匹配（含事件补录任务），不移动。
                continue;
            }

            var cacheKey = $"{JobIdentity.NormalizePrinter(ev.PrinterName)}|{ev.JobId!.Value}";
            if (!candidateCache.TryGetValue(cacheKey, out var candidates))
            {
                candidates = await _jobs.FindByPrinterAndJobIdAsync(ev.PrinterName, ev.JobId.Value, cancellationToken)
                    .ConfigureAwait(false);
                candidateCache[cacheKey] = candidates;
            }

            var eventTime = ev.EventTimeUtc;
            PrintJobRecord? best = null;
            var bestDist = double.MaxValue;
            foreach (var candidate in candidates)
            {
                if (candidate.Id == current.Id || !candidate.IsTerminal)
                {
                    continue;
                }

                var targetEnd = candidate.DisappearedAtUtc ?? candidate.EndedAtUtc ?? candidate.LastUpdatedUtc;
                if (eventTime < candidate.FirstSeenUtc.AddSeconds(-2) || eventTime > targetEnd.Add(LifecycleGrace))
                {
                    continue;
                }

                var dist = Math.Abs((targetEnd - eventTime).TotalSeconds);
                if (dist > TargetEndToleranceSeconds)
                {
                    continue;
                }

                if (dist < bestDist ||
                    (Math.Abs(dist - bestDist) < 0.01 &&
                     candidate.FirstSeenUtc > (best?.FirstSeenUtc ?? DateTime.MinValue)))
                {
                    best = candidate;
                    bestDist = dist;
                }
            }

            if (best is null)
            {
                continue;
            }

            var movedNotes = ev.EventType == PrintEventType.Completed
                ? $"事件归属自动修复：按打印机+JobId+时间就近关联到本任务（原挂接任务 #{current.Id}）；由打印操作日志补录/校验完成"
                : $"事件归属自动修复：按打印机+JobId+时间就近关联到本任务（原挂接任务 #{current.Id}）；由打印操作日志确认删除/取消";
            if (!await _events.ReassignJobAsync(ev.Id, best.Id, best.JobKey, best.DocumentName, movedNotes, cancellationToken)
                    .ConfigureAwait(false))
            {
                continue;
            }

            moved++;
            affectedOld.Add(current.Id);
            if (!targets.TryGetValue(best.Id, out var list))
            {
                list = new List<PrintEventRecord>();
                targets[best.Id] = list;
            }

            list.Add(ev);
            if (samples.Count < MaxSamples)
            {
                samples.Add($"事件#{ev.Id} {ev.EventType} {eventTime:HH:mm:ss} JobId={ev.JobId}：旧任务#{current.Id} → 任务#{best.Id}（{best.TemplateName}）");
            }
        }

        var restored = 0;
        foreach (var id in affectedOld)
        {
            var job = await _jobs.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            if (job is null)
            {
                continue;
            }

            if (await RestoreOriginalJobAsync(job, cancellationToken).ConfigureAwait(false))
            {
                restored++;
            }
        }

        var repairedTargets = 0;
        foreach (var (targetId, movedEvents) in targets)
        {
            var job = await _jobs.GetByIdAsync(targetId, cancellationToken).ConfigureAwait(false);
            if (job is null)
            {
                continue;
            }

            foreach (var ev in movedEvents.OrderBy(e => e.EventTimeUtc).ThenBy(e => e.Id))
            {
                ApplyMovedEvent(job, ev);
            }

            FinalizeJob(job, nowUtc);
            await _jobs.UpdateAsync(job, cancellationToken).ConfigureAwait(false);
            repairedTargets++;
        }

        return new EventLinkRepairReport
        {
            ScannedEvents = ordered.Count,
            MovedEvents = moved,
            RestoredJobs = restored,
            RepairedTargetJobs = repairedTargets,
            Samples = samples,
        };
    }

    private static void ApplyMovedEvent(PrintJobRecord job, PrintEventRecord ev)
    {
        var recordId = ParseRecordId(ev.SourceEventKey);
        if (ev.EventType == PrintEventType.Completed)
        {
            var rawPages = RawCompletedPages(ev);
            job.EventLogOutcome = EventLogOutcome.Completed;
            job.EventLogPages = rawPages ?? job.EventLogPages;
            job.EventLogEventTimeUtc = ev.EventTimeUtc;
            job.EventLogRecordId = recordId ?? job.EventLogRecordId;
            job.ErrorMessage = string.Empty;
            if (rawPages is > 0)
            {
                job.PagesPrinted = Math.Max(job.PagesPrinted, rawPages.Value);
                job.PagesPrintedPeak = Math.Max(job.PagesPrintedPeak, rawPages.Value);
            }

            if (ev.EventTimeUtc >= job.FirstSeenUtc)
            {
                job.EndedAtUtc = ev.EventTimeUtc;
            }
        }
        else if (ev.EventType == PrintEventType.Deleted && job.EventLogOutcome != EventLogOutcome.Completed)
        {
            job.EventLogOutcome = EventLogOutcome.Cancelled;
            job.EventLogPages = job.EventLogPages;
            job.EventLogEventTimeUtc = ev.EventTimeUtc;
            job.EventLogRecordId = recordId ?? job.EventLogRecordId;
            if (ev.EventTimeUtc >= job.FirstSeenUtc)
            {
                job.EndedAtUtc = ev.EventTimeUtc;
            }
        }
    }

    private static void FinalizeJob(PrintJobRecord job, DateTime nowUtc)
    {
        var final = JobFinalizationResolver.Resolve(job);
        job.Status = final.Status;
        job.IsTerminal = true;
        job.EndedAtUtc ??= job.DisappearedAtUtc ?? nowUtc;
        job.LastUpdatedUtc = nowUtc;
        if (job.QuantitySource != QuantitySource.Manual)
        {
            job.RegisteredQuantity = Math.Max(0, final.RegisteredQuantity);
            job.QuantitySource = final.QuantitySource;
            job.QuantityConfidence = final.QuantityConfidence;
            job.NeedsReview = final.NeedsReview;
        }
        else
        {
            job.NeedsReview = false;
        }

        if (!string.IsNullOrWhiteSpace(final.ErrorMessage))
        {
            job.ErrorMessage = final.ErrorMessage;
        }
    }

    private async Task<bool> RestoreOriginalJobAsync(PrintJobRecord job, CancellationToken cancellationToken)
    {
        var originalEnd = job.DisappearedAtUtc ?? job.EndedAtUtc ?? job.FirstSeenUtc;
        if (originalEnd < job.FirstSeenUtc)
        {
            originalEnd = job.FirstSeenUtc;
        }

        var events = (await _events.GetByJobAsync(job.Id, cancellationToken).ConfigureAwait(false))
            .OrderBy(e => e.EventTimeUtc)
            .ThenBy(e => e.Id)
            .ToList();
        var window = events
            .Where(e => e.EventTimeUtc >= job.FirstSeenUtc.AddSeconds(-2) && e.EventTimeUtc <= originalEnd.Add(LifecycleGrace))
            .ToList();
        var eventTerminal = window.FirstOrDefault(e =>
            e.Source == EventSource.EventLog &&
            e.EventType is PrintEventType.Completed or PrintEventType.Deleted or PrintEventType.Failed);
        var spoolerTerminal = window.FirstOrDefault(e =>
            e.Source == EventSource.Spooler &&
            e.EventType is PrintEventType.Completed or PrintEventType.PendingConfirmation or PrintEventType.Cancelled
                or PrintEventType.Failed or PrintEventType.PartiallyPrinted or PrintEventType.NotPrinted);
        if (eventTerminal is null && spoolerTerminal is null)
        {
            return false;
        }

        // 创建时的份数：Spooler Created 备注“份数=N”；事件补录任务在最早事件备注“份数 N”。
        var creationCopies = ParseCopies(events.FirstOrDefault()?.Notes) ?? 1;
        job.Copies = Math.Max(1, creationCopies);
        job.PagesPrinted = 0;
        job.PagesPrintedPeak = 0;
        job.EventLogOutcome = EventLogOutcome.None;
        job.EventLogPages = null;
        job.EventLogEventTimeUtc = null;
        job.EventLogRecordId = null;
        job.ErrorMessage = string.Empty;
        job.Status = JobLifecycleState.PendingConfirmation;
        job.IsTerminal = true;
        job.EndedAtUtc = originalEnd;
        job.LastUpdatedUtc = originalEnd;

        if (eventTerminal is not null)
        {
            job.EventLogOutcome = eventTerminal.EventType switch
            {
                PrintEventType.Completed => EventLogOutcome.Completed,
                PrintEventType.Deleted => EventLogOutcome.Cancelled,
                PrintEventType.Failed => EventLogOutcome.Failed,
                _ => EventLogOutcome.None,
            };
            var terminalPages = eventTerminal.EventType == PrintEventType.Completed
                ? RawCompletedPages(eventTerminal) ?? 0
                : eventTerminal.EventType == PrintEventType.Deleted
                    ? 0
                    : Math.Max(0, eventTerminal.Pages ?? 0);
            job.EventLogPages = eventTerminal.EventType == PrintEventType.Completed ? terminalPages : null;
            job.EventLogEventTimeUtc = eventTerminal.EventTimeUtc;
            job.EventLogRecordId = ParseRecordId(eventTerminal.SourceEventKey);
            var pages = Math.Max(0, terminalPages);
            job.PagesPrinted = pages;
            job.PagesPrintedPeak = pages;
            job.ErrorMessage = eventTerminal.EventType switch
            {
                PrintEventType.Completed => string.Empty,
                PrintEventType.Deleted => "事件日志记录任务被删除/取消，已打印页数需确认。",
                PrintEventType.Failed => string.IsNullOrWhiteSpace(eventTerminal.ErrorDescription)
                    ? "任务打印失败。"
                    : eventTerminal.ErrorDescription,
                _ => string.Empty,
            };
        }
        else if (spoolerTerminal is not null)
        {
            var pages = Math.Max(0, spoolerTerminal.Pages ?? 0);
            job.PagesPrinted = pages;
            job.PagesPrintedPeak = pages;
            job.ErrorMessage = spoolerTerminal.EventType switch
            {
                PrintEventType.Completed => string.Empty,
                PrintEventType.PendingConfirmation => "任务未出现完成或取消信号就从队列消失，页数不可靠，需人工确认。",
                PrintEventType.Cancelled => "任务被取消或从队列删除，已打印页数需确认。",
                PrintEventType.PartiallyPrinted => $"仅登记 {pages} / {job.TotalPages} 页，任务未完成即从队列消失。",
                PrintEventType.NotPrinted => "任务未打印即从队列消失。",
                PrintEventType.Failed => "任务打印失败。",
                _ => job.ErrorMessage,
            };
        }

        FinalizeJob(job, originalEnd);
        await _jobs.UpdateAsync(job, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static int? ParseCopies(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
        {
            return null;
        }

        var match = CopiesRegex.Match(notes);
        return match.Success && int.TryParse(match.Groups[1].Value, out var copies) && copies > 0
            ? copies
            : null;
    }

    /// <summary>
    /// 错挂事件在写入时把旧任务的峰值页数放进了 Pages 列，但 ErrorDescription 保留了原始 307 的“页数 N”。
    /// 修复必须以原始 307 页数为准，否则会把旧任务的 924/901 页带到当前任务。
    /// </summary>
    private static int? RawCompletedPages(PrintEventRecord ev)
    {
        if (ev.EventType != PrintEventType.Completed)
        {
            return ev.Pages;
        }

        if (!string.IsNullOrWhiteSpace(ev.ErrorDescription))
        {
            var match = PagesRegex.Match(ev.ErrorDescription);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var pages) && pages >= 0)
            {
                return pages;
            }
        }

        return ev.Pages;
    }

    private static long? ParseRecordId(string? sourceEventKey)
    {
        if (string.IsNullOrWhiteSpace(sourceEventKey))
        {
            return null;
        }

        var parts = sourceEventKey.Split('|');
        return parts.Length >= 2 && long.TryParse(parts[1], out var recordId) ? recordId : null;
    }
}
