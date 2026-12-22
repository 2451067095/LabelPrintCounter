using Microsoft.Win32;

namespace LabelPrintCounter.Windows.Services;

/// <summary>
/// 管理开机自启：
/// 1) 首选 HKCU\Software\Microsoft\Windows\CurrentVersion\Run（任务管理器启动页可见）；
/// 2) 若安全软件/策略阻止写注册表，退回到“启动”文件夹快捷方式，保证关窗退出后下次开机仍能自动监控；
/// 3) 关闭自启时同时清理两处，避免重复启动。
/// </summary>
public sealed class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "标签打印记数";
    private const string LegacyValueName = "LabelPrintCounter";
    private const string ShortcutName = "标签打印记数.lnk";
    private const string LegacyShortcutName = "LabelPrintCounter.lnk";
    private const string ScriptName = "标签打印记数.vbs";
    private readonly string _additionalArguments;

    public StartupService(string? additionalArguments = null)
    {
        _additionalArguments = additionalArguments ?? string.Empty;
    }

    public bool TrySetEnabled(bool enabled, out string message)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            message = "无法确定当前程序路径，开机自启未设置。";
            return false;
        }

        var arguments = string.IsNullOrWhiteSpace(_additionalArguments)
            ? "--minimized"
            : "--minimized " + _additionalArguments;

        if (!enabled)
        {
            var runRemoved = TryDeleteRunValues(out var runDeleteError);
            var shortcutRemoved = TryDeleteStartupShortcuts(out var shortcutDeleteError);
            if (runRemoved && shortcutRemoved)
            {
                message = "已取消开机自启。";
                return true;
            }

            message = "取消开机自启失败：" + FirstError(runDeleteError, shortcutDeleteError);
            return false;
        }

        var runSaved = TryWriteRunValue(exePath, arguments, out var runError);
        if (runSaved)
        {
            // 注册表方式成功后清理兜底快捷方式，避免重复启动。
            TryDeleteStartupShortcuts(out _);
            message = "已设置开机自启（注册表 Run）。";
            return true;
        }

        var shortcutSaved = TryCreateStartupShortcut(exePath, arguments, out var shortcutError);
        if (shortcutSaved)
        {
            message = "已通过“启动”文件夹设置开机自启（注册表写入受限：" + runError + "）。";
            return true;
        }

        // 少数安全软件会拦截程序创建 .lnk；退回到“启动”文件夹里的隐藏启动脚本。
        // WSH 以 0 窗口运行 exe，不弹控制台，不依赖注册表/快捷方式 COM。
        var scriptSaved = TryCreateStartupScript(exePath, arguments, out var scriptError);
        if (scriptSaved)
        {
            message = "已通过“启动”文件夹启动脚本设置开机自启（注册表：" + runError + "；快捷方式：" + shortcutError + "）。";
            return true;
        }

        message = "设置开机自启失败：注册表：" + runError + "；启动文件夹快捷方式：" + shortcutError + "；启动脚本：" + scriptError;
        return false;
    }

    private static bool TryWriteRunValue(string exePath, string arguments, out string error)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ??
                            Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null)
            {
                error = "无法打开注册表自启项。";
                return false;
            }

            // 清理旧版英文启动项名称，确保任务管理器“启动”页显示中文软件名。
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            key.SetValue(ValueName, $"\"{exePath}\" {arguments}", RegistryValueKind.String);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryDeleteRunValues(out string error)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null)
            {
                error = string.Empty;
                return true;
            }

            key.DeleteValue(ValueName, throwOnMissingValue: false);
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            if (key.GetValueNames().Any(n => n.Equals(ValueName, StringComparison.OrdinalIgnoreCase) ||
                                              n.Equals(LegacyValueName, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("自启项仍存在。");
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>用 WScript.Shell 创建“启动”文件夹快捷方式；不依赖注册表写权限。</summary>
    private static bool TryCreateStartupShortcut(string exePath, string arguments, out string error)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            var folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (string.IsNullOrWhiteSpace(folder))
            {
                error = "无法定位当前用户的启动文件夹。";
                return false;
            }

            Directory.CreateDirectory(folder);
            var shortcutPath = Path.Combine(folder, ShortcutName);
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                error = "系统未提供 WScript.Shell，无法创建快捷方式。";
                return false;
            }

            shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                error = "无法创建 WScript.Shell。";
                return false;
            }

            dynamic dynamicShell = shell;
            shortcut = dynamicShell.CreateShortcut(shortcutPath);
            dynamic link = shortcut;
            link.TargetPath = exePath;
            link.Arguments = arguments;
            link.WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty;
            link.Description = "标签打印记数 - 开机自动监控并记录打印任务";
            link.IconLocation = exePath + ",0";
            link.Save();

            // 清理旧版英文快捷方式与兜底脚本，避免重复启动。
            TryDeleteShortcutFile(Path.Combine(folder, LegacyShortcutName));
            TryDeleteShortcutFile(Path.Combine(folder, ScriptName));
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            ReleaseComObject(shortcut);
            ReleaseComObject(shell);
        }
    }

    private static bool TryDeleteStartupShortcuts(out string error)
    {
        try
        {
            var folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (string.IsNullOrWhiteSpace(folder))
            {
                error = "无法验证启动文件夹。";
                return false;
            }

            foreach (var name in new[] { ShortcutName, LegacyShortcutName, ScriptName })
            {
                var path = Path.Combine(folder, name);
                File.Delete(path);
                if (File.Exists(path)) throw new IOException("启动文件仍存在：" + name);
            }
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void TryDeleteShortcutFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    /// <summary>启动文件夹快捷方式被拦截时的兜底：生成隐藏运行的 VBScript。</summary>
    private static bool TryCreateStartupScript(string exePath, string arguments, out string error)
    {
        try
        {
            var folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (string.IsNullOrWhiteSpace(folder))
            {
                error = "无法定位当前用户的启动文件夹。";
                return false;
            }

            Directory.CreateDirectory(folder);
            var commandLine = $"\"{exePath}\" {arguments}";
            var escaped = commandLine.Replace("\"", "\"\"");
            var content =
                "Set sh = CreateObject(\"WScript.Shell\")\r\n" +
                "sh.Run \"" + escaped + "\", 0, False\r\n";
            var scriptPath = Path.Combine(folder, ScriptName);
            // WSH 读取 Unicode 脚本时按 UTF-16 LE + BOM 解析，避免中文路径乱码。
            File.WriteAllText(scriptPath, content, new System.Text.UnicodeEncoding(bigEndian: false, byteOrderMark: true));
            // 已有快捷方式时移除，避免开机重复启动。
            TryDeleteShortcutFile(Path.Combine(folder, ShortcutName));
            TryDeleteShortcutFile(Path.Combine(folder, LegacyShortcutName));
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string FirstError(string first, string second)
    {
        if (!string.IsNullOrWhiteSpace(first))
        {
            return first;
        }

        return string.IsNullOrWhiteSpace(second) ? "未知错误" : second;
    }

    private static void ReleaseComObject(object? value)
    {
        try
        {
            if (value is not null && System.Runtime.InteropServices.Marshal.IsComObject(value))
            {
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(value);
            }
        }
        catch
        {
        }
    }
}
