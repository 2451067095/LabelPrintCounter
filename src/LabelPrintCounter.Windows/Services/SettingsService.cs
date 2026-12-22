using System.Text.Json;
using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Windows.Services;

/// <summary>app.settings 的 JSON 序列化读写。</summary>
public sealed class SettingsService
{
    /// <summary>当前清理默认值版本；旧 JSON 缺失字段时为 0，首次加载后升级为 2。</summary>
    public const int CurrentCleanupDefaultsVersion = 2;

    private readonly ISettingsRepository _repository;
    private readonly AppPaths _paths;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public SettingsService(ISettingsRepository repository, AppPaths paths)
    {
        _repository = repository;
        _paths = paths;
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        var json = await _repository.GetAsync(SettingsKeys.AppSettings, cancellationToken).ConfigureAwait(false);
        AppSettings settings;
        var stored = false;
        if (string.IsNullOrWhiteSpace(json))
        {
            settings = new AppSettings();
            settings.CleanupDefaultsVersion = CurrentCleanupDefaultsVersion;
        }
        else
        {
            try
            {
                settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
                stored = true;
            }
            catch (JsonException)
            {
                settings = new AppSettings();
                settings.CleanupDefaultsVersion = CurrentCleanupDefaultsVersion;
            }
        }

        settings.Normalize();
        if (string.IsNullOrWhiteSpace(settings.ExportDirectory))
        {
            settings.ExportDirectory = _paths.DefaultExportDirectory;
        }

        if (stored && settings.CleanupDefaultsVersion < CurrentCleanupDefaultsVersion)
        {
            // 旧版默认值是“业务范围不勾选 + 保留 180 天”。普通打印任务无需长期保留统计；
            // v1.8.10 起一次性迁移为：范围全开、保留 30 天、自动清理与清理前备份开启。
            // 仅当保留天数仍为旧默认 180 时改为 30；用户自定义的其它天数保留，避免覆盖明确配置。
            settings.AutoCleanCacheEnabled = true;
            settings.AutoCleanBusinessEnabled = true;
            settings.BackupBeforeCleanup = true;
            settings.CleanHistoryEnabled = true;
            settings.CleanEventsEnabled = true;
            settings.CleanAuditEnabled = true;
            if (settings.DataRetentionDays == 180)
            {
                settings.DataRetentionDays = 30;
            }

            settings.CleanupDefaultsVersion = CurrentCleanupDefaultsVersion;
            settings.Normalize();
            if (string.IsNullOrWhiteSpace(settings.ExportDirectory))
            {
                settings.ExportDirectory = _paths.DefaultExportDirectory;
            }

            // 立即持久化迁移结果，避免下次启动再次按旧默认处理；之后用户可自由关闭。
            await _repository.SetAsync(SettingsKeys.AppSettings,
                JsonSerializer.Serialize(settings, JsonOptions), cancellationToken).ConfigureAwait(false);
        }

        return settings;
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        settings.CleanupDefaultsVersion = CurrentCleanupDefaultsVersion;
        settings.Normalize();
        if (string.IsNullOrWhiteSpace(settings.ExportDirectory))
        {
            settings.ExportDirectory = _paths.DefaultExportDirectory;
        }

        var json = JsonSerializer.Serialize(settings, JsonOptions);
        await _repository.SetAsync(SettingsKeys.AppSettings, json, cancellationToken).ConfigureAwait(false);
    }

    public AppSettings CreateDefault()
    {
        var settings = new AppSettings
        {
            ExportDirectory = _paths.DefaultExportDirectory,
            CleanupDefaultsVersion = CurrentCleanupDefaultsVersion,
        };
        settings.Normalize();
        return settings;
    }
}
