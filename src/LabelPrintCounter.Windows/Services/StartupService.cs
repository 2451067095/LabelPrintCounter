using Microsoft.Win32;

namespace LabelPrintCounter.Windows.Services;

/// <summary>通过 HKCU\Software\Microsoft\Windows\CurrentVersion\Run 管理开机自启。</summary>
public sealed class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "标签打印记数";
    private const string LegacyValueName = "LabelPrintCounter";
    private readonly string _additionalArguments;

    public StartupService(string? additionalArguments = null)
    {
        _additionalArguments = additionalArguments ?? string.Empty;
    }

    public bool TrySetEnabled(bool enabled, out string message)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ??
                            Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null)
            {
                message = "无法打开注册表自启项。";
                return false;
            }

            if (enabled)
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
                // 清理旧版英文启动项名称，确保任务管理器“启动”页显示中文软件名。
                key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
                key.SetValue(ValueName, $"\"{exePath}\" {arguments}", RegistryValueKind.String);
                message = "已设置开机自启。";
                return true;
            }

            key.DeleteValue(ValueName, throwOnMissingValue: false);
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            message = "已取消开机自启。";
            return true;
        }
        catch (Exception ex)
        {
            message = "设置开机自启失败：" + ex.Message;
            return false;
        }
    }
}
