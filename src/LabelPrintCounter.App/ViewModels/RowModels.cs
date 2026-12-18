using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.App.ViewModels;

internal static class UiPalette
{
    public static readonly Brush GreenBg = Frozen(0xDC, 0xFC, 0xE7);
    public static readonly Brush GreenFg = Frozen(0x15, 0x80, 0x3D);
    public static readonly Brush BlueBg = Frozen(0xDB, 0xEA, 0xFE);
    public static readonly Brush BlueFg = Frozen(0x1D, 0x4E, 0xD8);
    public static readonly Brush GrayBg = Frozen(0xF3, 0xF4, 0xF6);
    public static readonly Brush GrayFg = Frozen(0x4B, 0x55, 0x63);
    public static readonly Brush RedBg = Frozen(0xFE, 0xE2, 0xE2);
    public static readonly Brush RedFg = Frozen(0xB9, 0x1C, 0x1C);
    public static readonly Brush OrangeBg = Frozen(0xFF, 0xED, 0xD5);
    public static readonly Brush OrangeFg = Frozen(0xC2, 0x41, 0x0C);
    public static readonly Brush AmberBg = Frozen(0xFE, 0xF3, 0xC7);
    public static readonly Brush AmberFg = Frozen(0xB4, 0x53, 0x09);
    public static readonly Brush PurpleBg = Frozen(0xED, 0xE9, 0xFE);
    public static readonly Brush PurpleFg = Frozen(0x6D, 0x28, 0xD9);

    public static (Brush Background, Brush Foreground) Status(JobLifecycleState state) => state switch
    {
        JobLifecycleState.Completed or JobLifecycleState.CompletedAfterRecovery => (GreenBg, GreenFg),
        JobLifecycleState.Printing or JobLifecycleState.Discovered or JobLifecycleState.Queued => (BlueBg, BlueFg),
        JobLifecycleState.Cancelled => (GrayBg, GrayFg),
        JobLifecycleState.PartiallyPrinted => (OrangeBg, OrangeFg),
        JobLifecycleState.PendingConfirmation or JobLifecycleState.Deleting => (AmberBg, AmberFg),
        JobLifecycleState.Paused => (PurpleBg, PurpleFg),
        _ => (RedBg, RedFg),
    };

    public static (Brush Background, Brush Foreground) Event(PrintEventType type) => type switch
    {
        PrintEventType.Completed or PrintEventType.Recovered => (GreenBg, GreenFg),
        PrintEventType.Started or PrintEventType.Queued or PrintEventType.Reprint => (BlueBg, BlueFg),
        PrintEventType.Created or PrintEventType.ManualCorrection or PrintEventType.EventLogSupplement => (GrayBg, GrayFg),
        PrintEventType.Paused => (PurpleBg, PurpleFg),
        PrintEventType.Cancelled or PrintEventType.Deleted => (GrayBg, GrayFg),
        PrintEventType.Deleting or PrintEventType.PendingConfirmation => (AmberBg, AmberFg),
        PrintEventType.PartiallyPrinted => (OrangeBg, OrangeFg),
        _ => (RedBg, RedFg),
    };

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class JobRow : INotifyPropertyChanged
{
    private PrintJobRecord _record;
    private int? _originalJobId;

    public JobRow(PrintJobRecord record, int? originalJobId = null)
    {
        _record = record;
        _originalJobId = originalJobId;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public PrintJobRecord Record => _record;

    public void UpdateFrom(PrintJobRecord record, int? originalJobId)
    {
        _record = record;
        _originalJobId = originalJobId;
        OnPropertyChanged(string.Empty);
    }

    public long Id => _record.Id;
    public long SortId => _record.Id;
    public string Category => _record.Category;
    public string PrinterName => _record.PrinterName;
    public string UserName => string.IsNullOrWhiteSpace(_record.UserName) ? "—" : _record.UserName;
    public int JobId => _record.JobId;
    public int TotalPages => _record.TotalPages;
    public int PagesPrinted => _record.PagesPrintedPeak;
    public int RegisteredQuantity => _record.RegisteredQuantity;
    public int StatusSort => (int)_record.Status;
    public bool IsTerminal => _record.IsTerminal;
    public bool NeedsReview => _record.NeedsReview;
    public bool IsReprint => _record.IsReprint;
    public DateTime SubmittedAtUtc => _record.SubmittedAtUtc ?? DateTime.MinValue;
    public DateTime FirstSeenSort => _record.FirstSeenUtc;
    public DateTime EndedSort => _record.EndedAtUtc ?? DateTime.MinValue;
    public string DocumentName => _record.DocumentName;
    public string TemplateName => _record.TemplateName;
    public string DocumentSort => string.IsNullOrWhiteSpace(_record.TemplateName)
        ? _record.DocumentName
        : _record.TemplateName;
    public string Notes => _record.Notes;
    public string ErrorMessage => _record.ErrorMessage;

    public string DocumentNameDisplay =>
        !string.IsNullOrWhiteSpace(_record.TemplateName)
            ? _record.TemplateName
            : string.IsNullOrWhiteSpace(_record.DocumentName) ? "（未命名文档）" : _record.DocumentName;

    public string DocumentTooltip
    {
        get
        {
            var templateLine = string.IsNullOrWhiteSpace(_record.TemplateName)
                ? string.Empty
                : $"标签模板：{_record.TemplateName}\n";
            return $"{templateLine}文档：{_record.DocumentName}\n打印机：{_record.PrinterName}\n" +
                   $"用户：{(string.IsNullOrWhiteSpace(_record.UserName) ? "—" : _record.UserName)}";
        }
    }

    public string StatusText => DisplayText.State(_record.Status) + (_record.IsReprint ? "（补打）" : string.Empty);

    public Brush StatusBackground => UiPalette.Status(_record.Status).Background;
    public Brush StatusForeground => UiPalette.Status(_record.Status).Foreground;

    public string QuantityText
    {
        get
        {
            var tag = DisplayText.QuantityShortTag(_record.QuantityConfidence);
            return tag.Length == 0
                ? _record.RegisteredQuantity.ToString()
                : $"{_record.RegisteredQuantity}（{tag}）";
        }
    }

    public string QuantityConfidenceLabel => DisplayText.QuantityConfidenceLabel(_record.QuantityConfidence);
    public string QuantitySourceLabel => DisplayText.QuantitySourceLabel(_record.QuantitySource);
    public string QuantityDetail => $"{DisplayText.QuantitySourceLabel(_record.QuantitySource)} · " +
                                    $"{DisplayText.QuantityConfidenceLabel(_record.QuantityConfidence)}";
    public bool QuantityNeedsConfirm => _record.QuantityConfidence != QuantityConfidence.Confirmed || _record.NeedsReview;

    public string SubmittedDisplay => FormatLocal(_record.SubmittedAtUtc);
    public string StartedDisplay => FormatLocalMinutes(_record.FirstSeenUtc);
    public string EndedDisplay => FormatLocalMinutes(_record.EndedAtUtc ?? _record.DisappearedAtUtc);
    public string ErrorMessageDisplay => string.IsNullOrWhiteSpace(_record.ErrorMessage) ? "—" : _record.ErrorMessage;
    public string NotesDisplay => string.IsNullOrWhiteSpace(_record.Notes) ? "—" : _record.Notes;
    public string CategorySourceLabel => DisplayText.CategorySourceLabel(_record.CategorySource);
    public string SourceLabel => DisplayText.JobRecordSourceLabel(_record.Source);
    public string MachineName => _record.MachineName;
    public string DriverName => _record.DriverName;
    public string PortName => _record.PortName;
    public string ErrorReason => _record.ErrorMessage;
    public string StatusLabel => StatusText;
    public string ReprintDisplay => !_record.IsReprint
        ? string.Empty
        : _originalJobId.HasValue ? _originalJobId.Value.ToString() : "补打";

    private static string FormatLocal(DateTime? utc)
    {
        if (!utc.HasValue)
        {
            return "—";
        }

        return DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    }

    private static string FormatLocalMinutes(DateTime? utc)
    {
        if (!utc.HasValue)
        {
            return "—";
        }

        return DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class EventRow
{
    public EventRow(PrintEventRecord record)
    {
        Record = record;
    }

    public PrintEventRecord Record { get; }
    public long Id => Record.Id;
    public DateTime EventTimeSort => Record.EventTimeUtc;
    public string EventTimeDisplay =>
        DateTime.SpecifyKind(Record.EventTimeUtc, DateTimeKind.Utc).ToLocalTime().ToString("yy-MM-dd HH:mm:ss");
    public string PrinterName => Record.PrinterName;
    public string DocumentNameDisplay => string.IsNullOrWhiteSpace(Record.DocumentName) ? "—" : Record.DocumentName;
    public string JobIdDisplay => Record.JobId?.ToString() ?? "—";
    public string EventTypeText => DisplayText.EventType(Record.EventType);
    public string ErrorDescriptionDisplay => string.IsNullOrWhiteSpace(Record.ErrorDescription) ? "—" : Record.ErrorDescription;
    public string PagesDisplay => Record.Pages?.ToString() ?? "—";
    public string SourceDisplay => DisplayText.EventSourceLabel(Record.Source);
    public string NotesDisplay => string.IsNullOrWhiteSpace(Record.Notes) ? "—" : Record.Notes;
    public bool IsAnomaly => Record.IsAnomaly;
    public Brush EventTypeBackground => UiPalette.Event(Record.EventType).Background;
    public Brush EventTypeForeground => UiPalette.Event(Record.EventType).Foreground;
}

public sealed class PrinterChoiceRow : INotifyPropertyChanged
{
    private bool _isSelected;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; init; } = string.Empty;
    public string PortName { get; init; } = string.Empty;
    public string StatusSummary { get; init; } = string.Empty;
    public bool IsDefault { get; init; }
    public bool IsPendingMissing { get; init; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "（未知打印机）" : Name;
    public string MetaText =>
        (IsDefault ? "默认 · " : string.Empty) +
        (string.IsNullOrWhiteSpace(PortName) ? string.Empty : $"端口 {PortName} · ") +
        (IsPendingMissing ? "当前未发现（可能离线/已删除），保留监控选择" : StatusSummary);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }
}

public sealed class CategoryRuleRow : INotifyPropertyChanged
{
    private string _category = string.Empty;
    private string _keyword = string.Empty;
    private string _priorityText = "100";
    private bool _enabled = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    public long Id { get; set; }
    public DateTime CreatedAtUtc { get; set; }

    public string Category
    {
        get => _category;
        set
        {
            _category = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Category)));
        }
    }

    public string Keyword
    {
        get => _keyword;
        set
        {
            _keyword = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Keyword)));
        }
    }

    public string PriorityText
    {
        get => _priorityText;
        set
        {
            _priorityText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PriorityText)));
        }
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
        }
    }
}

public sealed class StatusChoice
{
    public JobLifecycleState? Value { get; init; }
    public string Label { get; init; } = string.Empty;
}

public sealed class EventTypeChoice
{
    public PrintEventType? Value { get; init; }
    public string Label { get; init; } = string.Empty;
}

public sealed class AuditRow
{
    public string TimeDisplay => DateTime.SpecifyKind(Record.OperatedAtUtc, DateTimeKind.Utc).ToLocalTime()
        .ToString("yyyy-MM-dd HH:mm:ss");
    public string OperatorName => Record.OperatorName;
    public string FieldName => Record.FieldName;
    public string OldValue => string.IsNullOrWhiteSpace(Record.OldValue) ? "—" : Record.OldValue;
    public string NewValue => string.IsNullOrWhiteSpace(Record.NewValue) ? "—" : Record.NewValue;
    public string Notes => string.IsNullOrWhiteSpace(Record.Notes) ? "—" : Record.Notes;
    public AuditLogRecord Record { get; }

    public AuditRow(AuditLogRecord record)
    {
        Record = record;
    }
}

public sealed class AuditEventRow
{
    public PrintEventRecord Record { get; }
    public AuditEventRow(PrintEventRecord record) => Record = record;
    public string TimeDisplay => DateTime.SpecifyKind(Record.EventTimeUtc, DateTimeKind.Utc).ToLocalTime()
        .ToString("yyyy-MM-dd HH:mm:ss");
    public string EventTypeText => DisplayText.EventType(Record.EventType);
    public string Notes => string.IsNullOrWhiteSpace(Record.Notes) ? "—" : Record.Notes;
    public string ErrorDescription => string.IsNullOrWhiteSpace(Record.ErrorDescription) ? "—" : Record.ErrorDescription;
}
