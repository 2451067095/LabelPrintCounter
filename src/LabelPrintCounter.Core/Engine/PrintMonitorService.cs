using System.Text.Json;
using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Engine;

/// <summary>
/// 监控调度器：采集器 → 状态判定 → 品类识别 → 登记器 → 通知器。
/// 以轮询快照为主、PrintService 事件日志为兜底和校验。
/// </summary>
public sealed partial class PrintMonitorService
{
    private static readonly JsonSerializerOptions WatermarkJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private readonly IPrinterCollector _collector;
    private readonly IPrintEventLogSource _eventLog;
    private readonly IPrintJobRepository _jobs;
    private readonly IPrintEventRepository _events;
    private readonly IPrinterRepository _printers;
    private readonly ICategoryRuleRepository _ruleRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ICategoryClassifier _classifier;
    private readonly ILabelTemplateResolver? _templateResolver;
    private readonly INotifier _notifier;
    private readonly IClock _clock;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _healthLock = new();
    private readonly Dictionary<long, PrintJobRecord> _active = new();
    private readonly List<(string PrinterKey, string DocumentKey, DateTime AtUtc)> _recentTemplateBatchJobs = new();
    private readonly Dictionary<string, PrinterRuntimeState> _printerStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EventLogWatermark> _watermarks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<long> _observedThisCycle = new();
    private readonly HashSet<string> _reachablePrintersThisCycle = new(StringComparer.Ordinal);
    private readonly Dictionary<long, DateTime> _lastActivePersistUtc = new();
    private readonly Dictionary<long, DateTime> _lastTemplateAttemptUtc = new();
    private readonly Dictionary<string, PrinterPersistState> _printerPersistStates = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _clearRuntimeCachesRequested;

    // 高负荷场景（每天 5 万张）下避免每 80ms 轮询都写库：
    // - 活动任务：状态/模板/键变化立即写；仅页数增长时最多每 1 秒写一次，终态化时必写精确值；
    // - 打印机状态：状态位变化立即写；否则最多每 15 秒写一次。
    // 采集/内存/高频峰值追踪不受影响，因此不降低计数精度，只减少 SQLite 提交与 UI 读锁争用。
    private static readonly TimeSpan ActivePersistInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PrinterPersistInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TemplateRetryInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan OrphanedPrinterRecoveryInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OrphanedJobGrace = TimeSpan.FromMinutes(5);
    private readonly HashSet<long> _absentAtDiscovery = new();
    private readonly Dictionary<long, DateTime> _missingSince = new();
    private DateTime _lastOrphanRecoveryUtc = DateTime.MinValue;
    private long _activePersistCount;
    private long _printerPersistCount;
    private long _cycleCount;

    private AppSettings _settings;
    private IReadOnlyList<CategoryRule> _rules = Array.Empty<CategoryRule>();
    private bool _initialized;
    private volatile bool _hasActiveJobs;
    private MonitorHealth _health = new();

    private List<EventLogHealth> _lastLogHealth = new();
    private string _lastEventLogError = string.Empty;
    private bool _lastQueueOk = true;
    private string _lastQueueError = string.Empty;
    private int _lastQueueErrorCode;
    private List<CollectorFailure> _lastFailures = new();
    private string _lastCycleError = string.Empty;
    private DateTime? _lastCycleAtUtc;
    private DateTime? _lastSuccessfulCycleUtc;
    private DateTime? _lastEventPollUtc;
    private DateTime? _lastEventConsumedUtc;
    private DateTime? _lastOperationalReadUtc;
    private DateTime _nextEnableAttemptUtc;
    private long _completedLogCount, _renderingLogCount, _failedLogCount;
    private int _lastCycleNewEvents;
    private int _lastMonitoredPrinterCount;

    public PrintMonitorService(
        IPrinterCollector collector,
        IPrintEventLogSource eventLog,
        IPrintJobRepository jobs,
        IPrintEventRepository events,
        IPrinterRepository printers,
        ICategoryRuleRepository ruleRepository,
        ISettingsRepository settingsRepository,
        ICategoryClassifier classifier,
        INotifier notifier,
        IClock clock,
        AppSettings settings,
        ILabelTemplateResolver? templateResolver = null)
    {
        _collector = collector;
        _eventLog = eventLog;
        _jobs = jobs;
        _events = events;
        _printers = printers;
        _ruleRepository = ruleRepository;
        _settingsRepository = settingsRepository;
        _classifier = classifier;
        _templateResolver = templateResolver;
        _notifier = notifier;
        _clock = clock;
        _settings = settings.Clone();
        _settings.Normalize();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            _rules = await _ruleRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            var activeJobs = await _jobs.GetActiveAsync(cancellationToken).ConfigureAwait(false);
            _active.Clear();
            _absentAtDiscovery.Clear();
            _missingSince.Clear();
            _lastActivePersistUtc.Clear();
            _lastTemplateAttemptUtc.Clear();
            _printerPersistStates.Clear();
            _lastOrphanRecoveryUtc = DateTime.MinValue;
            foreach (var job in activeJobs.Where(j => !j.IsTerminal))
            {
                _active[job.Id] = job;
                _lastActivePersistUtc[job.Id] = DateTime.MinValue;
            }
            _hasActiveJobs = _active.Count > 0;

            _printerStates.Clear();
            var printers = await _printers.GetAllAsync(cancellationToken).ConfigureAwait(false);
            foreach (var printer in printers)
            {
                var key = JobIdentity.NormalizePrinter(printer.PrinterName);
                _printerStates[key] = new PrinterRuntimeState { Flags = printer.StatusFlags };
            }

            await LoadWatermarksAsync(cancellationToken).ConfigureAwait(false);
            await RefreshEventLogHealthAsync(_settings, cancellationToken).ConfigureAwait(false);

            _initialized = true;
            await RecoverOrphanedPrinterJobsAsync(_clock.UtcNow, startup: true, cancellationToken).ConfigureAwait(false);
            _lastOrphanRecoveryUtc = _clock.UtcNow;
            _hasActiveJobs = _active.Count > 0;
            RebuildHealth(_settings);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var clone = settings.Clone();
            clone.Normalize();
            _settings = clone;
            _rules = await _ruleRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            _lastEventPollUtc = null;
            await RefreshEventLogHealthAsync(_settings, cancellationToken).ConfigureAwait(false);
            RebuildHealth(_settings);
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<CategoryRule> GetRulesSnapshot()
    {
        return _rules.ToList();
    }

    /// <summary>保存设置/规则后，按当前规则重新识别未人工指定品类的任务。</summary>
    public async Task<int> ReclassifyAutoCategoriesAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _rules = await _ruleRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            var jobs = await _jobs.GetJobsForAutoClassificationAsync(cancellationToken).ConfigureAwait(false);
            var changed = 0;
            foreach (var job in jobs)
            {
                if (job.CategorySource == CategorySource.Manual)
                {
                    continue;
                }

                var classificationBasis = ClassificationBasis(job);
                var classification = _classifier.Classify(classificationBasis, _rules, DisplayText.DefaultCategory);
                var newSource = classification.MatchedRule ? CategorySource.Auto : CategorySource.Default;
                if (!string.Equals(job.Category, classification.Category, StringComparison.Ordinal) ||
                    job.CategorySource != newSource)
                {
                    job.Category = classification.Category;
                    job.CategorySource = newSource;
                    await _jobs.UpdateAsync(job, cancellationToken).ConfigureAwait(false);
                    changed++;
                }

                if (_active.TryGetValue(job.Id, out var active))
                {
                    active.Category = job.Category;
                    active.CategorySource = job.CategorySource;
                }
            }

            return changed;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>执行一次完整的采集、判定、补录与登记。</summary>
    public async Task RunCycleAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _cycleCount);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_clearRuntimeCachesRequested)
            {
                _clearRuntimeCachesRequested = false;
                _lastTemplateAttemptUtc.Clear();
                if (_active.Count == 0) _recentTemplateBatchJobs.Clear();
                if (_collector is IRuntimeCacheClearable clearable) clearable.ClearRuntimeCaches();
            }
            if (!_initialized)
            {
                throw new InvalidOperationException("PrintMonitorService.InitializeAsync 尚未调用。");
            }

            var settings = _settings;
            var cycleNow = _clock.UtcNow;
            PrinterCollectionResult? collection = null;

            try
            {
                var scope = settings.MonitorAllPrinters
                    ? PrinterScope.All
                    : new PrinterScope
                    {
                        MonitorAll = false,
                        PrinterNames = settings.MonitoredPrinters.ToArray(),
                    };
                collection = await _collector.CollectAsync(scope, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _lastQueueOk = false;
                _lastQueueError = $"采集打印队列失败：{ex.Message}";
                _lastQueueErrorCode = ex.HResult;
                _lastFailures = new List<CollectorFailure>();
                _lastMonitoredPrinterCount = 0;
                _lastCycleError = _lastQueueError;
            }

            if (collection is not null)
            {
                _lastQueueOk = collection.SpoolerReachable;
                _lastQueueError = collection.SpoolerReachable
                    ? string.Empty
                    : $"[{collection.ErrorCode}] {collection.ErrorMessage}".Trim();
                _lastQueueErrorCode = collection.ErrorCode;
                _lastFailures = collection.Failures.ToList();
                _lastMonitoredPrinterCount = collection.Printers.Count;
            }

            _observedThisCycle.Clear();
            _reachablePrintersThisCycle.Clear();

            if (collection is not null && _lastQueueOk)
            {
                await ProcessSnapshotBatchAsync(collection, cycleNow, cancellationToken).ConfigureAwait(false);
            }

            // 有任务刚消失时立即补读一次事件日志，尽量在终态化之前拿到 307 完成/310 删除证据。
            var hasMissingJobs = collection is not null && _lastQueueOk &&
                                 _active.Values.Any(j =>
                                     !j.IsTerminal &&
                                     !_observedThisCycle.Contains(j.Id) &&
                                     !_missingSince.ContainsKey(j.Id) &&
                                     _reachablePrintersThisCycle.Contains(JobIdentity.NormalizePrinter(j.PrinterName)));
            var pollDue = _lastEventPollUtc is null ||
                          (cycleNow - _lastEventPollUtc.Value).TotalMilliseconds >= settings.EventLogPollIntervalMs ||
                          (settings.EventLogEnabled && hasMissingJobs);
            var newEvents = 0;
            if (pollDue)
            {
                newEvents = await PollEventLogAsync(settings, cycleNow, cancellationToken).ConfigureAwait(false);
            }

            // 事件日志先处理，再对“本次成功采集但队列中已不见”的任务做最终判定，
            // 这样刚消失的任务也能用事件日志补录/校验完成或取消。
            if (collection is not null && _lastQueueOk)
            {
                await FinalizeMissingJobsAsync(cycleNow, cancellationToken).ConfigureAwait(false);
            }

            // 多工作表批次（Excel 每份拆任务 / WPS 多表合任务）在物理任务终态且批次空闲后拆分/合并。
            await ProcessMultiSheetBatchesAsync(cycleNow, cancellationToken).ConfigureAwait(false);

            // 打印机在运行中被移除/卸载时，其活动任务不会再出现在任何队列中；每 5 分钟对照一次已安装打印机，
            // 避免“僵尸活动任务”让程序永久停留在 80ms 活跃轮询并占满“实时任务”。
            if (_active.Count > 0 &&
                (cycleNow - _lastOrphanRecoveryUtc) >= OrphanedPrinterRecoveryInterval)
            {
                _lastOrphanRecoveryUtc = cycleNow;
                await RecoverOrphanedPrinterJobsAsync(cycleNow, startup: false, cancellationToken).ConfigureAwait(false);
            }

            _lastCycleAtUtc = _clock.UtcNow;
            _lastSuccessfulCycleUtc = _lastCycleAtUtc;
            _lastCycleError = _lastQueueError;
            _lastCycleNewEvents = newEvents;
            _hasActiveJobs = _active.Count > 0;
            RebuildHealth(settings);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastCycleError = ex.Message;
            RebuildHealth(_settings);
            throw;
        }
        finally
        {
            _hasActiveJobs = _active.Count > 0;
            _gate.Release();
        }
    }

    /// <summary>当前是否有活动任务；供宿主在有活动任务时缩短轮询间隔，尽量完整捕获 WPS 多份任务的页数变化。</summary>
    public bool HasActiveJobs => _hasActiveJobs;

    /// <summary>请求在下一轮循环中清理内存缓存（模板批次窗口/模板重试计时/打印机列表缓存），不触碰活动任务与业务数据。</summary>
    public void ClearRuntimeCaches()
    {
        _clearRuntimeCachesRequested = true;
    }

    /// <summary>性能诊断计数：活动任务写库、打印机状态写库与轮询次数。</summary>
    public long ActivePersistCount => Interlocked.Read(ref _activePersistCount);
    public long PrinterPersistCount => Interlocked.Read(ref _printerPersistCount);
    public long CycleCount => Interlocked.Read(ref _cycleCount);

    public MonitorHealth GetHealthSnapshot()
    {
        lock (_healthLock)
        {
            return new MonitorHealth
            {
                IsInitialized = _health.IsInitialized,
                LastCycleAtUtc = _health.LastCycleAtUtc,
                LastSuccessfulCycleAtUtc = _health.LastSuccessfulCycleAtUtc,
                LastError = _health.LastError,
                QueueAccessOk = _health.QueueAccessOk,
                QueueError = _health.QueueError,
                EventLogReadEnabled = _health.EventLogReadEnabled,
                LastEventLogPollAtUtc = _health.LastEventLogPollAtUtc,
                LastEventConsumedAtUtc = _health.LastEventConsumedAtUtc,
                LastOperationalReadUtc = _health.LastOperationalReadUtc,
                CompletedLogCount = _health.CompletedLogCount,
                RenderingLogCount = _health.RenderingLogCount,
                FailedLogCount = _health.FailedLogCount,
                Issues = _health.Issues.ToList(),
                CollectorFailures = _health.CollectorFailures.ToList(),
                EventLogs = _health.EventLogs.ToList(),
                ActiveJobCount = _health.ActiveJobCount,
                MonitoredPrinterCount = _health.MonitoredPrinterCount,
                LastCycleNewEvents = _health.LastCycleNewEvents,
            };
        }
    }

    // ------------------------------------------------------------------
    // 快照采集与任务登记
    // ------------------------------------------------------------------

    private async Task ProcessSnapshotBatchAsync(
        PrinterCollectionResult collection,
        DateTime now,
        CancellationToken cancellationToken)
    {
        _observedThisCycle.Clear();
        _reachablePrintersThisCycle.Clear();

        foreach (var printer in collection.Printers)
        {
            var normalizedPrinter = JobIdentity.NormalizePrinter(printer.PrinterName);
            _reachablePrintersThisCycle.Add(normalizedPrinter);

            await ProcessPrinterStatusAsync(printer, now, cancellationToken).ConfigureAwait(false);
            await PersistPrinterIfNeededAsync(printer, now, cancellationToken).ConfigureAwait(false);

            foreach (var snapshotJob in printer.Jobs)
            {
                var record = await ReconcileSnapshotJobAsync(printer, snapshotJob, now, cancellationToken)
                    .ConfigureAwait(false);
                if (record is not null && !record.IsTerminal)
                {
                    _observedThisCycle.Add(record.Id);
                    _missingSince.Remove(record.Id);
                    _absentAtDiscovery.Remove(record.Id);
                }
            }
        }
    }

    private async Task PersistPrinterIfNeededAsync(
        PrinterSnapshot printer,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var key = JobIdentity.NormalizePrinter(printer.PrinterName);
        _printerPersistStates.TryGetValue(key, out var previous);
        var statusChanged = previous is null ||
                            previous.StatusFlags != printer.StatusFlags ||
                            previous.IsOffline != printer.IsOffline ||
                            previous.IsPaperOut != printer.IsPaperOut ||
                            previous.IsDefault != printer.IsDefault;
        var due = statusChanged || now - previous!.PersistedAtUtc >= PrinterPersistInterval;
        if (!due)
        {
            return;
        }

        await _printers.UpsertAsync(printer, now, now, cancellationToken).ConfigureAwait(false);
        _printerPersistStates[key] = new PrinterPersistState(
            printer.StatusFlags,
            printer.IsOffline,
            printer.IsPaperOut,
            printer.IsDefault,
            now);
        Interlocked.Increment(ref _printerPersistCount);
    }

    private async Task ProcessPrinterStatusAsync(
        PrinterSnapshot printer,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var key = JobIdentity.NormalizePrinter(printer.PrinterName);
        if (!_printerStates.TryGetValue(key, out var state))
        {
            state = new PrinterRuntimeState();
            _printerStates[key] = state;
        }

        var previousIssues = JobStateMachine.GetPrinterIssueStates(state.Flags);
        var currentIssues = JobStateMachine.GetPrinterIssueStates(printer.StatusFlags);
        var activeAffected = _active.Values.Count(j => JobIdentity.PrinterEquals(j.PrinterName, printer.PrinterName));

        foreach (var issue in currentIssues.Where(i => !previousIssues.Contains(i)))
        {
            var eventType = JobStateMachine.EventForState(issue);
            var evt = new PrintEventRecord
            {
                PrinterName = printer.PrinterName,
                EventType = eventType,
                EventTimeUtc = now,
                ErrorCode = $"PRINTER=0x{printer.StatusFlags:X8}",
                ErrorDescription = $"打印机状态：{printer.StatusSummary}",
                Notes = $"影响当前活动任务 {activeAffected} 个",
                Source = EventSource.Spooler,
                RecordedAtUtc = now,
            };
            await _events.InsertAsync(evt, cancellationToken).ConfigureAwait(false);
            await NotifyPrinterIssueAsync(printer, issue, cancellationToken).ConfigureAwait(false);
        }

        var removedIssues = previousIssues.Where(i => !currentIssues.Contains(i)).ToList();
        if (removedIssues.Count > 0 && currentIssues.Count == 0)
        {
            var evt = new PrintEventRecord
            {
                PrinterName = printer.PrinterName,
                EventType = PrintEventType.Recovered,
                EventTimeUtc = now,
                ErrorDescription = $"打印机状态恢复：{printer.StatusSummary}",
                Notes = "解除状态：" + string.Join("、", removedIssues.Select(DisplayText.State)),
                Source = EventSource.Spooler,
                RecordedAtUtc = now,
            };
            await _events.InsertAsync(evt, cancellationToken).ConfigureAwait(false);
        }

        state.Flags = printer.StatusFlags;
    }

    private PrintJobRecord? FindActiveMatch(PrinterSnapshot printer, PrintJobSnapshot snapshot)
    {
        var candidates = _active.Values
            .Where(j => j.JobId == snapshot.JobId && JobIdentity.PrinterEquals(j.PrinterName, printer.PrinterName))
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        var exactKey = JobIdentity.BuildKey(printer.PrinterName, snapshot.JobId, snapshot.SubmittedAtUtc);
        var exact = candidates.FirstOrDefault(j => string.Equals(j.JobKey, exactKey, StringComparison.Ordinal));
        if (exact is not null)
        {
            return exact;
        }

        return candidates
            .Where(j => SubmittedTimesClose(j.SubmittedAtUtc, snapshot.SubmittedAtUtc) ||
                        (!j.SubmittedAtUtc.HasValue || !snapshot.SubmittedAtUtc.HasValue) &&
                        JobIdentity.DocumentNamesCompatible(j.DocumentName, snapshot.DocumentName))
            .OrderByDescending(j => j.LastUpdatedUtc)
            .FirstOrDefault();
    }

    private static bool SubmittedTimesClose(DateTime? left, DateTime? right)
    {
        if (left.HasValue && right.HasValue)
        {
            return Math.Abs((left.Value - right.Value).TotalSeconds) <= 2;
        }

        return !left.HasValue && !right.HasValue;
    }

    private async Task<PrintJobRecord?> ReconcileSnapshotJobAsync(
        PrinterSnapshot printer,
        PrintJobSnapshot snapshot,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var active = FindActiveMatch(printer, snapshot);
        if (active is not null)
        {
            await UpdateActiveJobAsync(active, printer, snapshot, now, cancellationToken).ConfigureAwait(false);
            return active;
        }

        var exactKey = JobIdentity.BuildKey(printer.PrinterName, snapshot.JobId, snapshot.SubmittedAtUtc);
        var sameKey = await _jobs.GetByKeyAsync(exactKey, cancellationToken).ConfigureAwait(false);
        if (sameKey is not null)
        {
            if (sameKey.IsTerminal)
            {
                return null;
            }

            _active[sameKey.Id] = sameKey;
            await UpdateActiveJobAsync(sameKey, printer, snapshot, now, cancellationToken).ConfigureAwait(false);
            return sameKey;
        }

        var sameJobId = await _jobs.FindByPrinterAndJobIdAsync(printer.PrinterName, snapshot.JobId, cancellationToken)
            .ConfigureAwait(false);

        // 事件日志先于下一轮轮询补录了该任务，或者旧记录缺少提交时间：
        // 若时间很近且文档名兼容，把快照元数据合并到已有记录，避免重复登记。
        var absorbable = sameJobId
            .Where(r => r.IsTerminal &&
                        JobIdentity.DocumentNamesCompatible(r.DocumentName, snapshot.DocumentName) &&
                        (now - r.LastUpdatedUtc).TotalMinutes <= 10 &&
                        (r.Source is JobRecordSource.EventLog or JobRecordSource.AdminEventLog || !r.SubmittedAtUtc.HasValue))
            .OrderByDescending(r => r.LastUpdatedUtc)
            .FirstOrDefault();
        if (absorbable is not null)
        {
            await AbsorbTerminalRecordAsync(absorbable, printer, snapshot, now, cancellationToken).ConfigureAwait(false);
            return null;
        }

        var record = new PrintJobRecord
        {
            JobKey = exactKey,
            PrinterName = printer.PrinterName,
            JobId = snapshot.JobId,
            DocumentName = snapshot.DocumentName ?? string.Empty,
            UserName = snapshot.UserName ?? string.Empty,
            MachineName = snapshot.MachineName ?? string.Empty,
            SubmittedAtUtc = snapshot.SubmittedAtUtc,
            FirstSeenUtc = now,
            LastUpdatedUtc = now,
            TotalPages = Math.Max(0, snapshot.TotalPages),
            PagesPrinted = Math.Max(0, snapshot.PagesPrinted),
            PagesPrintedPeak = Math.Max(0, snapshot.PagesPrinted),
            Copies = Math.Max(1, snapshot.Copies),
            Status = JobLifecycleState.Discovered,
            IsTerminal = false,
            LastJobStatusFlags = snapshot.StatusFlags,
            LastPrinterStatusFlags = printer.StatusFlags,
            JobSizeBytes = snapshot.SizeBytes,
            PortName = string.IsNullOrWhiteSpace(snapshot.PortName) ? printer.PortName : snapshot.PortName,
            DriverName = string.IsNullOrWhiteSpace(snapshot.DriverName) ? printer.DriverName : snapshot.DriverName,
            Comment = printer.Comment ?? string.Empty,
            Source = JobRecordSource.Spooler,
        };

        var batchOrdinal = RegisterTemplateBatchJob(record.PrinterName, record.DocumentName, now);
        var templateResolution = await ResolveTemplateDetailedAsync(record, now, batchOrdinal, cancellationToken)
            .ConfigureAwait(false);
        ApplyTemplateResolution(record, snapshot.TotalPages, snapshot.PagesPrinted, templateResolution);
        var templatePagesFallback = templateResolution?.ExpectedPages is > 0 &&
                                    snapshot.TotalPages == 0 &&
                                    snapshot.PagesPrinted == 0;
        ApplyCategoryClassification(record);
        PageCountResolver.ApplyAutomatic(record, PageCountResolver.ResolveProvisional(record));
        await ApplyReprintDetectionAsync(record, now, cancellationToken).ConfigureAwait(false);

        await _jobs.InsertAsync(record, cancellationToken).ConfigureAwait(false);
        ClearMergedAliasesForJob(record.PrinterName, record.JobId);
        CaptureMultiSheetResolution(record, templateResolution);
        _active[record.Id] = record;
        _lastActivePersistUtc[record.Id] = now;

        await InsertEventAsync(new PrintEventRecord
        {
            JobDbId = record.Id,
            JobKey = record.JobKey,
            PrinterName = record.PrinterName,
            JobId = record.JobId,
            DocumentName = record.DocumentName,
            EventType = PrintEventType.Created,
            EventTimeUtc = now,
            Pages = record.PagesPrintedPeak > 0 ? record.PagesPrintedPeak : null,
            Notes = $"发现任务，JobId={record.JobId}" +
                    (record.Copies > 1 ? $"；份数={record.Copies}" : string.Empty) +
                    (templatePagesFallback ? "；打印队列未报告总页数，按模板页数估算" : string.Empty),
            Source = EventSource.Spooler,
            RecordedAtUtc = now,
        }, cancellationToken).ConfigureAwait(false);

        if (record.IsReprint)
        {
            await InsertEventAsync(BuildReprintEvent(record, now, EventSource.Spooler, null), cancellationToken)
                .ConfigureAwait(false);
            await NotifyReprintAsync(record, cancellationToken).ConfigureAwait(false);
        }

        var observedState = JobStateMachine.DetermineObservedState(snapshot, printer, null, true);
        if (observedState != JobLifecycleState.Discovered)
        {
            var transition = JobStateMachine.EvaluateTransition(JobLifecycleState.Discovered, observedState);
            ApplyStateTransition(record, observedState, transition,
                BuildTransitionErrorMessage(printer, snapshot, observedState, transition));
            PageCountResolver.ApplyAutomatic(record, PageCountResolver.ResolveProvisional(record));
            await _jobs.UpdateAsync(record, cancellationToken).ConfigureAwait(false);

            if (transition.EventType.HasValue)
            {
                await InsertEventAsync(BuildStateEvent(record, printer, snapshot, observedState, transition.EventType.Value, now),
                    cancellationToken).ConfigureAwait(false);
                await NotifyActiveTransitionAsync(record, observedState, transition.EventType.Value, printer, snapshot, now,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return record;
    }

    private async Task UpdateActiveJobAsync(
        PrintJobRecord record,
        PrinterSnapshot printer,
        PrintJobSnapshot snapshot,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var previousState = record.Status;
        var previousCopies = record.Copies;
        var previousExpected = record.TemplateExpectedPages;
        var previousJobKey = record.JobKey;
        var previousTemplate = record.TemplateName;
        var previousCategory = record.Category;
        var previousCategorySource = record.CategorySource;

        if (!record.SubmittedAtUtc.HasValue && snapshot.SubmittedAtUtc.HasValue)
        {
            await TryAssignSubmittedTimeAsync(record, printer.PrinterName, snapshot.SubmittedAtUtc.Value, cancellationToken)
                .ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(snapshot.DocumentName))
        {
            record.DocumentName = snapshot.DocumentName;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.UserName))
        {
            record.UserName = snapshot.UserName;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.MachineName))
        {
            record.MachineName = snapshot.MachineName;
        }

        record.PrinterName = printer.PrinterName;
        record.TotalPages = Math.Max(record.TotalPages, snapshot.TotalPages);
        record.PagesPrinted = Math.Max(record.PagesPrinted, snapshot.PagesPrinted);
        record.PagesPrintedPeak = Math.Max(record.PagesPrintedPeak, snapshot.PagesPrinted);
        record.Copies = Math.Max(record.Copies, Math.Max(1, snapshot.Copies));
        record.JobSizeBytes = snapshot.SizeBytes;
        if (!string.IsNullOrWhiteSpace(snapshot.PortName))
        {
            record.PortName = snapshot.PortName;
        }
        else if (string.IsNullOrWhiteSpace(record.PortName))
        {
            record.PortName = printer.PortName;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.DriverName))
        {
            record.DriverName = snapshot.DriverName;
        }
        else if (string.IsNullOrWhiteSpace(record.DriverName))
        {
            record.DriverName = printer.DriverName;
        }

        if (string.IsNullOrWhiteSpace(record.Comment))
        {
            record.Comment = printer.Comment ?? string.Empty;
        }

        record.LastJobStatusFlags = snapshot.StatusFlags;
        record.LastPrinterStatusFlags = printer.StatusFlags;
        record.LastUpdatedUtc = now;

        if (string.IsNullOrWhiteSpace(record.TemplateName))
        {
            // 模板解析失败时无需每 80ms 重试：模板窗口是打印前 10 秒，500ms 重试足够；
            // 高负荷下大量 Excel/WPS 任务可显著减少快照遍历与匹配开销。
            if (!_lastTemplateAttemptUtc.TryGetValue(record.Id, out var lastAttempt) ||
                now - lastAttempt >= TemplateRetryInterval)
            {
                _lastTemplateAttemptUtc[record.Id] = now;
                var templateResolution = await ResolveTemplateDetailedAsync(record, now, 0, cancellationToken)
                    .ConfigureAwait(false);
                ApplyTemplateResolution(record, snapshot.TotalPages, snapshot.PagesPrinted, templateResolution);
                CaptureMultiSheetResolution(record, templateResolution);
                if (!string.IsNullOrWhiteSpace(record.TemplateName))
                {
                    _lastTemplateAttemptUtc.Remove(record.Id);
                }
            }
        }

        if (record.CategorySource != CategorySource.Manual)
        {
            ApplyCategoryClassification(record);
        }

        var newState = JobStateMachine.DetermineObservedState(snapshot, printer, previousState, false);
        JobTransition? transition = null;
        if (newState != previousState)
        {
            transition = JobStateMachine.EvaluateTransition(previousState, newState);
            ApplyStateTransition(record, newState, transition.Value,
                BuildTransitionErrorMessage(printer, snapshot, newState, transition.Value));
        }

        // 高频峰值（15ms 采样）也同步到活动任务，避免界面/中间状态只看到滞后的队列页数。
        ApplyFastPagePeaks(record);
        PageCountResolver.ApplyAutomatic(record, PageCountResolver.ResolveProvisional(record));

        var stateChanged = newState != previousState;
        var keyChanged = !string.Equals(previousJobKey, record.JobKey, StringComparison.Ordinal);
        var templateChanged = !string.Equals(previousTemplate, record.TemplateName, StringComparison.Ordinal);
        var categoryChanged =
            !string.Equals(previousCategory, record.Category, StringComparison.Ordinal) ||
            previousCategorySource != record.CategorySource;
        var persistDue = stateChanged || keyChanged || templateChanged || categoryChanged ||
                         previousCopies != record.Copies || previousExpected != record.TemplateExpectedPages ||
                         !_lastActivePersistUtc.TryGetValue(record.Id, out var lastPersist) ||
                         now - lastPersist >= ActivePersistInterval;
        if (persistDue)
        {
            await _jobs.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
            _lastActivePersistUtc[record.Id] = now;
            Interlocked.Increment(ref _activePersistCount);
        }

        if (transition.HasValue && transition.Value.EventType.HasValue)
        {
            await InsertEventAsync(BuildStateEvent(record, printer, snapshot, newState, transition.Value.EventType.Value, now),
                cancellationToken).ConfigureAwait(false);
            await NotifyActiveTransitionAsync(record, newState, transition.Value.EventType.Value, printer, snapshot, now,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task TryAssignSubmittedTimeAsync(
        PrintJobRecord record,
        string printerName,
        DateTime submittedAtUtc,
        CancellationToken cancellationToken)
    {
        var newKey = JobIdentity.BuildKey(printerName, record.JobId, submittedAtUtc);
        if (string.Equals(newKey, record.JobKey, StringComparison.Ordinal))
        {
            record.SubmittedAtUtc = submittedAtUtc;
            return;
        }

        if (_active.Values.Any(j => j.Id != record.Id && string.Equals(j.JobKey, newKey, StringComparison.Ordinal)))
        {
            return;
        }

        var existing = await _jobs.GetByKeyAsync(newKey, cancellationToken).ConfigureAwait(false);
        if (existing is not null && existing.Id != record.Id)
        {
            return;
        }

        record.SubmittedAtUtc = submittedAtUtc;
        record.JobKey = newKey;
    }

    private async Task AbsorbTerminalRecordAsync(
        PrintJobRecord record,
        PrinterSnapshot printer,
        PrintJobSnapshot snapshot,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (snapshot.SubmittedAtUtc.HasValue)
        {
            var newKey = JobIdentity.BuildKey(printer.PrinterName, snapshot.JobId, snapshot.SubmittedAtUtc);
            if (string.Equals(record.JobKey, newKey, StringComparison.Ordinal) ||
                !_active.Values.Any(j => j.Id != record.Id && string.Equals(j.JobKey, newKey, StringComparison.Ordinal)))
            {
                record.SubmittedAtUtc = snapshot.SubmittedAtUtc;
                record.JobKey = newKey;
            }
        }

        if (!string.IsNullOrWhiteSpace(snapshot.DocumentName))
        {
            record.DocumentName = snapshot.DocumentName;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.UserName))
        {
            record.UserName = snapshot.UserName;
        }

        record.PrinterName = printer.PrinterName;
        record.TotalPages = Math.Max(record.TotalPages, snapshot.TotalPages);
        record.PagesPrinted = Math.Max(record.PagesPrinted, snapshot.PagesPrinted);
        record.PagesPrintedPeak = Math.Max(record.PagesPrintedPeak, snapshot.PagesPrinted);
        record.Copies = Math.Max(record.Copies, Math.Max(1, snapshot.Copies));
        record.JobSizeBytes = Math.Max(record.JobSizeBytes, snapshot.SizeBytes);
        record.PortName = string.IsNullOrWhiteSpace(snapshot.PortName) ? record.PortName : snapshot.PortName;
        record.DriverName = string.IsNullOrWhiteSpace(snapshot.DriverName) ? record.DriverName : snapshot.DriverName;
        if (snapshot.SubmittedAtUtc.HasValue && snapshot.SubmittedAtUtc.Value < record.FirstSeenUtc)
        {
            record.FirstSeenUtc = snapshot.SubmittedAtUtc.Value;
        }

        record.LastUpdatedUtc = now;
        record.LastJobStatusFlags = snapshot.StatusFlags;
        record.LastPrinterStatusFlags = printer.StatusFlags;
        if (string.IsNullOrWhiteSpace(record.TemplateName))
        {
            var templateResolution = await ResolveTemplateDetailedAsync(record, now, 0, cancellationToken)
                .ConfigureAwait(false);
            ApplyTemplateResolution(record, snapshot.TotalPages, snapshot.PagesPrinted, templateResolution);
            CaptureMultiSheetResolution(record, templateResolution);
        }

        if (record.CategorySource != CategorySource.Manual)
        {
            ApplyCategoryClassification(record);
        }

        if (record.QuantitySource != QuantitySource.Manual)
        {
            // 事件补录记录（可能为 0 页/0 总页）被后续队列快照吸收后，按最新页数/状态重新判定数量与终态。
            var finalization = JobFinalizationResolver.Resolve(record);
            ApplyFinalization(
                record,
                finalization,
                endedAtUtc: record.EndedAtUtc ?? record.DisappearedAtUtc ?? now,
                nowUtc: now,
                isTerminal: true);
        }

        await _jobs.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
    }

    private void ApplyCategoryClassification(PrintJobRecord record)
    {
        var classification = _classifier.Classify(ClassificationBasis(record), _rules, DisplayText.DefaultCategory);
        record.Category = classification.Category;
        record.CategorySource = classification.MatchedRule ? CategorySource.Auto : CategorySource.Default;
    }

    /// <summary>标签模板/工作表名优先作为品类识别依据；未识别时退回打印队列文档名。</summary>
    private static string ClassificationBasis(PrintJobRecord record)
    {
        return string.IsNullOrWhiteSpace(record.TemplateName) ? record.DocumentName : record.TemplateName;
    }

    private async Task<JobTemplateResolution?> ResolveTemplateDetailedAsync(
        PrintJobRecord record,
        DateTime fallbackSeenAtUtc,
        int batchOrdinal,
        CancellationToken cancellationToken)
    {
        if (_templateResolver is null || string.IsNullOrWhiteSpace(record.DocumentName))
        {
            return null;
        }

        try
        {
            var request = new JobTemplateResolutionRequest(
                record.DocumentName,
                record.PrinterName,
                record.UserName,
                record.SubmittedAtUtc,
                fallbackSeenAtUtc,
                batchOrdinal);
            var resolution = await _templateResolver.ResolveDetailedAsync(request, cancellationToken).ConfigureAwait(false);
            if (resolution is null || string.IsNullOrWhiteSpace(resolution.TemplateName))
            {
                return null;
            }

            return resolution with { TemplateName = resolution.TemplateName.Trim() };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 模板识别只是增强信息，失败不能影响任务登记。
            return null;
        }
    }

    /// <summary>
    /// 同一打印机 + 同一工作簿最近 20 秒内新建的任务数，即本批次序号。
    /// 多模板工作簿同时选中多个表打印时，Excel 按工作表顺序逐个提交任务，序号用于依次对应子表。
    /// </summary>
    private int RegisterTemplateBatchJob(string printerName, string documentName, DateTime now)
    {
        var cutoff = now - TimeSpan.FromSeconds(20);
        _recentTemplateBatchJobs.RemoveAll(item => item.AtUtc < cutoff);
        var printerKey = JobIdentity.NormalizePrinter(printerName);
        var documentKey = JobIdentity.NormalizeDocument(documentName);
        var ordinal = _recentTemplateBatchJobs.Count(item =>
            string.Equals(item.PrinterKey, printerKey, StringComparison.Ordinal) &&
            string.Equals(item.DocumentKey, documentKey, StringComparison.Ordinal));
        _recentTemplateBatchJobs.Add((printerKey, documentKey, now));
        return ordinal;
    }

    /// <summary>
    /// 应用模板识别结果：记录产品/工作表名；当打印队列总页数为 0（常见于 Excel 2016）
    /// 且 Office 能读出该模板打印页数时，用模板页数作为总页数兜底，避免数量显示 0/空白。
    /// 后续队列若报告真实总页数/已打印页数，仍以更大值为准。
    /// </summary>
    private void ApplyTemplateResolution(
        PrintJobRecord record,
        int observedTotalPages,
        int observedPagesPrinted,
        JobTemplateResolution? resolution)
    {
        if (resolution is null)
        {
            return;
        }

        var chosenName = ChooseLabelName(record, resolution);
        if (!string.IsNullOrWhiteSpace(chosenName))
        {
            record.TemplateName = chosenName;
        }

        if (resolution.ExpectedPages is > 0)
        {
            record.TemplateExpectedPages = resolution.ExpectedPages.Value;
        }

        if (record.TotalPages == 0 &&
            observedTotalPages == 0 &&
            observedPagesPrinted == 0 &&
            resolution.ExpectedPages is > 0)
        {
            // 队列尚未报告页数；按模板页数兜底。若驱动把份数放在 DEVMODE（未展开页数），
            // 这里先把“每份页数 × 份数”作为初始总页数，避免后续误判为 1 张。
            var expected = (long)resolution.ExpectedPages.Value * Math.Max(1, record.Copies);
            record.TotalPages = expected >= int.MaxValue ? int.MaxValue : (int)expected;
        }
    }

    /// <summary>
    /// 按“标签名称来源”设置选择历史/导出显示的名称：
    /// - Auto：工作表名优先（原规则）；
    /// - SingleSheetFileName：本次只选中/只有一张工作表时用文件名，多表仍用工作表名；
    /// - FileNameFirst：始终用文件名；若队列文档名是脱敏的“打印文档”或为空，则退回工作表名。
    /// 文件名模式仅在已有 Office/WPS 模板解析结果时生效；解析尚未到达时保持空模板，
    /// 由显示层回退文档名并继续重试解析。
    /// </summary>
    private string ChooseLabelName(PrintJobRecord record, JobTemplateResolution? resolution)
    {
        if (resolution is null)
        {
            return string.Empty;
        }

        var sheetName = resolution.TemplateName?.Trim() ?? string.Empty;
        var selectedSheetCount = resolution.SelectedSheets?.Count ?? resolution.SelectedSheetCount;
        var fileName = GetFileNameLabel(record.DocumentName);
        var preferFile = _settings.LabelNameSource == LabelNameSource.FileNameFirst ||
                         (_settings.LabelNameSource == LabelNameSource.SingleSheetFileName && selectedSheetCount <= 1);
        if (preferFile && IsMeaningfulFileName(fileName))
        {
            return fileName;
        }

        return sheetName;
    }

    private static string GetFileNameLabel(string? documentName)
    {
        return (documentName ?? string.Empty).Trim();
    }

    private static bool IsMeaningfulFileName(string? documentName)
    {
        var value = GetFileNameLabel(documentName);
        return value.Length > 0 &&
               !string.Equals(value, "打印文档", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ApplyReprintDetectionAsync(
        PrintJobRecord record,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(record.DocumentName) && string.IsNullOrWhiteSpace(record.TemplateName))
        {
            return;
        }

        var since = now.AddHours(-_settings.ReprintLookbackHours);
        var candidates = await _jobs.FindReprintCandidatesAsync(
                record.PrinterName, record.DocumentName, record.TemplateName, since, cancellationToken)
            .ConfigureAwait(false);
        var original = candidates
            .Where(c => c.Id != record.Id &&
                        c.JobId != record.JobId &&
                        JobIdentity.PrinterEquals(c.PrinterName, record.PrinterName) &&
                        ReprintTemplateCompatible(c, record) &&
                        c.Status is JobLifecycleState.Cancelled or JobLifecycleState.Failed or
                            JobLifecycleState.NotPrinted or JobLifecycleState.PartiallyPrinted or
                            JobLifecycleState.PendingConfirmation)
            .OrderByDescending(c => c.EndedAtUtc ?? c.LastUpdatedUtc)
            .FirstOrDefault();
        if (original is not null)
        {
            record.IsReprint = true;
            record.ReprintOfJobId = original.Id;
        }
    }

    /// <summary>
    /// 补打的文档/模板匹配：
    /// - 双方都有标签模板名时，以模板名为准（同一多模板工作簿的不同工作表不能互相判为补打）；
    /// - 双方都没有模板名时，沿用原文档名匹配；
    /// - 仅一方识别出模板名时不猜测，避免把不同标签错误关联。
    /// </summary>
    private static bool ReprintTemplateCompatible(PrintJobRecord candidate, PrintJobRecord record)
    {
        var candidateTemplate = JobIdentity.NormalizeDocument(candidate.TemplateName);
        var recordTemplate = JobIdentity.NormalizeDocument(record.TemplateName);
        if (candidateTemplate.Length > 0 || recordTemplate.Length > 0)
        {
            return candidateTemplate.Length > 0 &&
                   string.Equals(candidateTemplate, recordTemplate, StringComparison.Ordinal);
        }

        return string.Equals(
            JobIdentity.NormalizeDocument(candidate.DocumentName),
            JobIdentity.NormalizeDocument(record.DocumentName),
            StringComparison.Ordinal);
    }

    private static PrintEventRecord BuildReprintEvent(
        PrintJobRecord record,
        DateTime now,
        EventSource source,
        string? sourceEventKey)
    {
        return new PrintEventRecord
        {
            JobDbId = record.Id,
            JobKey = record.JobKey,
            PrinterName = record.PrinterName,
            JobId = record.JobId,
            DocumentName = record.DocumentName,
            EventType = PrintEventType.Reprint,
            EventTimeUtc = now,
            Pages = record.PagesPrintedPeak > 0 ? record.PagesPrintedPeak : null,
            Notes = record.ReprintOfJobId.HasValue
                ? $"识别为补打/重打，关联原任务记录 #{record.ReprintOfJobId.Value}"
                : "识别为补打/重打",
            Source = source,
            SourceEventKey = sourceEventKey,
            RecordedAtUtc = now,
        };
    }

    private static void ApplyStateTransition(
        PrintJobRecord record,
        JobLifecycleState newState,
        JobTransition transition,
        string? errorMessage)
    {
        record.Status = newState;
        if (transition.EnteredInterruption)
        {
            record.HadInterruption = true;
            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                record.ErrorMessage = errorMessage!;
            }
        }

        if (transition.IsRecovery)
        {
            record.Recovered = true;
        }

        if (newState == JobLifecycleState.Deleting)
        {
            record.DeletingSeen = true;
            if (!string.IsNullOrWhiteSpace(errorMessage) && string.IsNullOrWhiteSpace(record.ErrorMessage))
            {
                record.ErrorMessage = errorMessage!;
            }
        }
    }

    private static string? BuildTransitionErrorMessage(
        PrinterSnapshot printer,
        PrintJobSnapshot snapshot,
        JobLifecycleState state,
        JobTransition transition)
    {
        if (state == JobLifecycleState.Deleting)
        {
            return "任务正在删除，可能被取消。";
        }

        if (!transition.EnteredInterruption)
        {
            return null;
        }

        return $"{DisplayText.State(state)}：任务状态 {PrintStatusFormatter.DescribeJobStatus(snapshot.StatusFlags)}；" +
               $"打印机状态 {printer.StatusSummary}";
    }

    private PrintEventRecord BuildStateEvent(
        PrintJobRecord record,
        PrinterSnapshot printer,
        PrintJobSnapshot? snapshot,
        JobLifecycleState state,
        PrintEventType eventType,
        DateTime now)
    {
        var isError = eventType is PrintEventType.PaperOut or PrintEventType.Offline or PrintEventType.Blocked
            or PrintEventType.Error or PrintEventType.UserIntervention or PrintEventType.Deleting;
        var description = isError
            ? $"任务状态 {PrintStatusFormatter.DescribeJobStatus(record.LastJobStatusFlags)}；打印机状态 {printer.StatusSummary}"
            : eventType == PrintEventType.Recovered
                ? $"任务恢复，当前状态 {DisplayText.State(state)}；打印机状态 {printer.StatusSummary}"
                : string.Empty;
        return new PrintEventRecord
        {
            JobDbId = record.Id,
            JobKey = record.JobKey,
            PrinterName = record.PrinterName,
            JobId = record.JobId,
            DocumentName = record.DocumentName,
            EventType = eventType,
            EventTimeUtc = now,
            ErrorCode = isError
                ? $"JOB=0x{snapshot?.StatusFlags ?? record.LastJobStatusFlags:X8};PRINTER=0x{(snapshot is null ? record.LastPrinterStatusFlags : printer.StatusFlags):X8}"
                : string.Empty,
            ErrorDescription = description,
            Pages = record.PagesPrintedPeak,
            Notes = string.Empty,
            Source = EventSource.Spooler,
            RecordedAtUtc = now,
        };
    }

    private async Task FinalizeMissingJobsAsync(DateTime now, CancellationToken cancellationToken)
    {
        var missing = _active.Values
            .Where(j => !_observedThisCycle.Contains(j.Id) &&
                        _reachablePrintersThisCycle.Contains(JobIdentity.NormalizePrinter(j.PrinterName)) &&
                        !j.IsTerminal)
            .ToList();

        foreach (var job in missing)
        {
            if (!_active.ContainsKey(job.Id) || job.IsTerminal)
            {
                continue;
            }

            // 瞬时空队列不应吞掉后续进度。常规 80ms 轮询给予短暂的重现窗口。
            if (job.EventLogOutcome == EventLogOutcome.None && now - job.LastUpdatedUtc < TimeSpan.FromSeconds(1))
            {
                _missingSince.TryAdd(job.Id, now);
                if (now - _missingSince[job.Id] < TimeSpan.FromMilliseconds(250)) continue;
            }

            await FinalizeTrackedJobAsync(
                job,
                eventTimeUtc: now,
                nowUtc: now,
                source: EventSource.Spooler,
                sourceEventKey: null,
                eventTypeOverride: null,
                extraNotes: "任务已从打印队列消失",
                errorCode: $"JOB=0x{job.LastJobStatusFlags:X8};PRINTER=0x{job.LastPrinterStatusFlags:X8}",
                errorDescription: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 把“打印机已不在本机”的活动任务归档为终态，避免历史僵尸任务永久占用活跃轮询。
    /// 只处理已安装打印机列表中确实不存在的打印机；已安装但离线/忙碌的打印机不在此列。
    /// </summary>
    private async Task RecoverOrphanedPrinterJobsAsync(DateTime now, bool startup, CancellationToken cancellationToken)
    {
        if (_active.Count == 0)
        {
            return;
        }

        PrinterCollectionResult discovered;
        try
        {
            discovered = await _collector.DiscoverAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return;
        }

        if (!discovered.SpoolerReachable || discovered.DiscoveredPrinterCount <= 0 ||
            discovered.Failures.Count > 0 || discovered.Printers.Count != discovered.DiscoveredPrinterCount)
        {
            return;
        }

        var installed = discovered.Printers
            .Select(printer => JobIdentity.NormalizePrinter(printer.PrinterName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (installed.Count == 0)
        {
            return;
        }

        // 近期任务须两次完整枚举均缺失。超过一小时的旧记录可直接恢复。
        _absentAtDiscovery.RemoveWhere(id => !_active.TryGetValue(id, out var item) ||
            installed.Contains(JobIdentity.NormalizePrinter(item.PrinterName)));
        var orphans = new List<PrintJobRecord>();
        foreach (var item in _active.Values)
        {
            if (item.IsTerminal || installed.Contains(JobIdentity.NormalizePrinter(item.PrinterName))) continue;
            var firstMiss = _absentAtDiscovery.Add(item.Id);
            var age = now - item.LastUpdatedUtc;
            if (age >= TimeSpan.FromHours(1) || (!firstMiss && age >= OrphanedJobGrace))
                orphans.Add(item);
        }
        foreach (var job in orphans)
        {
            if (!_active.ContainsKey(job.Id) || job.IsTerminal)
            {
                continue;
            }

            await FinalizeTrackedJobAsync(
                job,
                eventTimeUtc: now,
                nowUtc: now,
                source: EventSource.Spooler,
                sourceEventKey: null,
                eventTypeOverride: null,
                extraNotes: startup
                    ? "启动恢复：打印机不在本机或已移除，任务自动归档"
                    : "定时恢复：打印机不在本机或已移除，任务自动归档",
                errorCode: "PRINTER_MISSING",
                errorDescription: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 把任务置为终态并登记事件。用于：从队列消失、事件日志确认完成/删除/失败、
    /// 以及修正此前已终态但证据不足的记录。
    /// </summary>
    private async Task FinalizeTrackedJobAsync(
        PrintJobRecord job,
        DateTime eventTimeUtc,
        DateTime nowUtc,
        EventSource source,
        string? sourceEventKey,
        PrintEventType? eventTypeOverride,
        string? extraNotes,
        string? errorCode,
        string? errorDescription,
        CancellationToken cancellationToken)
    {
        ApplyFastPagePeaks(job);
        var finalization = JobFinalizationResolver.Resolve(job);
        var previouslyTerminal = job.IsTerminal;
        var previousStatus = job.Status;

        ApplyFinalization(job, finalization, eventTimeUtc, nowUtc, isTerminal: true);

        await _jobs.UpdateAsync(job, cancellationToken).ConfigureAwait(false);
        _active.Remove(job.Id);
        _missingSince.Remove(job.Id);
        _absentAtDiscovery.Remove(job.Id);
        _lastActivePersistUtc.Remove(job.Id);
        _lastTemplateAttemptUtc.Remove(job.Id);

        await InsertEventAsync(new PrintEventRecord
        {
            JobDbId = job.Id,
            JobKey = job.JobKey,
            PrinterName = job.PrinterName,
            JobId = job.JobId,
            DocumentName = job.DocumentName,
            EventType = eventTypeOverride ?? finalization.EventType,
            EventTimeUtc = eventTimeUtc,
            ErrorCode = errorCode ?? string.Empty,
            ErrorDescription = errorDescription ?? (finalization.Status is JobLifecycleState.Completed or JobLifecycleState.CompletedAfterRecovery
                ? string.Empty
                : finalization.ErrorMessage),
            Pages = job.PagesPrintedPeak > 0 ? job.PagesPrintedPeak : job.EventLogPages,
            Notes = JoinNotes(finalization.EventNotes, extraNotes),
            Source = source,
            SourceEventKey = sourceEventKey,
            RecordedAtUtc = nowUtc,
        }, cancellationToken).ConfigureAwait(false);

        if (!previouslyTerminal || previousStatus != finalization.Status)
        {
            await NotifyFinalizationAsync(job, finalization, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 主轮询可能漏掉 WPS 多份任务的末尾页数（如 50 份只采到 35、800 份只采到 786）；
    /// 终态判定前用采集器的高频峰值补齐页数/份数，避免登记数量偏小。
    /// </summary>
    private void ApplyFastPagePeaks(PrintJobRecord job)
    {
        if (_collector is not IJobPagePeakSource peaks ||
            !peaks.TryGetJobPeak(job.PrinterName, job.JobId, job.SubmittedAtUtc,
                out var totalPages, out var pagesPrinted, out var copies))
        {
            return;
        }

        job.TotalPages = Math.Max(job.TotalPages, totalPages);
        job.PagesPrinted = Math.Max(job.PagesPrinted, pagesPrinted);
        job.PagesPrintedPeak = Math.Max(job.PagesPrintedPeak, pagesPrinted);
        if (copies > 1)
        {
            job.Copies = Math.Max(job.Copies, copies);
        }
    }

    private static void ApplyFinalization(
        PrintJobRecord job,
        JobFinalization finalization,
        DateTime endedAtUtc,
        DateTime nowUtc,
        bool isTerminal)
    {
        job.Status = finalization.Status;
        job.IsTerminal = isTerminal;
        job.EndedAtUtc = endedAtUtc;
        job.DisappearedAtUtc ??= endedAtUtc;
        job.LastUpdatedUtc = nowUtc;

        if (job.QuantitySource != QuantitySource.Manual)
        {
            job.RegisteredQuantity = Math.Max(0, finalization.RegisteredQuantity);
            job.QuantitySource = finalization.QuantitySource;
            job.QuantityConfidence = finalization.QuantityConfidence;
            job.NeedsReview = finalization.NeedsReview;
        }
        else
        {
            job.NeedsReview = false;
        }

        if (!string.IsNullOrWhiteSpace(finalization.ErrorMessage))
        {
            job.ErrorMessage = finalization.ErrorMessage;
        }
    }

    private static string JoinNotes(params string?[] notes)
    {
        return string.Join("；", notes.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()));
    }

    private async Task InsertEventAsync(PrintEventRecord record, CancellationToken cancellationToken)
    {
        await _events.InsertAsync(record, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------
    // 通知
    // ------------------------------------------------------------------

    private async Task NotifyPrinterIssueAsync(
        PrinterSnapshot printer,
        JobLifecycleState issue,
        CancellationToken cancellationToken)
    {
        if (!_settings.NotificationsEnabled)
        {
            return;
        }

        var severity = issue is JobLifecycleState.Error or JobLifecycleState.UserIntervention
            ? NotificationSeverity.Error
            : NotificationSeverity.Warning;
        var title = $"打印机{DisplayText.State(issue)}";
        if (issue == JobLifecycleState.Paused)
        {
            title = "打印机已暂停";
        }

        var message = $"打印机「{printer.PrinterName}」：{printer.StatusSummary}";
        await SafeNotifyAsync(new NotificationMessage
        {
            Title = title,
            Message = message,
            Severity = severity,
            EventType = JobStateMachine.EventForState(issue),
            PrinterName = printer.PrinterName,
            TimestampUtc = _clock.UtcNow,
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task NotifyActiveTransitionAsync(
        PrintJobRecord record,
        JobLifecycleState state,
        PrintEventType eventType,
        PrinterSnapshot printer,
        PrintJobSnapshot snapshot,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (!_settings.NotificationsEnabled)
        {
            return;
        }

        if (eventType == PrintEventType.Deleting)
        {
            await SafeNotifyAsync(new NotificationMessage
            {
                Title = "任务可能被取消",
                Message = $"文档「{DocumentForDisplay(record)}」正在删除，JobId={record.JobId}，打印机「{record.PrinterName}」。",
                Severity = NotificationSeverity.Warning,
                EventType = eventType,
                PrinterName = record.PrinterName,
                DocumentName = record.DocumentName,
                JobDbId = record.Id,
                TimestampUtc = now,
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (eventType is not (PrintEventType.PaperOut or PrintEventType.Offline or PrintEventType.Error
            or PrintEventType.UserIntervention or PrintEventType.Blocked))
        {
            return;
        }

        // 如果打印机本身正报告问题，由打印机级别通知统一提示，避免队列中每个任务重复弹窗。
        var printerIssues = JobStateMachine.GetPrinterIssueStates(printer.StatusFlags);
        if (printerIssues.Count > 0)
        {
            return;
        }

        var severity = state is JobLifecycleState.Error or JobLifecycleState.UserIntervention
            ? NotificationSeverity.Error
            : NotificationSeverity.Warning;
        await SafeNotifyAsync(new NotificationMessage
        {
            Title = $"任务{DisplayText.State(state)}",
            Message = $"文档「{DocumentForDisplay(record)}」在打印机「{record.PrinterName}」上状态：{DisplayText.State(state)}。",
            Severity = severity,
            EventType = eventType,
            PrinterName = record.PrinterName,
            DocumentName = record.DocumentName,
            JobDbId = record.Id,
            TimestampUtc = now,
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task NotifyFinalizationAsync(
        PrintJobRecord job,
        JobFinalization finalization,
        CancellationToken cancellationToken)
    {
        if (!_settings.NotificationsEnabled)
        {
            return;
        }

        NotificationSeverity? severity = finalization.Status switch
        {
            JobLifecycleState.CompletedAfterRecovery => NotificationSeverity.Info,
            JobLifecycleState.Cancelled => NotificationSeverity.Warning,
            JobLifecycleState.PartiallyPrinted => NotificationSeverity.Warning,
            JobLifecycleState.Failed => NotificationSeverity.Error,
            JobLifecycleState.NotPrinted => NotificationSeverity.Warning,
            JobLifecycleState.PendingConfirmation => NotificationSeverity.Warning,
            _ => null,
        };
        if (!severity.HasValue)
        {
            return;
        }

        var title = finalization.Status switch
        {
            JobLifecycleState.CompletedAfterRecovery => "恢复后完成",
            JobLifecycleState.Cancelled => "任务已取消",
            JobLifecycleState.PartiallyPrinted => "任务部分打印",
            JobLifecycleState.Failed => "任务失败",
            JobLifecycleState.NotPrinted => "任务未打印",
            JobLifecycleState.PendingConfirmation => "任务消失，待确认",
            _ => finalization.Title,
        };
        var quantity = job.QuantitySource == QuantitySource.Manual
            ? job.RegisteredQuantity
            : finalization.RegisteredQuantity;
        var pageNote = job.TotalPages > 0
            ? $"{quantity}/{job.TotalPages} 页"
            : $"{quantity} 页";
        var message = $"文档「{DocumentForDisplay(job)}」，打印机「{job.PrinterName}」，登记数量 {pageNote}。";
        await SafeNotifyAsync(new NotificationMessage
        {
            Title = title,
            Message = message,
            Severity = severity.Value,
            EventType = finalization.EventType,
            PrinterName = job.PrinterName,
            DocumentName = job.DocumentName,
            JobDbId = job.Id,
            TimestampUtc = _clock.UtcNow,
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task NotifyReprintAsync(PrintJobRecord record, CancellationToken cancellationToken)
    {
        if (!_settings.NotificationsEnabled)
        {
            return;
        }

        await SafeNotifyAsync(new NotificationMessage
        {
            Title = "识别到补打任务",
            Message = $"文档「{DocumentForDisplay(record)}」在打印机「{record.PrinterName}」重新打印，JobId={record.JobId}。",
            Severity = NotificationSeverity.Info,
            EventType = PrintEventType.Reprint,
            PrinterName = record.PrinterName,
            DocumentName = record.DocumentName,
            JobDbId = record.Id,
            TimestampUtc = _clock.UtcNow,
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task SafeNotifyAsync(NotificationMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await _notifier.NotifyAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 托盘/GUI 通知失败不应影响登记。
        }
    }

    private static string DocumentForDisplay(PrintJobRecord job) =>
        string.IsNullOrWhiteSpace(job.DocumentName) ? "（未命名文档）" : job.DocumentName;

    // ------------------------------------------------------------------
    // 事件日志轮询与健康状态
    // ------------------------------------------------------------------

    private async Task LoadWatermarksAsync(CancellationToken cancellationToken)
    {
        _watermarks.Clear();
        try
        {
            var json = await _settingsRepository.GetAsync(SettingsKeys.EventLogWatermarks, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            var state = JsonSerializer.Deserialize<EventLogWatermarkState>(json, WatermarkJsonOptions);
            if (state?.Logs is null)
            {
                return;
            }

            foreach (var pair in state.Logs)
            {
                _watermarks[pair.Key] = pair.Value;
            }
            _renderingCopyHints.Clear();
            _renderingCopyHints.AddRange((state.PendingCopies ?? new()).Where(h => h is { JobId: > 0, Copies: > 1 }));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            _watermarks.Clear();
        }
    }

    private async Task SaveWatermarksAsync(Dictionary<string, EventLogWatermark> next, CancellationToken cancellationToken)
    {
        var state = new EventLogWatermarkState
        {
            Logs = next,
            PendingCopies = _renderingCopyHints.ToList(),
        };
        var json = JsonSerializer.Serialize(state, WatermarkJsonOptions);
        await _settingsRepository.SetAsync(SettingsKeys.EventLogWatermarks, json, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshEventLogHealthAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            _lastLogHealth = (await _eventLog.GetHealthAsync(settings.EventLog, cancellationToken).ConfigureAwait(false)).ToList();
            _lastEventLogError = string.Empty;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastEventLogError = ex.Message;
        }
    }

    private async Task<int> PollEventLogAsync(
        AppSettings settings,
        DateTime now,
        CancellationToken cancellationToken)
    {
        _lastEventPollUtc = now;
        var processed = 0;

        try
        {
            if (!settings.EventLogEnabled)
            {
                _lastLogHealth = (await _eventLog.GetHealthAsync(settings.EventLog, cancellationToken).ConfigureAwait(false)).ToList();
                _lastEventLogError = string.Empty;
                return 0;
            }

            var request = new EventLogReadRequest
            {
                Profile = settings.EventLog,
                Watermarks = _watermarks.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase),
                CycleTimeUtc = now,
                InitialStartUtc = now.AddMinutes(-settings.EventLogLookbackMinutes),
                MaxEvents = 2000,
                IncludeFailureLog = settings.EventLog.ReadFailureLog,
            };
            var result = await _eventLog.ReadAsync(request, cancellationToken).ConfigureAwait(false);
            _lastLogHealth = result.Logs.ToList();
            _lastEventLogError = string.Empty;

            var operation = FindHealth(settings.EventLog.OperationalLogName);
            if (operation is { Exists: true, Enabled: false, IsAdministrator: true } &&
                now >= _nextEnableAttemptUtc)
            {
                _nextEnableAttemptUtc = now.AddMinutes(1);
                var check = await PrintLogPolicy.EnsureAsync(_eventLog, settings.EventLog, cancellationToken)
                    .ConfigureAwait(false);
                if (!check.Success) _lastEventLogError = check.Message;
                else _lastEventPollUtc = null; // 下一轮立即用真实查询读取，不能把配置成功当作采集成功。
            }
            if (result.Events.Count > request.MaxEvents)
                throw new InvalidOperationException("日志源返回的记录超过单轮上限，保留原进度。");
            var previousConsumed = _lastEventConsumedUtc;
            var before = result.Events.Count == 0 || _renderingCopyHints.Count == 0 ? null : _renderingCopyHints.ToArray();
            try
            {
                var events = result.Events
                    .OrderBy(e => e.TimeCreatedUtc)
                    .ThenBy(e => e.LogName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(e => e.RecordId)
                    .ToList();

                // 307 可能是单份页数或已展开的页数，先关联同批的 805 份数。
                foreach (var rendering in events.Where(e => e.Role == PrintLogEventRole.Rendering))
                {
                    RememberRenderingCopies(rendering);
                }

                foreach (var logEvent in events)
                {
                    if (logEvent.Role == PrintLogEventRole.Completed && logEvent.Copies is not > 1)
                    {
                        var copies = TakeRenderingCopies(logEvent);
                        if (copies is > 0)
                        {
                            logEvent.Copies = copies;
                        }
                    }

                    await ProcessLogEventAsync(logEvent, now, cancellationToken).ConfigureAwait(false);
                    processed++;
                    if (!_lastEventConsumedUtc.HasValue || logEvent.TimeCreatedUtc > _lastEventConsumedUtc.Value)
                    {
                        _lastEventConsumedUtc = logEvent.TimeCreatedUtc;
                    }

                }

                if (events.Count != 0)
                    _renderingCopyHints.RemoveAll(h => h.TimeUtc < events[^1].TimeCreatedUtc.AddMinutes(-30));

                // 空轮询只更新内存。仅在位置变化或消费事件时写库，写入失败绝不提前推进。
                var next = result.Watermarks;
                if (processed > 0 || next.Count != _watermarks.Count ||
                    next.Any(pair => !_watermarks.TryGetValue(pair.Key, out var saved) ||
                                     saved.LastRecordId != pair.Value.LastRecordId))
                    await SaveWatermarksAsync(next, cancellationToken).ConfigureAwait(false);

                _watermarks.Clear();
                foreach (var pair in next) _watermarks[pair.Key] = pair.Value;
                if (PrintLogPolicy.Readable(operation) &&
                    next.TryGetValue(settings.EventLog.OperationalLogName, out var current) &&
                    current.LastCheckedAtUtc == now)
                    _lastOperationalReadUtc = now;
                _completedLogCount += events.Count(e => e.EventId == 307);
                _renderingLogCount += events.Count(e => e.EventId == 805);
                _failedLogCount += events.Count(e => e.EventId == 372);
            }
            catch
            {
                _lastEventConsumedUtc = previousConsumed;
                if (result.Events.Count != 0)
                {
                    _renderingCopyHints.Clear();
                    if (before is not null) _renderingCopyHints.AddRange(before);
                }
                throw;
            }
            return processed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastEventLogError = ex.Message;
            return processed;
        }
    }

    private void RebuildHealth(AppSettings settings)
    {
        var issues = new List<MonitorIssue>();
        if (!_lastQueueOk)
        {
            issues.Add(new MonitorIssue
            {
                Severity = MonitorIssueSeverity.Error,
                Code = _lastQueueErrorCode == 5 ? "queue.access_denied" : "queue.collect_failed",
                Title = _lastQueueErrorCode == 5 ? "无法读取打印队列（权限不足）" : "无法读取打印队列",
                Detail = string.IsNullOrWhiteSpace(_lastQueueError) ? "采集器无法连接 Print Spooler 或枚举打印机。" : _lastQueueError,
                SuggestedAction = _lastQueueErrorCode == 5
                    ? "请以管理员身份重新启动程序；或在“设置”页查看权限说明。"
                    : "请确认 Print Spooler 服务正在运行，并检查打印机连接。",
            });
        }

        foreach (var failure in _lastFailures)
        {
            issues.Add(new MonitorIssue
            {
                Severity = failure.IsAccessDenied ? MonitorIssueSeverity.Error : MonitorIssueSeverity.Warning,
                Code = failure.IsAccessDenied ? "printer.access_denied" : "printer.collect_failed",
                Title = $"无法读取打印机「{failure.PrinterName}」",
                Detail = $"[{failure.ErrorCode}] {failure.Message}",
                SuggestedAction = failure.IsAccessDenied
                    ? "请以管理员身份重新启动程序，或确认当前用户有管理该打印机的权限。"
                    : "请检查打印机是否在线、驱动是否正常。",
            });
        }

        if (!string.IsNullOrWhiteSpace(_lastEventLogError))
        {
            issues.Add(new MonitorIssue
            {
                Severity = MonitorIssueSeverity.Error,
                Code = "eventlog.read_failed",
                Title = "读取打印服务事件日志失败",
                Detail = _lastEventLogError,
                SuggestedAction = "请确认当前用户有读取事件日志的权限，或检查事件日志配置。",
            });
        }

        foreach (var log in _lastLogHealth.Where(l => !string.IsNullOrWhiteSpace(l.ReadError)))
        {
            issues.Add(new MonitorIssue
            {
                Severity = MonitorIssueSeverity.Error,
                Code = "eventlog.read_error",
                Title = $"读取事件日志失败：{log.LogName}",
                Detail = log.ReadError,
                SuggestedAction = "请检查事件日志权限与日志配置；如刚修改了事件 ID，请确认查询条件有效。",
            });
        }

        if (settings.EventLogEnabled)
        {
            var profile = settings.EventLog;
            var operational = FindHealth(profile.OperationalLogName);
            if (operational is not null)
            {
                if (!operational.Exists)
                {
                    issues.Add(new MonitorIssue
                    {
                        Severity = MonitorIssueSeverity.Warning,
                        Code = "eventlog.not_found",
                        Title = "找不到打印服务操作日志",
                        Detail = $"日志 {profile.OperationalLogName} 不存在，事件日志补录不可用。",
                        SuggestedAction = "请确认系统为 Windows 10/11 且 PrintService 提供程序正常。",
                    });
                }
                else if (!operational.Accessible)
                {
                    issues.Add(new MonitorIssue
                    {
                        Severity = MonitorIssueSeverity.Error,
                        Code = "eventlog.access_denied",
                        Title = "无法读取打印服务操作日志（权限不足）",
                        Detail = $"读取 {profile.OperationalLogName} 被拒绝。",
                        SuggestedAction = "请以管理员身份重新启动程序，或将当前用户加入“Event Log Readers”组。",
                    });
                }
                else if (!operational.Enabled)
                {
                    issues.Add(new MonitorIssue
                    {
                        Severity = MonitorIssueSeverity.Warning,
                        Code = "eventlog.disabled",
                        Title = "打印操作日志未启用",
                        Detail = "事件日志补录不可用，轮询未捕获的任务无法补录。",
                        SuggestedAction = operational.IsAdministrator
                            ? "程序会自动重试，也可在设置中手动启用。"
                            : "请重新启动并同意管理员授权，或请管理员启用操作日志。",
                    });
                }

                if (operational.Exists && operational.Accessible && !operational.PolicyAllowsJobTitles)
                {
                    issues.Add(new MonitorIssue
                    {
                        Severity = MonitorIssueSeverity.Warning,
                        Code = "eventlog.job_title_policy",
                        Title = "事件日志可能不记录文档名",
                        Detail = "未检测到“允许在事件日志中显示文档名”策略。补录记录中的文档名可能是“打印文档”。",
                        SuggestedAction = "管理员在本地组策略中启用“允许在作业名称记录到事件日志”，" +
                                          "或设置 HKLM\\Software\\Policies\\Microsoft\\Windows NT\\Printers\\ShowJobTitleInEventLogs=1（DWORD）。",
                    });
                }
            }

            if (profile.ReadFailureLog && profile.FailedEventIds.Count > 0 &&
                !string.Equals(profile.FailureLogName, profile.OperationalLogName, StringComparison.OrdinalIgnoreCase))
            {
                var failureLog = FindHealth(profile.FailureLogName);
                if (failureLog is not null && (!failureLog.Accessible || !failureLog.Enabled))
                {
                    issues.Add(new MonitorIssue
                    {
                        Severity = failureLog.Accessible ? MonitorIssueSeverity.Warning : MonitorIssueSeverity.Error,
                        Code = failureLog.Accessible ? "eventlog.failure_disabled" : "eventlog.failure_access_denied",
                        Title = $"无法使用打印失败事件日志（{profile.FailureLogName}）",
                        Detail = failureLog.Accessible
                            ? "该日志已禁用，管理日志中的打印失败事件无法补录。"
                            : "读取该日志被拒绝，管理日志中的打印失败事件无法补录。",
                        SuggestedAction = "请以管理员身份重新启动程序，或检查事件日志配置。",
                    });
                }
            }
        }

        var ordered = issues
            .OrderByDescending(i => i.Severity)
            .ToList();

        var health = new MonitorHealth
        {
            IsInitialized = _initialized,
            LastCycleAtUtc = _lastCycleAtUtc,
            LastSuccessfulCycleAtUtc = _lastSuccessfulCycleUtc,
            LastError = !_lastQueueOk
                ? _lastQueueError
                : string.IsNullOrWhiteSpace(_lastEventLogError) ? _lastCycleError : _lastEventLogError,
            QueueAccessOk = _lastQueueOk,
            QueueError = _lastQueueError,
            EventLogReadEnabled = settings.EventLogEnabled,
            LastEventLogPollAtUtc = _lastEventPollUtc,
            LastEventConsumedAtUtc = _lastEventConsumedUtc,
            LastOperationalReadUtc = _lastOperationalReadUtc,
            CompletedLogCount = _completedLogCount,
            RenderingLogCount = _renderingLogCount,
            FailedLogCount = _failedLogCount,
            Issues = ordered,
            CollectorFailures = _lastFailures.ToList(),
            EventLogs = _lastLogHealth.ToList(),
            ActiveJobCount = _active.Count,
            MonitoredPrinterCount = _lastMonitoredPrinterCount,
            LastCycleNewEvents = _lastCycleNewEvents,
        };

        lock (_healthLock)
        {
            _health = health;
        }
    }

    private EventLogHealth? FindHealth(string logName) =>
        _lastLogHealth.FirstOrDefault(h => string.Equals(h.LogName, logName, StringComparison.OrdinalIgnoreCase));

    private sealed class PrinterRuntimeState
    {
        public uint Flags { get; set; }
    }

    private sealed record PrinterPersistState(
        uint StatusFlags,
        bool IsOffline,
        bool IsPaperOut,
        bool IsDefault,
        DateTime PersistedAtUtc);
}
