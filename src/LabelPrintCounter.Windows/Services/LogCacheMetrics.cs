namespace LabelPrintCounter.Windows.Services;

/// <summary>日志/缓存/数据库的默认统计（不依赖管理员权限，供诊断页与每分钟运行统计使用）。</summary>
public sealed record LogCacheMetrics(
    double LogsTotalMb,
    double AppLogMb,
    double StatsLogMb,
    int ArchiveCount,
    double DatabaseMb,
    double WalMb,
    double DiagnosticsTempMb,
    string? LastStatsLine);

public static class LogCacheMetricsCollector
{
    public static LogCacheMetrics Collect(AppPaths paths)
    {
        double logsTotal = 0, appLog = 0, statsLog = 0;
        var archives = 0;
        try
        {
            if (Directory.Exists(paths.LogDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(paths.LogDirectory, "*.log", SearchOption.TopDirectoryOnly))
                {
                    long length;
                    try
                    {
                        length = new FileInfo(file).Length;
                    }
                    catch
                    {
                        continue;
                    }

                    logsTotal += length;
                    var name = Path.GetFileName(file);
                    if (string.Equals(name, "app.log", StringComparison.OrdinalIgnoreCase))
                    {
                        appLog += length;
                    }
                    else if (string.Equals(name, "stats.log", StringComparison.OrdinalIgnoreCase))
                    {
                        statsLog += length;
                    }
                    else if (name.StartsWith("app-", StringComparison.OrdinalIgnoreCase) ||
                             name.StartsWith("stats-", StringComparison.OrdinalIgnoreCase))
                    {
                        archives++;
                    }
                }
            }
        }
        catch
        {
        }

        double databaseMb = 0, walMb = 0, diagnosticsTempMb = 0;
        try
        {
            if (File.Exists(paths.DatabasePath))
            {
                databaseMb = new FileInfo(paths.DatabasePath).Length;
            }

            var wal = paths.DatabasePath + "-wal";
            if (File.Exists(wal))
            {
                walMb = new FileInfo(wal).Length;
            }

            var diagnosticsRoot = Path.Combine(paths.DataDirectory, "diagnostics");
            if (Directory.Exists(diagnosticsRoot))
            {
                foreach (var directory in Directory.EnumerateDirectories(diagnosticsRoot, "build-*", SearchOption.TopDirectoryOnly))
                {
                    diagnosticsTempMb += DirectorySize(directory);
                }
            }
        }
        catch
        {
        }

        return new LogCacheMetrics(
            Round(logsTotal),
            Round(appLog),
            Round(statsLog),
            archives,
            Round(databaseMb, 2),
            Round(walMb, 2),
            Round(diagnosticsTempMb, 2),
            ReadLastStatsLine(Path.Combine(paths.LogDirectory, "stats.log")));
    }

    private static string? ReadLastStatsLine(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            // stats.log 按天轮转且每分钟仅一行；全量读取足够轻量。
            var last = File.ReadLines(path).LastOrDefault(line => line.Contains("[STATS]", StringComparison.Ordinal));
            return string.IsNullOrWhiteSpace(last) ? null : last;
        }
        catch
        {
            return null;
        }
    }

    private static long DirectorySize(string directory)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return total;
    }

    private static double Round(double bytes, int digits = 2) => Math.Round(bytes / 1024d / 1024d, digits);
}

