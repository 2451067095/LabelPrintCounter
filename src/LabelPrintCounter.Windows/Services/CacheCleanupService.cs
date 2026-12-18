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

        return new CacheCleanupResult
        {
            RetentionDays = retentionDays,
            LogFilesDeleted = logFilesDeleted,
            CacheDirectoriesDeleted = cacheDirectoriesDeleted,
            BytesFreed = bytesFreed,
            Errors = errors,
        };
    }

    private void CleanupLogArchives(DateTime cutoffUtc, ref int deleted, ref long bytesFreed, ref int errors)
    {
        try
        {
            if (!Directory.Exists(_logDirectory))
            {
                return;
            }

            // 只处理按日轮转的归档 app-YYYYMMDD*.log；当前活动日志 app.log 不在此模式内。
            foreach (var file in Directory.EnumerateFiles(_logDirectory, "app-*.log", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.LastWriteTimeUtc >= cutoffUtc)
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

    private void CleanupExtractionCache(DateTime cutoffUtc, ref int deleted, ref long bytesFreed, ref int errors)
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

                    if (GetNewestWriteTimeUtc(full) >= cutoffUtc)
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
