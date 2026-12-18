using System.Diagnostics;
using Microsoft.Win32;

namespace LabelPrintCounter.Windows.Office;

/// <summary>当前电脑上 WPS / Microsoft Excel 的安装信息。</summary>
public sealed record OfficeInstallationInfo(
    bool WpsInstalled,
    string WpsExecutablePath,
    string WpsVersion,
    bool ExcelInstalled,
    string ExcelExecutablePath,
    string ExcelVersion);

/// <summary>
/// 检测 WPS 与 Microsoft Excel 的安装情况（只读注册表/文件系统，不启动 Office）。
/// 注意：WPS 会把自己注册为 Excel.Application，因此不能只凭 ProgID 判断 Microsoft Excel 已安装。
/// </summary>
public static class OfficeInstallationProbe
{
    private const string WpsCommonKey = @"Software\Kingsoft\Office\6.0\Common";

    public static OfficeInstallationInfo Detect()
    {
        var wps = DetectWps();
        var excel = DetectExcel();
        return new OfficeInstallationInfo(
            wps.Installed,
            wps.ExecutablePath,
            wps.Version,
            excel.Installed,
            excel.ExecutablePath,
            excel.Version);
    }

    public static bool IsWpsInstalled() => DetectWps().Installed;

    public static string? FindWpsExecutable()
    {
        var wps = DetectWps();
        return wps.Installed && !string.IsNullOrWhiteSpace(wps.ExecutablePath) ? wps.ExecutablePath : null;
    }

    private static (bool Installed, string ExecutablePath, string Version) DetectWps()
    {
        var candidates = new List<string>();

        try
        {
            using var currentUser = Registry.CurrentUser.OpenSubKey(WpsCommonKey);
            if (currentUser is not null)
            {
                AddWpsInstallRootCandidate(candidates, currentUser.GetValue("InstallRoot") as string);
            }

            using var machine = Registry.LocalMachine.OpenSubKey(WpsCommonKey);
            if (machine is not null)
            {
                AddWpsInstallRootCandidate(candidates, machine.GetValue("InstallRoot") as string);
            }

            using var machine32 = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Kingsoft\Office\6.0\Common");
            if (machine32 is not null)
            {
                AddWpsInstallRootCandidate(candidates, machine32.GetValue("InstallRoot") as string);
            }
        }
        catch
        {
            // 注册表读取失败时继续尝试文件路径与 COM 注册信息。
        }

        foreach (var progId in new[] { "KET.Application", "KET.Application.9", "Excel.Application", "Excel.Application.12", "Excel.Application.11" })
        {
            var executable = GetComServerExecutable(progId);
            if (LooksLikeWps(executable))
            {
                candidates.Add(executable!);
            }
        }

        foreach (var appPath in new[] { "wps.exe", "et.exe" })
        {
            var executable = ReadAppPath(appPath);
            if (File.Exists(executable))
            {
                candidates.Add(executable);
            }
        }

        AddStandardWpsCandidates(candidates);

        var path = candidates.FirstOrDefault(File.Exists);
        if (path is null)
        {
            var hasWpsMarker = HasKey(@"Software\Classes\KET.Application")
                               || Directory.Exists(Path.Combine(
                                   Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                   "kingsoft",
                                   "wps"));
            return (hasWpsMarker, string.Empty, string.Empty);
        }

        return (true, path, GetVersion(path));
    }

    private static (bool Installed, string ExecutablePath, string Version) DetectExcel()
    {
        var candidates = new List<string>();

        foreach (var appPath in new[] { "excel.exe" })
        {
            var executable = ReadAppPath(appPath);
            if (File.Exists(executable))
            {
                candidates.Add(executable);
            }
        }

        foreach (var progId in new[] { "Excel.Application", "Excel.Application.12", "Excel.Application.11" })
        {
            var executable = GetComServerExecutable(progId);
            if (!string.IsNullOrWhiteSpace(executable)
                && File.Exists(executable)
                && !LooksLikeWps(executable))
            {
                candidates.Add(executable);
            }
        }

        var path = candidates
            .Where(File.Exists)
            .FirstOrDefault(candidate => string.Equals(Path.GetFileName(candidate), "EXCEL.EXE", StringComparison.OrdinalIgnoreCase));
        return path is null ? (false, string.Empty, string.Empty) : (true, path, GetVersion(path));
    }

    private static void AddWpsInstallRootCandidate(List<string> candidates, string? installRoot)
    {
        if (string.IsNullOrWhiteSpace(installRoot))
        {
            return;
        }

        var root = installRoot.Trim().Trim('"');
        candidates.Add(Path.Combine(root, "office6", "wps.exe"));
        candidates.Add(Path.Combine(root, "office6", "et.exe"));
    }

    private static void AddStandardWpsCandidates(List<string> candidates)
    {
        try
        {
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            };
            foreach (var basePath in roots.Where(path => !string.IsNullOrWhiteSpace(path)))
            {
                foreach (var relative in new[] { "Kingsoft\\WPS Office", "WPS Office" })
                {
                    var directory = Path.Combine(basePath, relative);
                    if (!Directory.Exists(directory))
                    {
                        continue;
                    }

                    foreach (var versionDirectory in Directory.EnumerateDirectories(directory))
                    {
                        candidates.Add(Path.Combine(versionDirectory, "office6", "wps.exe"));
                        candidates.Add(Path.Combine(versionDirectory, "office6", "et.exe"));
                    }

                    candidates.Add(Path.Combine(directory, "office6", "wps.exe"));
                    candidates.Add(Path.Combine(directory, "office6", "et.exe"));
                }
            }
        }
        catch
        {
            // 仅作为兜底探测，忽略文件系统异常。
        }
    }

    private static string ReadAppPath(string executableName)
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var prefix in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\" })
            {
                try
                {
                    using var key = hive.OpenSubKey(prefix + executableName);
                    var value = key?.GetValue(null) as string ?? key?.GetValue("Path") as string;
                    var path = ExtractExecutablePath(value);
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        return path;
                    }
                }
                catch
                {
                }
            }
        }

        return string.Empty;
    }

    private static string? GetComServerExecutable(string progId)
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var progIdKey = hive.OpenSubKey(@"Software\Classes\" + progId);
                if (progIdKey is null)
                {
                    continue;
                }

                var clsid = progIdKey.GetValue(null) as string;
                using var curVer = progIdKey.OpenSubKey("CurVer");
                var curVerProgId = curVer?.GetValue(null) as string;
                if (!string.IsNullOrWhiteSpace(curVerProgId))
                {
                    using var resolved = hive.OpenSubKey(@"Software\Classes\" + curVerProgId);
                    clsid = resolved?.GetValue(null) as string ?? clsid;
                }

                if (string.IsNullOrWhiteSpace(clsid))
                {
                    continue;
                }

                using var serverKey = hive.OpenSubKey(
                    $@"Software\Classes\CLSID\{clsid}\LocalServer32");
                var command = serverKey?.GetValue(null) as string;
                var executable = ExtractExecutablePath(command);
                if (!string.IsNullOrWhiteSpace(executable))
                {
                    return executable;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static bool LooksLikeWps(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        var fileName = Path.GetFileName(executablePath);
        return string.Equals(fileName, "wps.exe", StringComparison.OrdinalIgnoreCase)
               || string.Equals(fileName, "et.exe", StringComparison.OrdinalIgnoreCase)
               || executablePath.Contains("Kingsoft", StringComparison.OrdinalIgnoreCase)
               || executablePath.Contains("WPS Office", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractExecutablePath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return string.Empty;
        }

        var expanded = Environment.ExpandEnvironmentVariables(command.Trim());
        if (expanded.StartsWith('"'))
        {
            var closing = expanded.IndexOf('"', 1);
            if (closing > 1)
            {
                return expanded[1..closing];
            }
        }

        var space = expanded.IndexOf(' ');
        return space > 0 ? expanded[..space] : expanded;
    }

    private static string GetVersion(string executablePath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executablePath);
            return info.ProductVersion ?? info.FileVersion ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool HasKey(string subKey)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKey);
            if (key is not null)
            {
                return true;
            }

            using var machine = Registry.LocalMachine.OpenSubKey(subKey);
            return machine is not null;
        }
        catch
        {
            return false;
        }
    }
}
