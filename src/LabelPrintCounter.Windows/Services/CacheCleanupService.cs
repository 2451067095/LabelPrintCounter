using System.Diagnostics;
using System.Reflection;

namespace LabelPrintCounter.Windows.Services;

/// <summary>一次自动清理的结果。</summary>
public sealed class CacheCleanupResult
{
    public int RetentionDays { get; init; }
    public int LogFilesDeleted { get; init; }
    public int CacheDirectoriesDeleted { get; init; }
    public long BytesFreed { get; init; }
    public int Errors { get; init; }

    /// <summary>保留天数设为 0 时关闭清理。</summary>
    public bool Disabled => RetentionDays <= 0;

    public int TotalItemsDeleted => LogFilesDeleted + CacheDirectoriesDeleted;
}

/// <summary>
/// 清理“缓存型”文件，避免长期运行占满磁盘：
/// 1) logs 目录下按日轮转的 app-*.log 归档（当前 app.log 永不删除）；
/// 2) .NET 单文件发布时解压到 %TEMP%\.net\LabelPrintCounter\&lt;bundle&gt; 的旧原生库缓存目录。
/// 不触碰 print_jobs / print_events / audit_log 等业务历史数据，也不触碰导出目录。
/// </summary>
public sealed class CacheCleanupService
{
    private readonly string _logDirectory;
    private readonly string? _extractionAppRoot;
    private readonly string? _currentExtractionDirectory;

    /// <summary>生产环境构造：自动定位当前进程的单文件解压缓存目录。</summary>
    public CacheCleanupService(string logDirectory)
    {
        _logDirectory = logDirectory;
        var extraction = ResolveExtractionCache();
        _extractionAppRoot = extraction.AppRoot;
        _currentExtractionDirectory = extraction.CurrentDirectory;
    }

    /// <summary>测试/自定义目录构造。currentExtractionDirectory 必须排除在当前运行中的解压目录。</summary>
    public CacheCleanupService(
        string logDirectory,
        string? extractionAppRoot,
        string? currentExtractionDirectory)
    {
        _logDirectory = logDirectory;
        _extractionAppRoot = extractionAppRoot;
        _currentExtractionDirectory = currentExtractionDirectory;
    }

    /// <summary>
    /// 删除超过保留期的日志归档和解压缓存。现在时间可注入以便测试。
    /// 任何单个文件/目录删除失败都只计入 Errors，不抛出，不影响主流程。
    /// </summary>
    public CacheCleanupResult Cleanup(int retentionDays, DateTime? nowUtc = null)
    {
        retentionDays = Math.Clamp(retentionDays, 0, 365);
        if (retentionDays == 0)
        {
            return new CacheCleanupResult { RetentionDays = 0 };
        }

        var now = nowUtc ?? DateTime.UtcNow;
        if (now.Kind == DateTimeKind.Local)
        {
            now = now.ToUniversalTime();
        }

        var cutoff = now.AddDays(-retentionDays);
        var logFilesDeleted = 0;
        var cacheDirectoriesDeleted = 0;
        var errors = 0;
        long bytesFreed = 0;

        CleanupLogArchives(cutoff, ref logFilesDeleted, ref bytesFreed, ref errors);
        CleanupExtractionCache(cutoff, ref cacheDirectoriesDeleted, ref bytesFreed, ref errors);
        CleanupDiagnosticsTemp(cutoff, ref cacheDirectoriesDeleted, ref bytesFreed, ref errors);

        return new CacheCleanupResult
        {
            RetentionDays = retentionDays,
            LogFilesDeleted = logFilesDeleted,
            CacheDirectoriesDeleted = cacheDirectoriesDeleted,
            BytesFreed = bytesFreed,
            Errors = errors,
        };
    }

    /// <summary>
    /// “清除运行缓存”按钮使用：不等待保留期，立即删除所有日志归档（app-*.log / stats-*.log）、
    /// 旧单文件解压缓存与诊断临时目录；保留当前活动的 app.log、stats.log 与全部业务数据。
    /// </summary>
    public CacheCleanupResult ClearAllArchives()
    {
        var logFilesDeleted = 0;
        var cacheDirectoriesDeleted = 0;
        var errors = 0;
        long bytesFreed = 0;
        CleanupLogArchives(DateTime.MaxValue, ref logFilesDeleted, ref bytesFreed, ref errors, force: true);
        CleanupExtractionCache(DateTime.MaxValue, ref cacheDirectoriesDeleted, ref bytesFreed, ref errors, force: true);
        CleanupDiagnosticsTemp(DateTime.MaxValue, ref cacheDirectoriesDeleted, ref bytesFreed, ref errors, force: true);
        return new CacheCleanupResult
        {
            RetentionDays = 0,
            LogFilesDeleted = logFilesDeleted,
            CacheDirectoriesDeleted = cacheDirectoriesDeleted,
            BytesFreed = bytesFreed,
            Errors = errors,
        };
    }

    private void CleanupLogArchives(DateTime cutoffUtc, ref int deleted, ref long bytesFreed, ref int errors, bool force = false)
    {
        try
        {
            if (!Directory.Exists(_logDirectory))
            {
                return;
            }

            // 只处理按日轮转的归档 app-YYYYMMDD*.log / stats-YYYYMMDD*.log；当前活动日志不在此模式内。
            var archives = Directory.EnumerateFiles(_logDirectory, "app-*.log", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateFiles(_logDirectory, "stats-*.log", SearchOption.TopDirectoryOnly))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var file in archives)
            {
                try
                {
                    var info = new FileInfo(file);
                    if (!force && info.LastWriteTimeUtc >= cutoffUtc)
                    {
                        continue;
                    }

                    var length = info.Length;
                    info.Delete();
                    deleted++;
                    bytesFreed += length;
                }
                catch
                {
                    errors++;
                }
            }
        }
        catch
        {
            errors++;
        }
    }

    private void CleanupExtractionCache(DateTime cutoffUtc, ref int deleted, ref long bytesFreed, ref int errors, bool force = false)
    {
        if (string.IsNullOrWhiteSpace(_extractionAppRoot) ||
            !Directory.Exists(_extractionAppRoot))
        {
            return;
        }

        // 无法识别当前正在使用的解压目录时宁可不清理，避免误删运行中的原生库。
        if (string.IsNullOrWhiteSpace(_currentExtractionDirectory))
        {
            return;
        }

        string currentFull;
        try
        {
            currentFull = TrimEndSeparators(Path.GetFullPath(_currentExtractionDirectory));
        }
        catch
        {
            return;
        }

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_extractionAppRoot, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var full = TrimEndSeparators(Path.GetFullPath(directory));
                    if (string.Equals(full, currentFull, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    // 解压目录只应含可重建的程序文件。遇到 data、未知子目录、数据库或用户文件就跳过。
                    if (Directory.EnumerateDirectories(full).Any() ||
                        !File.Exists(Path.Combine(full, "e_sqlite3.dll")) ||
                        Directory.EnumerateFiles(full).Any(path =>
                            !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(Path.GetFileName(path), "标签打印记数.exe", StringComparison.OrdinalIgnoreCase)))
                        continue;

                    if (!force && GetNewestWriteTimeUtc(full) >= cutoffUtc)
                    {
                        continue;
                    }

                    var size = GetDirectorySize(full);
                    Directory.Delete(full, recursive: true);
                    deleted++;
                    bytesFreed += size;
                }
                catch
                {
                    errors++;
                }
            }
        }
        catch
        {
            errors++;
        }
    }

    private void CleanupDiagnosticsTemp(DateTime cutoffUtc, ref int deleted, ref long bytesFreed, ref int errors, bool force = false)
    {
        try
        {
            // 诊断导出在数据目录\diagnostics 下临时构建；正常会自行清理，异常退出残留时由缓存清理兜底。
            var dataDirectory = Path.GetDirectoryName(TrimEndSeparators(_logDirectory));
            if (string.IsNullOrWhiteSpace(dataDirectory))
            {
                return;
            }

            var diagnosticsRoot = Path.Combine(dataDirectory, "diagnostics");
            if (!Directory.Exists(diagnosticsRoot))
            {
                return;
            }

            foreach (var directory in Directory.EnumerateDirectories(diagnosticsRoot, "build-*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (!force && GetNewestWriteTimeUtc(directory) >= cutoffUtc)
                    {
                        continue;
                    }

                    var size = GetDirectorySize(directory);
                    Directory.Delete(directory, recursive: true);
                    deleted++;
                    bytesFreed += size;
                }
                catch
                {
                    errors++;
                }
            }
        }
        catch
        {
            errors++;
        }
    }

    /// <summary>
    /// 单文件发布时 .NET 把原生库解压到：
    /// {DOTNET_BUNDLE_EXTRACT_BASE_DIR 或 %TEMP%\.net}\{应用名}\{bundle 哈希}\。
    /// 通过当前进程已加载模块的路径识别“当前正在使用的哈希目录”。
    /// </summary>
    private static (string? AppRoot, string? CurrentDirectory) ResolveExtractionCache()
    {
        try
        {
            var baseDirectory = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
            if (string.IsNullOrWhiteSpace(baseDirectory))
            {
                baseDirectory = Path.Combine(Path.GetTempPath(), ".net");
            }

            baseDirectory = Path.GetFullPath(baseDirectory);
            var candidates = new List<string>();
            var entryName = Assembly.GetEntryAssembly()?.GetName().Name;
            if (!string.IsNullOrWhiteSpace(entryName))
            {
                candidates.Add(entryName);
            }

            if (!candidates.Contains("LabelPrintCounter", StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add("LabelPrintCounter");
            }

            var appRoot = candidates
                .Select(name => Path.Combine(baseDirectory, name))
                .FirstOrDefault(Directory.Exists);
            if (appRoot is null)
            {
                return (null, null);
            }

            var prefix = TrimEndSeparators(Path.GetFullPath(appRoot)) + Path.DirectorySeparatorChar;
            string? current = null;
            using var process = Process.GetCurrentProcess();
            foreach (ProcessModule module in process.Modules)
            {
                var modulePath = module.FileName;
                if (string.IsNullOrWhiteSpace(modulePath))
                {
                    continue;
                }

                var fullModulePath = Path.GetFullPath(modulePath);
                if (!fullModulePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relative = fullModulePath[prefix.Length..];
                var separatorIndex = relative.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
                if (separatorIndex <= 0)
                {
                    continue;
                }

                current = Path.Combine(appRoot, relative[..separatorIndex]);
                break;
            }

            return (appRoot, current);
        }
        catch
        {
            return (null, null);
        }
    }

    private static DateTime GetNewestWriteTimeUtc(string directory)
    {
        var newest = Directory.GetLastWriteTimeUtc(directory);
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var writeTime = File.GetLastWriteTimeUtc(file);
                if (writeTime > newest)
                {
                    newest = writeTime;
                }
            }
        }
        catch
        {
            // 枚举部分失败时仍使用目录自身时间。
        }

        return newest;
    }

    private static long GetDirectorySize(string directory)
    {
        long size = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    size += new FileInfo(file).Length;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return size;
    }

    private static string TrimEndSeparators(string path)
    {
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
