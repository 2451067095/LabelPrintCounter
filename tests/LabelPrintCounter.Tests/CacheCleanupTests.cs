using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Services;

namespace LabelPrintCounter.Tests;

public sealed class CacheCleanupTests
{
    [Fact]
    public void CacheCleanup_RemovesExpiredLogsAndExtractionCaches_ButKeepsActiveRecentAndCurrent()
    {
        var root = CreateTempDirectory("cache-cleanup");
        try
        {
            var now = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            var logs = Path.Combine(root, "logs");
            var extractionRoot = Path.Combine(root, "extract", "LabelPrintCounter");
            var currentDir = Path.Combine(extractionRoot, "current");
            var oldDir = Path.Combine(extractionRoot, "old");
            var recentDir = Path.Combine(extractionRoot, "recent");
            Directory.CreateDirectory(logs);
            Directory.CreateDirectory(currentDir);
            Directory.CreateDirectory(oldDir);
            Directory.CreateDirectory(recentDir);

            var activeLog = Path.Combine(logs, "app.log");
            var oldArchive = Path.Combine(logs, "app-20261201.log");
            var recentArchive = Path.Combine(logs, "app-20261215.log");
            var unrelated = Path.Combine(logs, "notes.txt");
            File.WriteAllText(activeLog, new string('a', 200));
            File.WriteAllText(oldArchive, new string('b', 1000));
            File.WriteAllText(recentArchive, "recent");
            File.WriteAllText(unrelated, "keep");
            File.WriteAllText(Path.Combine(oldDir, "e_sqlite3.dll"), new string('c', 2000));
            File.WriteAllText(Path.Combine(currentDir, "e_sqlite3.dll"), "current");
            File.WriteAllText(Path.Combine(recentDir, "e_sqlite3.dll"), "recent");

            SetDirectoryWriteTime(oldDir, now.AddDays(-9));
            SetDirectoryWriteTime(currentDir, now.AddDays(-30));
            SetDirectoryWriteTime(recentDir, now.AddDays(-2));
            File.SetLastWriteTimeUtc(activeLog, now.AddDays(-30));
            File.SetLastWriteTimeUtc(oldArchive, now.AddDays(-9));
            File.SetLastWriteTimeUtc(recentArchive, now.AddDays(-2));
            File.SetLastWriteTimeUtc(unrelated, now.AddDays(-30));

            var service = new CacheCleanupService(logs, extractionRoot, currentDir);
            var result = service.Cleanup(7, now);

            Assert.False(result.Disabled);
            Assert.Equal(7, result.RetentionDays);
            Assert.Equal(1, result.LogFilesDeleted);
            Assert.Equal(1, result.CacheDirectoriesDeleted);
            Assert.Equal(0, result.Errors);
            Assert.True(result.BytesFreed >= 3000);

            Assert.True(File.Exists(activeLog), "当前活动日志 app.log 不应被清理。");
            Assert.False(File.Exists(oldArchive), "超过保留期的日志归档应被清理。");
            Assert.True(File.Exists(recentArchive), "保留期内的日志归档应保留。");
            Assert.True(File.Exists(unrelated), "不属于日志归档的文件不应被清理。");
            Assert.True(Directory.Exists(currentDir), "当前正在使用的解压缓存目录不应被清理，即使时间很旧。");
            Assert.True(Directory.Exists(recentDir), "保留期内的解压缓存应保留。");
            Assert.False(Directory.Exists(oldDir), "超过保留期的解压缓存应被清理。");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void CacheCleanup_WithRetentionZero_IsDisabledAndDeletesNothing()
    {
        var root = CreateTempDirectory("cache-disabled");
        try
        {
            var now = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            var logs = Path.Combine(root, "logs");
            var extractionRoot = Path.Combine(root, "extract", "LabelPrintCounter");
            var oldDir = Path.Combine(extractionRoot, "old");
            Directory.CreateDirectory(logs);
            Directory.CreateDirectory(oldDir);
            var oldArchive = Path.Combine(logs, "app-20261201.log");
            File.WriteAllText(oldArchive, "old");
            File.WriteAllText(Path.Combine(oldDir, "e_sqlite3.dll"), "old");
            File.SetLastWriteTimeUtc(oldArchive, now.AddDays(-30));
            SetDirectoryWriteTime(oldDir, now.AddDays(-30));

            var service = new CacheCleanupService(logs, extractionRoot, Path.Combine(extractionRoot, "current"));
            var result = service.Cleanup(0, now);

            Assert.True(result.Disabled);
            Assert.Equal(0, result.TotalItemsDeleted);
            Assert.True(File.Exists(oldArchive));
            Assert.True(Directory.Exists(oldDir));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void CacheCleanup_WhenCurrentExtractionDirectoryIsUnknown_SkipsExtractionCache()
    {
        var root = CreateTempDirectory("cache-safe");
        try
        {
            var now = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            var logs = Path.Combine(root, "logs");
            var extractionRoot = Path.Combine(root, "extract", "LabelPrintCounter");
            var oldDir = Path.Combine(extractionRoot, "old");
            Directory.CreateDirectory(logs);
            Directory.CreateDirectory(oldDir);
            var oldArchive = Path.Combine(logs, "app-20261201.log");
            File.WriteAllText(oldArchive, "old");
            File.WriteAllText(Path.Combine(oldDir, "e_sqlite3.dll"), "old");
            File.SetLastWriteTimeUtc(oldArchive, now.AddDays(-9));
            SetDirectoryWriteTime(oldDir, now.AddDays(-9));

            var service = new CacheCleanupService(logs, extractionRoot, currentExtractionDirectory: null);
            var result = service.Cleanup(7, now);

            Assert.Equal(1, result.LogFilesDeleted);
            Assert.Equal(0, result.CacheDirectoriesDeleted);
            Assert.True(Directory.Exists(oldDir), "无法确认当前解压目录时应跳过缓存清理，避免误删正在运行的目录。");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void AppSettings_CacheRetentionDays_DefaultsToSevenAndClamps()
    {
        var settings = new AppSettings();
        Assert.Equal(7, settings.CacheRetentionDays);
        Assert.True(settings.AutoCleanCacheEnabled);
        Assert.True(settings.AutoCleanBusinessEnabled);
        Assert.True(settings.BackupBeforeCleanup);
        Assert.False(settings.CloseActionChosen);
        Assert.True(settings.CleanHistoryEnabled);
        Assert.True(settings.CleanEventsEnabled);
        Assert.True(settings.CleanAuditEnabled);
        Assert.Equal(30, settings.DataRetentionDays);

        settings.CacheRetentionDays = -5;
        settings.Normalize();
        Assert.False(settings.AutoCleanCacheEnabled);
        Assert.Equal(7, settings.CacheRetentionDays);

        settings.AutoCleanCacheEnabled = true;
        settings.CacheRetentionDays = 999;
        settings.Normalize();
        Assert.Equal(365, settings.CacheRetentionDays);

        var clone = settings.Clone();
        clone.AutoCleanCacheEnabled = false;
        clone.CacheRetentionDays = 30;
        clone.AutoCleanBusinessEnabled = false;
        clone.BackupBeforeCleanup = false;
        clone.CloseActionChosen = true;
        Assert.True(settings.AutoCleanCacheEnabled);
        Assert.True(settings.AutoCleanBusinessEnabled);
        Assert.True(settings.BackupBeforeCleanup);
        Assert.False(settings.CloseActionChosen);
        Assert.Equal(365, settings.CacheRetentionDays);
        Assert.False(clone.AutoCleanCacheEnabled);
        Assert.False(clone.AutoCleanBusinessEnabled);
        Assert.False(clone.BackupBeforeCleanup);
        Assert.True(clone.CloseActionChosen);
        Assert.Equal(30, clone.CacheRetentionDays);

        settings.CleanHistoryEnabled = true;
        settings.CleanEventsEnabled = true;
        settings.DataRetentionDays = 0;
        settings.Normalize();
        Assert.Equal(1, settings.DataRetentionDays);
        settings.DataRetentionDays = 99999;
        settings.Normalize();
        Assert.Equal(3650, settings.DataRetentionDays);

        var dataClone = settings.Clone();
        dataClone.CleanHistoryEnabled = false;
        dataClone.CleanEventsEnabled = false;
        dataClone.CleanAuditEnabled = false;
        dataClone.DataRetentionDays = 90;
        Assert.True(settings.CleanHistoryEnabled);
        Assert.True(settings.CleanEventsEnabled);
        Assert.True(settings.CleanAuditEnabled);
        Assert.Equal(3650, settings.DataRetentionDays);
        Assert.False(dataClone.CleanHistoryEnabled);
        Assert.False(dataClone.CleanEventsEnabled);
        Assert.False(dataClone.CleanAuditEnabled);
        Assert.Equal(90, dataClone.DataRetentionDays);
    }

    [Fact]
    public void CacheCleanup_IncludesDefaultStatsArchives_AndClearAllKeepsActiveLogsAndBusinessData()
    {
        var root = CreateTempDirectory("cache-runtime-clear");
        try
        {
            var now = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            var logs = Path.Combine(root, "logs");
            var extractionRoot = Path.Combine(root, "extract", "LabelPrintCounter");
            var currentDir = Path.Combine(extractionRoot, "current");
            var oldDir = Path.Combine(extractionRoot, "old");
            var diagnosticsBuild = Path.Combine(root, "diagnostics", "build-old");
            Directory.CreateDirectory(logs);
            Directory.CreateDirectory(currentDir);
            Directory.CreateDirectory(oldDir);
            Directory.CreateDirectory(diagnosticsBuild);

            var appLog = Path.Combine(logs, "app.log");
            var statsLog = Path.Combine(logs, "stats.log");
            var oldAppArchive = Path.Combine(logs, "app-20261201.log");
            var oldStatsArchive = Path.Combine(logs, "stats-20261201.log");
            var recentStatsArchive = Path.Combine(logs, "stats-20261215.log");
            var db = Path.Combine(root, "labelprintcounter.db");
            File.WriteAllText(appLog, "active-app");
            File.WriteAllText(statsLog, "[STATS] active");
            File.WriteAllText(oldAppArchive, "old-app");
            File.WriteAllText(oldStatsArchive, "old-stats");
            File.WriteAllText(recentStatsArchive, "recent-stats");
            File.WriteAllText(db, "business-data");
            File.WriteAllText(Path.Combine(oldDir, "e_sqlite3.dll"), "old-extract");
            File.WriteAllText(Path.Combine(currentDir, "e_sqlite3.dll"), "current-extract");
            File.WriteAllText(Path.Combine(diagnosticsBuild, "partial.zip"), "temp");
            File.SetLastWriteTimeUtc(oldAppArchive, now.AddDays(-9));
            File.SetLastWriteTimeUtc(oldStatsArchive, now.AddDays(-9));
            File.SetLastWriteTimeUtc(recentStatsArchive, now.AddDays(-2));
            SetDirectoryWriteTime(oldDir, now.AddDays(-9));
            SetDirectoryWriteTime(currentDir, now.AddDays(-30));
            SetDirectoryWriteTime(diagnosticsBuild, now.AddDays(-9));

            var portable = Path.Combine(extractionRoot, "previous", "data");
            Directory.CreateDirectory(portable);
            File.WriteAllText(Path.Combine(portable, "labelprintcounter.db"), "keep");
            File.WriteAllText(Path.Combine(extractionRoot, "previous", "e_sqlite3.dll"), "old");
            var service = new CacheCleanupService(logs, extractionRoot, currentDir);
            var retentionResult = service.Cleanup(7, now);
            Assert.Equal(2, retentionResult.LogFilesDeleted); // app-旧 + stats-旧
            Assert.True(File.Exists(recentStatsArchive), "保留期内的 stats 归档应保留。");

            var clearResult = service.ClearAllArchives();
            Assert.Equal(1, clearResult.LogFilesDeleted); // 仅剩的 stats 归档
            Assert.True(File.Exists(appLog), "当前 app.log 必须保留。");
            Assert.True(File.Exists(statsLog), "当前 stats.log 必须保留。");
            Assert.False(File.Exists(recentStatsArchive), "清除运行缓存不受保留期限制。");
            Assert.True(File.Exists(db), "业务数据库不能被缓存清理删除。");
            Assert.Equal("keep", File.ReadAllText(Path.Combine(portable, "labelprintcounter.db")));
            Assert.True(Directory.Exists(currentDir), "当前解压目录必须保留。");
            Assert.False(Directory.Exists(oldDir), "旧解压目录应被清除。");
            Assert.False(Directory.Exists(diagnosticsBuild), "诊断临时目录应被清除。");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void LogCacheMetrics_ReportsSizesArchivesAndLastStatsLine()
    {
        var root = CreateTempDirectory("log-metrics");
        try
        {
            var paths = new AppPaths(root, Path.Combine(root, "exports"));
            Directory.CreateDirectory(paths.LogDirectory);
            Directory.CreateDirectory(Path.Combine(paths.DataDirectory, "diagnostics", "build-1"));
            File.WriteAllBytes(Path.Combine(paths.LogDirectory, "app.log"), new byte[1024 * 1024]);
            File.WriteAllText(Path.Combine(paths.LogDirectory, "stats.log"), "[STATS] first\r\n[STATS] last-line\r\n");
            File.WriteAllText(Path.Combine(paths.LogDirectory, "stats-20261216.log"), "old");
            File.WriteAllBytes(paths.DatabasePath, new byte[2 * 1024 * 1024]);
            File.WriteAllBytes(paths.DatabasePath + "-wal", new byte[512 * 1024]);
            File.WriteAllBytes(Path.Combine(paths.DataDirectory, "diagnostics", "build-1", "x.zip"), new byte[256 * 1024]);

            var metrics = LogCacheMetricsCollector.Collect(paths);

            Assert.True(metrics.AppLogMb >= 0.99 && metrics.AppLogMb <= 1.01);
            Assert.Equal(1, metrics.ArchiveCount);
            Assert.True(metrics.DatabaseMb >= 1.99 && metrics.DatabaseMb <= 2.01);
            Assert.True(metrics.WalMb >= 0.49 && metrics.WalMb <= 0.51);
            Assert.True(metrics.DiagnosticsTempMb >= 0.24 && metrics.DiagnosticsTempMb <= 0.26);
            Assert.Contains("last-line", metrics.LastStatsLine);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static string CreateTempDirectory(string tag)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "test-temp", $"{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void SetDirectoryWriteTime(string directory, DateTime utc)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, utc);
        }

        Directory.SetLastWriteTimeUtc(directory, utc);
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
        }
    }
}
