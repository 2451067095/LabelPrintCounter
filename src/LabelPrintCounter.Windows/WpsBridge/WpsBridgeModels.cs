namespace LabelPrintCounter.Windows.WpsBridge;

/// <summary>WPS 桥接加载项安装结果。</summary>
public sealed record WpsAddinInstallResult(
    bool Success,
    bool Changed,
    string Message,
    string AddinDirectory,
    string PublishXmlPath);

/// <summary>WPS 加载项上报的活动工作簿/工作表。</summary>
public sealed record WpsBridgeContextMessage(
    string? BridgeId,
    string? WorkbookName,
    string? WorkbookFullName,
    string? SheetName,
    string[]? SelectedSheets = null);

/// <summary>WPS 回环 HTTP 服务状态。</summary>
public sealed record WpsBridgeServerStatus(
    bool IsRunning,
    int Port,
    int ContextsReceived,
    DateTime? LastContextAtUtc,
    string LastWorkbookName,
    string LastSheetName,
    string LastError);

/// <summary>设置页展示的 WPS 桥接综合状态。</summary>
public sealed record WpsBridgeStatus(
    bool IsRunning,
    int Port,
    bool WpsDetected,
    bool AddinInstalled,
    bool AddinChanged,
    string AddinMessage,
    string AddinDirectory,
    string PublishXmlPath,
    int ContextsReceived,
    DateTime? LastContextAtUtc,
    string LastWorkbookName,
    string LastSheetName,
    string ServerError);
