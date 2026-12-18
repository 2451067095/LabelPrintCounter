using LabelPrintCounter.Windows.Services;

namespace LabelPrintCounter.App.Services;

/// <summary>一次“日志/缓存 + 可选业务数据”清理的合并结果。</summary>
public sealed class MaintenanceCleanupResult
{
    public bool AutoCleanupDisabled { get; init; }
    public bool CacheAutoCleanupEnabled { get; init; } = true;
    public bool BusinessAutoCleanupEnabled { get; init; } = true;
    public int CacheRetentionDays { get; init; }
    public int DataRetentionDays { get; init; }
    public bool BusinessDataCleanupIncluded { get; init; } = true;
    public string? BackupPath { get; init; }
    public CacheCleanupResult Cache { get; init; } = new();
    public DataCleanupResult Data { get; init; } = new();

    public int TotalItemsDeleted => Cache.TotalItemsDeleted + Data.TotalRecordsDeleted;
    public int TotalBusinessRecordsDeleted => Data.TotalRecordsDeleted;
    public int Errors => Cache.Errors + Data.Errors;
}
