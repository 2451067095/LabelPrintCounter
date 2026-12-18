using LabelPrintCounter.Windows.Office;
using Microsoft.Win32;

namespace LabelPrintCounter.Windows.WpsBridge;

/// <summary>
/// WPS 模板识别桥接的组合入口：启动本机回环服务、安装/更新内置 WPS 加载项并提供诊断状态。
/// 加载项只在当前用户 WPS 配置目录内读写；安装后需要重启 WPS 才生效。
/// </summary>
public sealed class WpsBridgeService : IDisposable
{
    private readonly OfficeContextTracker _tracker;
    private readonly Action<string>? _log;
    private readonly string? _jsAddonsDirectory;
    private readonly bool? _forceWpsDetected;
    private readonly object _gate = new();
    private WpsBridgeServer? _server;
    private WpsAddinInstallResult? _installResult;
    private bool _wpsDetected;
    private bool _started;
    private bool _disposed;
    private string _serverError = string.Empty;

    public WpsBridgeService(
        OfficeContextTracker tracker,
        Action<string>? log = null,
        string? jsAddonsDirectory = null,
        bool? forceWpsDetected = null)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
        _log = log;
        _jsAddonsDirectory = jsAddonsDirectory;
        _forceWpsDetected = forceWpsDetected;
    }

    public void Start(int preferredPort = WpsBridgeServer.DefaultPort)
    {
        lock (_gate)
        {
            if (_started || _disposed)
            {
                return;
            }

            _started = true;
        }

        try
        {
            var server = new WpsBridgeServer(_tracker);
            server.Start(preferredPort);
            _server = server;
            lock (_gate)
            {
                _serverError = string.Empty;
            }

            _wpsDetected = _forceWpsDetected ?? IsWpsAvailable();
            if (!_wpsDetected)
            {
                _log?.Invoke("未检测到 WPS，跳过 WPS 模板识别桥接安装。");
                return;
            }

            InstallAddin();
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _serverError = ex.Message;
            }

            _log?.Invoke("WPS 模板识别桥接启动失败：" + ex.Message);
        }
    }

    public WpsAddinInstallResult ReinstallAddin()
    {
        if (_server is null)
        {
            return new WpsAddinInstallResult(
                false,
                false,
                "WPS 桥接服务未启动，无法安装加载项。",
                _installResult?.AddinDirectory ?? string.Empty,
                _installResult?.PublishXmlPath ?? string.Empty);
        }

        _wpsDetected = _forceWpsDetected ?? IsWpsAvailable();
        if (!_wpsDetected)
        {
            return new WpsAddinInstallResult(
                false,
                false,
                "未检测到 WPS，未安装桥接加载项。",
                _installResult?.AddinDirectory ?? string.Empty,
                _installResult?.PublishXmlPath ?? string.Empty);
        }

        return InstallAddin();
    }

    public WpsBridgeStatus GetStatus()
    {
        WpsBridgeServerStatus serverStatus;
        WpsAddinInstallResult? install;
        bool wpsDetected;
        string serverError;
        lock (_gate)
        {
            serverStatus = _server?.GetStatus()
                           ?? new WpsBridgeServerStatus(false, 0, 0, null, string.Empty, string.Empty, string.Empty);
            install = _installResult;
            wpsDetected = _wpsDetected;
            serverError = string.IsNullOrWhiteSpace(serverStatus.LastError)
                ? _serverError
                : serverStatus.LastError;
        }

        var addinInstalled = install is { Success: true }
                             && Directory.Exists(install.AddinDirectory)
                             && File.Exists(install.PublishXmlPath);
        return new WpsBridgeStatus(
            IsRunning: serverStatus.IsRunning,
            Port: serverStatus.Port,
            WpsDetected: wpsDetected,
            AddinInstalled: addinInstalled,
            AddinChanged: install?.Changed ?? false,
            AddinMessage: install?.Message ?? string.Empty,
            AddinDirectory: install?.AddinDirectory ?? string.Empty,
            PublishXmlPath: install?.PublishXmlPath ?? string.Empty,
            ContextsReceived: serverStatus.ContextsReceived,
            LastContextAtUtc: serverStatus.LastContextAtUtc,
            LastWorkbookName: serverStatus.LastWorkbookName,
            LastSheetName: serverStatus.LastSheetName,
            ServerError: serverError);
    }

    public void Dispose()
    {
        WpsBridgeServer? server;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            server = _server;
            _server = null;
        }

        server?.Dispose();
    }

    private WpsAddinInstallResult InstallAddin()
    {
        var server = _server;
        if (server is null)
        {
            return new WpsAddinInstallResult(
                false,
                false,
                "WPS 桥接服务未启动。",
                string.Empty,
                string.Empty);
        }

        var root = string.IsNullOrWhiteSpace(_jsAddonsDirectory)
            ? WpsAddinInstaller.DefaultJsAddonsDirectory
            : _jsAddonsDirectory;
        var result = WpsAddinInstaller.Install(server.Port, root);
        lock (_gate)
        {
            _installResult = result;
            _wpsDetected = true;
        }

        _log?.Invoke(
            $"WPS 模板识别桥接：{result.Message}（本机端口 {server.Port}；" +
            $"{(result.Success ? result.AddinDirectory : "安装未完成")}）");
        return result;
    }

    private static bool IsWpsAvailable()
    {
        try
        {
            if (OfficeInstallationProbe.IsWpsInstalled())
            {
                return true;
            }
        }
        catch
        {
        }

        try
        {
            using var currentUser = Registry.CurrentUser.OpenSubKey(@"Software\Classes\KET.Application");
            if (currentUser is not null)
            {
                return true;
            }

            using var machine = Registry.ClassesRoot.OpenSubKey("KET.Application");
            if (machine is not null)
            {
                return true;
            }
        }
        catch
        {
            // 注册表不可用时继续按目录判断。
        }

        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (Directory.Exists(Path.Combine(appData, "kingsoft", "wps")))
            {
                return true;
            }

            if (Directory.Exists(Path.Combine(localAppData, "kingsoft", "wps")))
            {
                return true;
            }
        }
        catch
        {
        }

        return false;
    }
}
