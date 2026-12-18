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
        Assert.False(settings.CleanHistoryEnabled);
        Assert.False(settings.CleanEventsEnabled);
        Assert.False(settings.CleanAuditEnabled);
        Assert.Equal(180, settings.DataRetentionDays);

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
        dataClone.CleanAuditEnabled = true;
        dataClone.DataRetentionDays = 90;
        Assert.True(settings.CleanHistoryEnabled);
        Assert.True(settings.CleanEventsEnabled);
        Assert.False(settings.CleanAuditEnabled);
        Assert.Equal(3650, settings.DataRetentionDays);
        Assert.False(dataClone.CleanHistoryEnabled);
        Assert.False(dataClone.CleanEventsEnabled);
        Assert.True(dataClone.CleanAuditEnabled);
        Assert.Equal(90, dataClone.DataRetentionDays);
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
