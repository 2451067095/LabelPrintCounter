using System.Text.Json;
using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Windows.Services;

/// <summary>app.settings 的 JSON 序列化读写。</summary>
public sealed class SettingsService
{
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
        if (string.IsNullOrWhiteSpace(json))
        {
            settings = new AppSettings();
        }
        else
        {
            try
            {
                settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
            catch (JsonException)
            {
                settings = new AppSettings();
            }
        }

        settings.Normalize();
        if (string.IsNullOrWhiteSpace(settings.ExportDirectory))
        {
            settings.ExportDirectory = _paths.DefaultExportDirectory;
        }

        return settings;
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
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
        var settings = new AppSettings { ExportDirectory = _paths.DefaultExportDirectory };
        settings.Normalize();
        return settings;
    }
}
