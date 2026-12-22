using System.Collections.Concurrent;
using LabelPrintCounter.Core.Abstractions;

namespace LabelPrintCounter.Windows.Office;

/// <summary>基于 OfficeContextTracker 采样历史的模板解析器；不执行 COM 调用。</summary>
public sealed class OfficeTemplateResolver : ILabelTemplateResolver
{
    private readonly OfficeContextTracker _tracker;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, string> _loggedOutcomes = new();
    private readonly ConcurrentDictionary<string, DateTime> _lastHitLogByTemplate = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastMissLogByDocument = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan LogRepeatInterval = TimeSpan.FromMinutes(5);

    public OfficeTemplateResolver(OfficeContextTracker tracker, Action<string>? log = null)
    {
        _tracker = tracker;
        _log = log;
    }

    public async Task<string?> ResolveAsync(JobTemplateResolutionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resolution = await ResolveDetailedAsync(request, cancellationToken).ConfigureAwait(false);
        return resolution?.TemplateName;
    }

    public Task<JobTemplateResolution?> ResolveDetailedAsync(
        JobTemplateResolutionRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshots = _tracker.GetSnapshots();
        var resolution = OfficeTemplateMatcher.Resolve(request, snapshots);
        TryLogDiagnostics(request, resolution, snapshots);
        return Task.FromResult(resolution);
    }

    /// <summary>
    /// 把模板识别结果写入 app.log，便于现场回答“为什么这个任务没有模板/为什么没显示”。
    /// 日志只记录工作簿/工作表名与采样数量，不记录文件内容。
    /// </summary>
    private void TryLogDiagnostics(
        JobTemplateResolutionRequest request,
        JobTemplateResolution? resolution,
        IReadOnlyList<OfficeContextSnapshot> snapshots)
    {
        if (_log is null)
        {
            return;
        }

        try
        {
            // 同一任务在活动期间会被反复解析（模板未命中时每轮都重试）。只在结果首次出现或变化时写日志，
            // 避免一个挂起任务把 app.log 刷满；诊断页/采样历史仍保留实时状态。
            var outcome = resolution is not null && !string.IsNullOrWhiteSpace(resolution.TemplateName)
                ? "hit:" + resolution.TemplateName
                : "miss";
            var key = $"{request.PrinterName}|{request.DocumentName}|{request.FirstSeenUtc.Ticks}";
            _loggedOutcomes.TryGetValue(key, out var previous);
            if (string.Equals(previous, outcome, StringComparison.Ordinal))
            {
                return;
            }

            if (_loggedOutcomes.Count > 512)
            {
                _loggedOutcomes.Clear();
            }

            _loggedOutcomes[key] = outcome;
            // 高负荷（5 万张/天 = 可能数万个小任务）：同一模板的命中、同一文档的未命中各自 5 分钟内只写一次；
            // 迟到命中（先未命中后命中）始终写一次，便于现场排查。诊断页仍实时显示最近采样，不受日志节流影响。
            var now = DateTime.UtcNow;
            if (outcome.StartsWith("hit:", StringComparison.Ordinal))
            {
                var template = outcome["hit:".Length..];
                var wasMiss = string.Equals(previous, "miss", StringComparison.Ordinal);
                if (!wasMiss &&
                    _lastHitLogByTemplate.TryGetValue(template, out var lastHit) &&
                    now - lastHit < LogRepeatInterval)
                {
                    return;
                }

                _lastHitLogByTemplate[template] = now;
            }
            else
            {
                var documentKey = request.DocumentName ?? string.Empty;
                if (_lastMissLogByDocument.TryGetValue(documentKey, out var lastMiss) &&
                    now - lastMiss < LogRepeatInterval)
                {
                    return;
                }

                _lastMissLogByDocument[documentKey] = now;
            }

            var recent = snapshots
                .OrderByDescending(snapshot => snapshot.ObservedAtUtc)
                .Take(6)
                .Select(snapshot => $"{snapshot.WorkbookName}/{snapshot.ActiveSheetName}@{snapshot.ObservedAtUtc.ToLocalTime():HH:mm:ss}")
                .ToArray();
            var recentText = recent.Length == 0 ? "无" : string.Join("；", recent);
            if (resolution is not null && !string.IsNullOrWhiteSpace(resolution.TemplateName))
            {
                _log($"模板识别：文档「{request.DocumentName}」→ 模板「{resolution.TemplateName}」；采样 {snapshots.Count} 条；最近：{recentText}");
            }
            else
            {
                _log($"模板识别未命中：文档「{request.DocumentName}」；采样 {snapshots.Count} 条；最近：{recentText}");
            }
        }
        catch
        {
            // 诊断日志不能影响任务登记。
        }
    }
}
