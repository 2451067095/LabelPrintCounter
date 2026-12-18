using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Persistence;
using Microsoft.Data.Sqlite;

namespace LabelPrintCounter.Tests;

internal sealed class TestDatabase : IDisposable
{
    public string DirectoryPath { get; private set; } = string.Empty;
    public SqliteConnectionFactory Factory { get; private set; } = null!;
    public SqlitePrintJobRepository Jobs { get; private set; } = null!;
    public SqlitePrintEventRepository Events { get; private set; } = null!;
    public SqliteCategoryRuleRepository Rules { get; private set; } = null!;
    public SqliteSettingsRepository SettingsRepo { get; private set; } = null!;
    public SqliteAuditLogRepository Audit { get; private set; } = null!;
    public SqlitePrinterRepository Printers { get; private set; } = null!;

    public static TestDatabase Create()
    {
        // 测试临时文件放在测试程序集目录下，兼容无法访问 %TEMP% 的受限环境。
        var directory = Path.Combine(AppContext.BaseDirectory, "test-temp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var factory = new SqliteConnectionFactory(Path.Combine(directory, "test.db"));
        DatabaseInitializer.Initialize(factory);
        return new TestDatabase
        {
            DirectoryPath = directory,
            Factory = factory,
            Jobs = new SqlitePrintJobRepository(factory),
            Events = new SqlitePrintEventRepository(factory),
            Rules = new SqliteCategoryRuleRepository(factory),
            SettingsRepo = new SqliteSettingsRepository(factory),
            Audit = new SqliteAuditLogRepository(factory),
            Printers = new SqlitePrinterRepository(factory),
        };
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结论。
        }
    }
}

internal sealed class FakeClock : IClock
{
    public FakeClock(DateTime startUtc)
    {
        UtcNow = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
    }

    public DateTime UtcNow { get; set; }
    public void Advance(TimeSpan by) => UtcNow = UtcNow.Add(by);
}

internal sealed class FakeCollector : IPrinterCollector, IJobPagePeakSource
{
    public PrinterCollectionResult? Next { get; set; }
    public Func<PrinterScope, PrinterCollectionResult>? Handler { get; set; }
    /// <summary>模拟高频采样器返回的任务峰值（总页数、已打印、份数）。</summary>
    public (int TotalPages, int PagesPrinted, int Copies)? JobPeak { get; set; }

    public Task<PrinterCollectionResult> CollectAsync(PrinterScope scope, CancellationToken cancellationToken)
    {
        return Task.FromResult(Handler?.Invoke(scope) ?? Next ?? Empty());
    }

    public Task<PrinterCollectionResult> DiscoverAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(Next ?? Empty());
    }

    public bool TryGetJobPeak(
        string printerName,
        int jobId,
        DateTime? submittedAtUtc,
        out int totalPages,
        out int pagesPrinted,
        out int copies)
    {
        if (JobPeak is { } peak)
        {
            totalPages = peak.TotalPages;
            pagesPrinted = peak.PagesPrinted;
            copies = peak.Copies;
            return true;
        }

        totalPages = 0;
        pagesPrinted = 0;
        copies = 1;
        return false;
    }

    public static PrinterCollectionResult Empty() => new()
    {
        SpoolerReachable = true,
        CollectedAtUtc = DateTime.UtcNow,
    };
}

internal sealed class FakeEventLogSource : IPrintEventLogSource
{
    public Queue<IReadOnlyList<PrintLogEvent>> Batches { get; } = new();
    public List<EventLogHealth>? HealthOverride { get; set; }
    public bool ReadThrows { get; set; }
    public EventLogReadRequest? LastRequest { get; private set; }

    public Task<EventLogReadResult> ReadAsync(EventLogReadRequest request, CancellationToken cancellationToken)
    {
        LastRequest = request;
        if (ReadThrows)
        {
            throw new InvalidOperationException("模拟事件日志读取失败");
        }

        var events = Batches.Count > 0 ? Batches.Dequeue().ToList() : new List<PrintLogEvent>();
        var watermarks = request.Watermarks.ToDictionary(
            pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var logName in request.Profile.Bindings.Keys)
        {
            watermarks[logName] = new EventLogWatermark
            {
                LogName = logName,
                LastRecordId = events.Where(e => string.Equals(e.LogName, logName, StringComparison.OrdinalIgnoreCase))
                    .Select(e => e.RecordId)
                    .DefaultIfEmpty(0)
                    .Max(),
                LastCheckedAtUtc = request.CycleTimeUtc,
            };
        }

        return Task.FromResult(new EventLogReadResult
        {
            Events = events,
            Watermarks = watermarks,
            Logs = BuildHealth(request.Profile),
        });
    }

    public Task<IReadOnlyList<EventLogHealth>> GetHealthAsync(EventLogProfile profile, CancellationToken cancellationToken)
    {
        return Task.FromResult<IReadOnlyList<EventLogHealth>>(BuildHealth(profile));
    }

    public Task<EventLogEnableResult> TryEnableOperationalLogAsync(
        EventLogProfile profile, CancellationToken cancellationToken)
    {
        return Task.FromResult(new EventLogEnableResult { Success = true, Message = "已启用（测试）" });
    }

    private List<EventLogHealth> BuildHealth(EventLogProfile profile)
    {
        if (HealthOverride is not null)
        {
            return HealthOverride.ToList();
        }

        var logs = new List<EventLogHealth>
        {
            new()
            {
                LogName = profile.OperationalLogName,
                Exists = true,
                Enabled = true,
                Accessible = true,
                PolicyAllowsJobTitles = true,
                IsAdministrator = false,
                CheckedAtUtc = DateTime.UtcNow,
            },
        };
        if (profile.ReadFailureLog && profile.FailedEventIds.Count > 0)
        {
            logs.Add(new EventLogHealth
            {
                LogName = profile.FailureLogName,
                Exists = true,
                Enabled = true,
                Accessible = true,
                PolicyAllowsJobTitles = true,
                IsAdministrator = false,
                CheckedAtUtc = DateTime.UtcNow,
            });
        }

        return logs;
    }
}

internal sealed class RecordingNotifier : INotifier
{
    public List<NotificationMessage> Messages { get; } = new();

    public Task NotifyAsync(NotificationMessage message, CancellationToken cancellationToken)
    {
        Messages.Add(message);
        return Task.CompletedTask;
    }
}

internal sealed class FakeTemplateResolver : ILabelTemplateResolver
{
    public Queue<string?> Results { get; } = new();
    public Func<JobTemplateResolutionRequest, string?>? Handler { get; set; }
    public List<JobTemplateResolutionRequest> Requests { get; } = new();
    public bool Throw { get; set; }

    public Task<string?> ResolveAsync(JobTemplateResolutionRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (Throw)
        {
            throw new InvalidOperationException("模拟模板识别失败");
        }

        var result = Handler is not null
            ? Handler(request)
            : Results.Count > 0 ? Results.Dequeue() : null;
        return Task.FromResult(result);
    }
}

internal sealed class EngineHarness
{
    public TestDatabase Db { get; }
    public FakeClock Clock { get; }
    public FakeCollector Collector { get; } = new();
    public FakeEventLogSource EventLog { get; } = new();
    public RecordingNotifier Notifier { get; } = new();
    public AppSettings Settings { get; }
    public PrintMonitorService Service { get; }

    public EngineHarness(
        TestDatabase db,
        Action<AppSettings>? configure = null,
        DateTime? startUtc = null,
        ILabelTemplateResolver? templateResolver = null)
    {
        Db = db;
        Clock = new FakeClock(startUtc ?? new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc));
        Settings = new AppSettings
        {
            EventLogEnabled = false,
            ExportDirectory = db.DirectoryPath,
        };
        configure?.Invoke(Settings);
        Settings.Normalize();
        Service = new PrintMonitorService(
            Collector,
            EventLog,
            Db.Jobs,
            Db.Events,
            Db.Printers,
            Db.Rules,
            Db.SettingsRepo,
            new KeywordCategoryClassifier(),
            Notifier,
            Clock,
            Settings,
            templateResolver);
    }

    public Task StartAsync() => Service.InitializeAsync();

    public async Task CycleAsync(PrinterCollectionResult? result = null)
    {
        Clock.Advance(TimeSpan.FromSeconds(2));
        Collector.Next = result ?? FakeCollector.Empty();
        await Service.RunCycleAsync();
    }
}

internal static class TestData
{
    public const string PrinterName = "测试打印机";

    public static PrinterCollectionResult Collection(params PrinterSnapshot[] printers) => new()
    {
        SpoolerReachable = true,
        DiscoveredPrinterCount = printers.Length,
        Printers = printers.ToList(),
        CollectedAtUtc = DateTime.UtcNow,
    };

    public static PrinterSnapshot Printer(
        uint statusFlags = 0,
        string name = PrinterName,
        params PrintJobSnapshot[] jobs)
    {
        return new PrinterSnapshot
        {
            PrinterName = name,
            PortName = "USB001",
            DriverName = "Test Driver",
            StatusFlags = statusFlags,
            Jobs = jobs.ToList(),
        };
    }

    public static PrintJobSnapshot Job(
        int jobId,
        string documentName,
        int totalPages,
        int pagesPrinted,
        uint statusFlags = 0,
        string user = "tester",
        string printer = PrinterName,
        DateTime? submittedAtUtc = null)
    {
        return new PrintJobSnapshot
        {
            PrinterName = printer,
            JobId = jobId,
            DocumentName = documentName,
            UserName = user,
            TotalPages = totalPages,
            PagesPrinted = pagesPrinted,
            StatusFlags = statusFlags,
            SubmittedAtUtc = submittedAtUtc,
            PortName = "USB001",
            DriverName = "Test Driver",
        };
    }

    public static PrintLogEvent CompletedEvent(
        DateTime atUtc,
        int jobId,
        string printer,
        string document,
        string user,
        int pagesPrinted,
        long recordId = 1)
    {
        return new PrintLogEvent
        {
            LogName = "Microsoft-Windows-PrintService/Operational",
            EventId = 307,
            RecordId = recordId,
            TimeCreatedUtc = atUtc,
            Role = PrintLogEventRole.Completed,
            JobId = jobId,
            PrinterName = printer,
            DocumentName = document,
            UserName = user,
            PagesPrinted = pagesPrinted,
        };
    }
}
