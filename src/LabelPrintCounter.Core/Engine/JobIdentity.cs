using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Engine;

/// <summary>任务身份工具：打印机名 + JobId + 提交时间。</summary>
public static class JobIdentity
{
    public static string NormalizePrinter(string? printerName) =>
        (printerName ?? string.Empty).Trim().ToLowerInvariant();

    public static string NormalizeDocument(string? documentName) =>
        (documentName ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// 生成任务唯一键。提交时间未知时以 "na" 占位，调用方应用同一打印机+JobId 的活动任务
    /// 进行合并（见 PrintMonitorService.ReconcileSnapshotJobAsync）。
    /// </summary>
    public static string BuildKey(string printerName, int jobId, DateTime? submittedAtUtc)
    {
        var submitted = submittedAtUtc.HasValue ? UtcTime.Format(submittedAtUtc.Value) : "na";
        return $"{NormalizePrinter(printerName)}|{jobId}|{submitted}";
    }

    /// <summary>没有 JobId 的管理日志失败事件使用的补录键。</summary>
    public static string BuildEventOnlyKey(string logName, long recordId, PrintLogEventRole role)
    {
        return $"event|{logName.Trim().ToLowerInvariant()}|{recordId}|{role}";
    }

    /// <summary>判断两个打印机的规范化名称是否一致。</summary>
    public static bool PrinterEquals(string? left, string? right) =>
        string.Equals(NormalizePrinter(left), NormalizePrinter(right), StringComparison.Ordinal);

    /// <summary>事件日志中的文档名是否可与快照文档名匹配。</summary>
    public static bool DocumentNamesCompatible(string? left, string? right)
    {
        var l = NormalizeDocument(left);
        var r = NormalizeDocument(right);
        if (l.Length == 0 || r.Length == 0)
        {
            return true;
        }

        return string.Equals(l, r, StringComparison.Ordinal);
    }

    /// <summary>比较事件日志与队列快照中的用户名（兼容 DOMAIN\user 与 user）。</summary>
    public static bool UserNamesCompatible(string? left, string? right)
    {
        var l = (left ?? string.Empty).Trim();
        var r = (right ?? string.Empty).Trim();
        if (l.Length == 0 || r.Length == 0)
        {
            return true;
        }

        if (string.Equals(l, r, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return l.EndsWith("\\" + r, StringComparison.OrdinalIgnoreCase) ||
               r.EndsWith("\\" + l, StringComparison.OrdinalIgnoreCase);
    }
}
