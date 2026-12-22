using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Engine;

/// <summary>自动操作只允许指向 Windows 打印服务自身的通道。</summary>
public static class PrintLogPolicy
{
    public const string Operational = "Microsoft-Windows-PrintService/Operational";
    public const string Admin = "Microsoft-Windows-PrintService/Admin";

    public static void Apply(AppSettings settings)
    {
        settings.EventLogEnabled = true;
        Apply(settings.EventLog);
    }

    public static void Apply(EventLogProfile profile)
    {
        profile.Normalize();
        profile.OperationalLogName = Operational;
        profile.FailureLogName = Admin;
        profile.ReadFailureLog = true;
        foreach (var list in new[] { profile.CompletedEventIds, profile.PausedEventIds,
                 profile.ResumedEventIds, profile.DeletedEventIds, profile.DeletingEventIds,
                 profile.SpoolingEventIds, profile.PrintingEventIds, profile.RenderingEventIds })
            list.RemoveAll(id => id is 307 or 805);
        profile.CompletedEventIds.Add(307);
        profile.RenderingEventIds.Add(805);
        if (!profile.FailedEventIds.Contains(372)) profile.FailedEventIds.Add(372);
        profile.Normalize();
    }

    public static bool Readable(EventLogHealth? log) =>
        log is { Exists: true, Enabled: true, Accessible: true } && string.IsNullOrWhiteSpace(log.ReadError);

    public static async Task<EventLogEnableResult> EnsureAsync(IPrintEventLogSource source,
        EventLogProfile profile, CancellationToken token)
    {
        if (!string.Equals(profile.OperationalLogName, Operational, StringComparison.OrdinalIgnoreCase))
            return new() { Message = "自动启用仅支持 Windows 打印操作日志。" };

        try
        {
            var logs = await source.GetHealthAsync(profile, token).ConfigureAwait(false);
            var log = logs.FirstOrDefault(x => string.Equals(x.LogName, Operational, StringComparison.OrdinalIgnoreCase));
            if (log is { Exists: true, Enabled: false, IsAdministrator: true })
            {
                var enable = await source.TryEnableOperationalLogAsync(profile, token).ConfigureAwait(false);
                if (!enable.Success) return enable;
                logs = await source.GetHealthAsync(profile, token).ConfigureAwait(false);
                log = logs.FirstOrDefault(x => string.Equals(x.LogName, Operational, StringComparison.OrdinalIgnoreCase));
            }
            if (!Readable(log))
                return new() { Message = "操作日志尚未通过试读，已保留队列监控。" +
                    (log == null ? "未找到通道。" : string.IsNullOrWhiteSpace(log.ReadError) ? log.Message : log.ReadError) };
            var admin = logs.FirstOrDefault(x => string.Equals(x.LogName, Admin, StringComparison.OrdinalIgnoreCase));
            return new() { Success = true, Message = "打印操作日志已启用并通过试读。"
                + (profile.ReadFailureLog && !Readable(admin) ? "失败日志不可用，请检查权限。" : "") };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new() { Message = "打印操作日志检查失败，继续监控队列。" + ex.Message };
        }
    }
}