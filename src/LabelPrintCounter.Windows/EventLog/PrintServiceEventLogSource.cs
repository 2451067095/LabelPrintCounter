using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Security;
using System.Security.Principal;
using System.Xml.Linq;
using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;
using Microsoft.Win32;

namespace LabelPrintCounter.Windows.EventLog;

/// <summary>
/// 读取 Microsoft-Windows-PrintService/Operational 与 /Admin 日志。
/// Operational 默认关闭；事件 ID 与日志名来自 EventLogProfile，可在设置页修改。
/// </summary>
public sealed class PrintServiceEventLogSource : IPrintEventLogSource
{
    private const string JobTitlePolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Printers";
    private const string JobTitlePolicyValue = "ShowJobTitleInEventLogs";

    public Task<IReadOnlyList<EventLogHealth>> GetHealthAsync(EventLogProfile profile, CancellationToken cancellationToken)
    {
        return Task.Run<IReadOnlyList<EventLogHealth>>(() => ReadHealth(profile, probe: true), cancellationToken);
    }

    public Task<EventLogEnableResult> TryEnableOperationalLogAsync(EventLogProfile profile, CancellationToken cancellationToken)
    {
        return Task.Run(() => EnableOperationalLog(profile), cancellationToken);
    }

    public Task<EventLogReadResult> ReadAsync(EventLogReadRequest request, CancellationToken cancellationToken)
    {
        return Task.Run(() => ReadCore(request, cancellationToken), cancellationToken);
    }

    // ------------------------------------------------------------------
    // 健康检查与启用
    // ------------------------------------------------------------------

    private static IReadOnlyList<EventLogHealth> ReadHealth(EventLogProfile profile, bool probe = false)
    {
        var result = new List<EventLogHealth>();
        var isAdmin = IsAdministrator();
        var policyAllows = IsJobTitlePolicyEnabled();
        var names = new List<string> { profile.OperationalLogName };
        if (profile.ReadFailureLog &&
            profile.FailedEventIds.Count > 0 &&
            !string.IsNullOrWhiteSpace(profile.FailureLogName) &&
            !string.Equals(profile.FailureLogName, profile.OperationalLogName, StringComparison.OrdinalIgnoreCase))
        {
            names.Add(profile.FailureLogName);
        }

        foreach (var logName in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            result.Add(CheckLogHealth(logName, isAdmin, policyAllows, probe));
        }

        return result;
    }

    private static EventLogHealth CheckLogHealth(string logName, bool isAdmin, bool policyAllows, bool probe)
    {
        var health = new EventLogHealth
        {
            LogName = logName,
            IsAdministrator = isAdmin,
            PolicyAllowsJobTitles = policyAllows,
            CheckedAtUtc = DateTime.UtcNow,
        };

        try
        {
            using var configuration = new EventLogConfiguration(logName);
            health.Exists = true;
            health.Accessible = true;
            health.Enabled = configuration.IsEnabled;
            if (health.Enabled && probe)
            {
                // 空通道也算试读成功；任何访问/查询异常都交由下方分支报告。
                _ = GetNewestRecordId(logName);
            }
            health.Message = !health.Enabled ? "日志已禁用" : probe ? "已启用并通过试读" : "等待查询";
        }
        catch (EventLogNotFoundException)
        {
            health.Exists = false;
            health.Accessible = true;
            health.Message = "事件日志不存在";
        }
        catch (UnauthorizedAccessException)
        {
            health.Exists = true;
            health.Accessible = false;
            health.Message = "访问被拒绝";
        }
        catch (SecurityException)
        {
            health.Exists = true;
            health.Accessible = false;
            health.Message = "访问被拒绝";
        }
        catch (EventLogException ex)
        {
            // 能取得配置而试读失败时，保留通道存在标记。
            health.Accessible = false;
            health.ReadError = ex.Message;
            health.Message = ex.Message;
        }
        catch (Exception ex)
        {
            health.Exists = true;
            health.Accessible = false;
            health.ReadError = ex.Message;
            health.Message = ex.Message;
        }

        return health;
    }

    private static EventLogEnableResult EnableOperationalLog(EventLogProfile profile)
    {
        try
        {
            if (!string.Equals(profile.OperationalLogName, PrintLogPolicy.Operational, StringComparison.OrdinalIgnoreCase))
                return new EventLogEnableResult { Message = "仅支持启用标准打印操作日志。" };

            using (var configuration = new EventLogConfiguration(PrintLogPolicy.Operational))
            {
                if (!configuration.IsEnabled)
                {
                    configuration.IsEnabled = true;
                    configuration.SaveChanges();
                }
            }
            var verified = CheckLogHealth(PrintLogPolicy.Operational, IsAdministrator(), IsJobTitlePolicyEnabled(), true);
            return new EventLogEnableResult
            {
                Success = PrintLogPolicy.Readable(verified),
                Message = "打印操作日志：" + verified.Message,
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            return new EventLogEnableResult
            {
                Success = false,
                Message = "启用打印操作日志需要管理员权限。请以管理员身份重新启动本程序后再试。" +
                          Environment.NewLine + ex.Message,
            };
        }
        catch (SecurityException ex)
        {
            return new EventLogEnableResult
            {
                Success = false,
                Message = "启用打印操作日志需要管理员权限。请以管理员身份重新启动本程序后再试。" +
                          Environment.NewLine + ex.Message,
            };
        }
        catch (Exception ex)
        {
            return new EventLogEnableResult
            {
                Success = false,
                Message = "启用打印操作日志失败：" + ex.Message,
            };
        }
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsJobTitlePolicyEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(JobTitlePolicyKey, writable: false);
            var value = key?.GetValue(JobTitlePolicyValue);
            if (value is int intValue)
            {
                return intValue == 1;
            }

            if (value is long longValue)
            {
                return longValue == 1;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // 事件读取
    // ------------------------------------------------------------------

    private static EventLogReadResult ReadCore(EventLogReadRequest request, CancellationToken cancellationToken)
    {
        var result = new EventLogReadResult
        {
            Watermarks = request.Watermarks.ToDictionary(
                p => p.Key, p => CloneWatermark(p.Value), StringComparer.OrdinalIgnoreCase),
        };
        var healthList = ReadHealth(request.Profile).ToList();
        result.Logs = healthList;

        var bindings = request.Profile.Bindings;
        foreach (var binding in bindings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var logName = binding.Key;
            if (!request.IncludeFailureLog &&
                string.Equals(logName, request.Profile.FailureLogName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (binding.Value.Count == 0)
            {
                continue;
            }

            var health = healthList.FirstOrDefault(h =>
                string.Equals(h.LogName, logName, StringComparison.OrdinalIgnoreCase));
            if (health is null || !health.Exists || !health.Accessible || !health.Enabled)
            {
                continue;
            }

            var remaining = request.MaxEvents - result.Events.Count;
            if (remaining <= 0)
            {
                break;
            }

            try
            {
                var read = ReadLogEvents(
                    logName,
                    binding.Value,
                    request.Watermarks.TryGetValue(logName, out var prior) ? prior : null,
                    request,
                    remaining,
                    cancellationToken);
                result.Events.AddRange(read.Events);
                result.Watermarks[logName] = read.Watermark;
                health.ReadError = string.Empty;
                health.Message = "查询成功";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                health.ReadError = ex.Message;
                health.Message = "读取失败：" + ex.Message;
                if (ex is UnauthorizedAccessException or SecurityException)
                {
                    health.Accessible = false;
                }
            }
        }

        return result;
    }

    private static LogReadResult ReadLogEvents(
        string logName,
        IReadOnlyDictionary<int, PrintLogEventRole> eventRoles,
        EventLogWatermark? prior,
        EventLogReadRequest request,
        int maxEvents,
        CancellationToken cancellationToken)
    {
        var newestRecordId = GetNewestRecordId(logName);
        var watermark = prior is null ? null : CloneWatermark(prior);

        // 日志被清空/轮转时 RecordId 会回退；此时从头按时间窗口读取。
        if (watermark is not null &&
            ((newestRecordId.HasValue && newestRecordId.Value < watermark.LastRecordId) ||
             (!newestRecordId.HasValue && watermark.LastRecordId > 0)))
        {
            watermark = null;
        }

        var idCondition = string.Join(" or ",
            eventRoles.Keys.OrderBy(id => id).Select(id => $"EventID={id.ToString(CultureInfo.InvariantCulture)}"));
        string xpath;
        if (watermark is null)
        {
            var start = UtcTime.Format(request.InitialStartUtc);
            xpath = $"*[System[({idCondition}) and TimeCreated[@SystemTime >= '{start}']]]";
        }
        else
        {
            xpath = $"*[System[({idCondition}) and EventRecordID > {watermark.LastRecordId.ToString(CultureInfo.InvariantCulture)}]]";
        }

        var query = new EventLogQuery(logName, PathType.LogName, xpath)
        {
            TolerateQueryErrors = false,
            ReverseDirection = false,
        };

        var events = new List<PrintLogEvent>();
        var maxRecordId = watermark?.LastRecordId ?? 0;
        var hitLimit = false;
        using var reader = new EventLogReader(query);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var rawRecord = reader.ReadEvent();
            if (rawRecord is null)
            {
                break;
            }

            if (rawRecord is not EventLogRecord record)
            {
                continue;
            }

            var recordId = record.RecordId ?? 0;
            if (watermark is not null && recordId <= watermark.LastRecordId)
            {
                continue;
            }

            if (!eventRoles.TryGetValue(record.Id, out var role))
            {
                continue;
            }

            var logEvent = ParseRecord(record, logName, role);
            events.Add(logEvent);
            maxRecordId = Math.Max(maxRecordId, recordId);
            if (events.Count >= maxEvents)
            {
                hitLimit = true;
                break;
            }
        }

        events.Sort((a, b) => a.RecordId.CompareTo(b.RecordId));

        var newWatermark = watermark is null
            ? new EventLogWatermark
            {
                LogName = logName,
                LastRecordId = hitLimit ? maxRecordId : Math.Max(maxRecordId, newestRecordId ?? 0),
                LastEventTimeUtc = events.Count > 0 ? events[^1].TimeCreatedUtc : null,
                LastCheckedAtUtc = request.CycleTimeUtc,
            }
            : new EventLogWatermark
            {
                LogName = logName,
                LastRecordId = hitLimit
                    ? maxRecordId
                    : Math.Max(Math.Max(watermark.LastRecordId, maxRecordId), newestRecordId ?? 0),
                LastEventTimeUtc = events.Count > 0 ? events[^1].TimeCreatedUtc : watermark.LastEventTimeUtc,
                LastCheckedAtUtc = request.CycleTimeUtc,
            };

        return new LogReadResult { Events = events, Watermark = newWatermark };
    }

    private static long? GetNewestRecordId(string logName)
    {
        // 不能将访问失败解释为日志被清空，否则可能丢弃读取进度。
        var query = new EventLogQuery(logName, PathType.LogName)
        {
            ReverseDirection = true,
            TolerateQueryErrors = false,
        };
        using var reader = new EventLogReader(query);
        using var record = reader.ReadEvent();
        return record?.RecordId;
    }

    private static PrintLogEvent ParseRecord(EventLogRecord record, string logName, PrintLogEventRole role)
    {
        var values = ExtractEventValues(record);
        var eventId = record.Id;
        var logEvent = new PrintLogEvent
        {
            LogName = logName,
            EventId = eventId,
            RecordId = record.RecordId ?? 0,
            TimeCreatedUtc = ToUtc(record.TimeCreated),
            Role = role,
        };

        switch (role)
        {
            case PrintLogEventRole.Completed:
                logEvent.JobId = ParseInt(values.Positional(1) ?? values.Named("JobId"));
                logEvent.DocumentName = values.Positional(2) ?? values.Named("DocumentName") ?? string.Empty;
                logEvent.UserName = values.Positional(3) ?? values.Named("UserName") ?? string.Empty;
                logEvent.MachineName = values.Positional(4) ?? values.Named("MachineName") ?? string.Empty;
                logEvent.PrinterName = values.Positional(5) ?? values.Named("PrinterName") ?? string.Empty;
                logEvent.PortName = values.Positional(6) ?? values.Named("PortName") ?? string.Empty;
                logEvent.SizeBytes = ParseLong(values.Positional(7) ?? values.Named("Size"));
                logEvent.PagesPrinted = ParseInt(values.Positional(8) ?? values.Named("PagesPrinted"));
                break;

            case PrintLogEventRole.Paused:
            case PrintLogEventRole.Resumed:
            case PrintLogEventRole.Deleted:
                logEvent.JobId = ParseInt(values.Positional(1) ?? values.Named("JobId"));
                logEvent.DocumentName = values.Positional(2) ?? values.Named("DocumentName") ?? string.Empty;
                logEvent.UserName = values.Positional(3) ?? values.Named("UserName") ?? string.Empty;
                logEvent.PrinterName = values.Positional(4) ?? values.Named("PrinterName") ?? string.Empty;
                break;

            case PrintLogEventRole.Failed:
                ParseFailureEvent(values, logEvent);
                break;

            case PrintLogEventRole.Deleting:
            case PrintLogEventRole.Spooling:
            case PrintLogEventRole.Printing:
                logEvent.JobId = ParseInt(values.Named("JobId") ?? values.Positional(1));
                break;

            case PrintLogEventRole.Rendering:
                ApplyRendering(logEvent, values.Named, values.Positional);
                break;
        }

        return logEvent;
    }

    // 标准 805 的字段 2 是 GdiJobSize，字段 8 才是 Int16 Copies。该位置表没有打印机名。
    internal static void ApplyRendering(PrintLogEvent logEvent, Func<string,string?> named, Func<int,string?> positional)
    {
        logEvent.JobId = ParseInt(named("JobId") ?? positional(1));
        var copies = ParseInt(named("Copies") ?? (logEvent.EventId == 805 ? positional(8) : null));
        logEvent.Copies = copies is >= 1 and <= short.MaxValue ? copies : null;
        logEvent.PrinterName = named("PrinterName") ?? string.Empty;
        logEvent.DocumentName = named("Document") ?? named("DocumentName") ?? string.Empty;
    }

    private static void ParseFailureEvent(EventDataValues values, PrintLogEvent target)
    {
        // 某些版本/自定义提供程序可能提供命名字段；Windows 10/11 的 Admin 372 使用 Param1..Param11。
        if (values.Named("DocumentName") is not null || values.Named("PrinterName") is not null)
        {
            target.JobId = ParseInt(values.Named("JobId"));
            target.DocumentName = values.Named("DocumentName") ?? string.Empty;
            target.UserName = values.Named("UserName") ?? string.Empty;
            target.PrinterName = values.Named("PrinterName") ?? string.Empty;
            target.TotalPages = ParseInt(values.Named("TotalPages"));
            target.PagesPrinted = ParseInt(values.Named("PagesPrinted"));
            target.ErrorCode = values.Named("ErrorCode") ?? string.Empty;
            target.ErrorDescription = values.Named("ErrorDescription") ?? string.Empty;
            return;
        }

        target.DocumentName = values.Positional(1) ?? string.Empty;
        target.UserName = values.Positional(2) ?? string.Empty;
        target.PrinterName = values.Positional(3) ?? string.Empty;
        target.SizeBytes = ParseLong(values.Positional(5));
        target.TotalPages = ParseInt(values.Positional(7));
        target.PagesPrinted = ParseInt(values.Positional(8));
        target.MachineName = values.Positional(9) ?? string.Empty;
        target.ErrorCode = values.Positional(10) ?? string.Empty;
        target.ErrorDescription = values.Positional(11) ?? string.Empty;
    }

    private static DateTime ToUtc(DateTime? value)
    {
        if (!value.HasValue)
        {
            return DateTime.UtcNow;
        }

        var dt = value.Value;
        return dt.Kind switch
        {
            DateTimeKind.Utc => dt,
            DateTimeKind.Local => dt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime(),
        };
    }

    private static int? ParseInt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static long? ParseLong(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static EventDataValues ExtractEventValues(EventLogRecord record)
    {
        var values = new EventDataValues();
        try
        {
            var doc = XDocument.Parse(record.ToXml());
            var root = doc.Root;
            if (root is not null)
            {
                foreach (var container in root.Elements()
                             .Where(e => e.Name.LocalName is "EventData" or "UserData"))
                {
                    if (container.Name.LocalName == "EventData")
                    {
                        foreach (var data in container.Elements().Where(e => e.Name.LocalName == "Data"))
                        {
                            var name = data.Attribute("Name")?.Value;
                            if (string.IsNullOrWhiteSpace(name))
                            {
                                continue;
                            }

                            if (TryGetParamIndex(name, out var index))
                            {
                                values.SetPositional(index, data.Value);
                            }
                            else
                            {
                                values.SetNamed(name, data.Value);
                            }
                        }
                    }
                    else
                    {
                        foreach (var child in container.Elements())
                        {
                            if (child.HasElements)
                            {
                                foreach (var valueElement in child.Elements())
                                {
                                    var name = valueElement.Name.LocalName;
                                    if (TryGetParamIndex(name, out var index))
                                    {
                                        values.SetPositional(index, valueElement.Value);
                                    }
                                    else
                                    {
                                        values.SetNamed(name, valueElement.Value);
                                    }
                                }
                            }
                            else if (TryGetParamIndex(child.Name.LocalName, out var index))
                            {
                                values.SetPositional(index, child.Value);
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // XML 解析失败时退回 record.Properties 的顺序取值。
        }

        if (values.IsEmpty && record.Properties is not null)
        {
            for (var i = 0; i < record.Properties.Count; i++)
            {
                var value = record.Properties[i]?.Value?.ToString();
                if (value is not null)
                {
                    values.SetPositional(i + 1, value);
                }
            }
        }

        return values;
    }

    private static bool TryGetParamIndex(string name, out int index)
    {
        index = 0;
        if (!name.StartsWith("param", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return int.TryParse(name.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out index) && index > 0;
    }

    private static EventLogWatermark CloneWatermark(EventLogWatermark watermark) => new()
    {
        LogName = watermark.LogName,
        LastRecordId = watermark.LastRecordId,
        LastEventTimeUtc = watermark.LastEventTimeUtc,
        LastCheckedAtUtc = watermark.LastCheckedAtUtc,
    };

    private sealed class LogReadResult
    {
        public List<PrintLogEvent> Events { get; init; } = new();
        public EventLogWatermark Watermark { get; init; } = new();
    }

    private sealed class EventDataValues
    {
        private readonly Dictionary<int, string> _positional = new();
        private readonly Dictionary<string, string> _named = new(StringComparer.OrdinalIgnoreCase);

        public bool IsEmpty => _positional.Count == 0 && _named.Count == 0;

        public void SetPositional(int index, string? value)
        {
            if (index > 0 && !string.IsNullOrEmpty(value))
            {
                _positional[index] = value;
            }
        }

        public void SetNamed(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrEmpty(value))
            {
                _named[name] = value;
            }
        }

        public string? Positional(int index) =>
            _positional.TryGetValue(index, out var value) ? value : null;

        public string? Named(string name) =>
            _named.TryGetValue(name, out var value) ? value : null;
    }
}
