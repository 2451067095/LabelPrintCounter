namespace LabelPrintCounter.Windows.Services;

public sealed class AppPaths
{
    public const string AppFolderName = "LabelPrintCounter";

    public string DataDirectory { get; }
    public string DatabasePath { get; }
    public string LogDirectory { get; }
    public string DefaultExportDirectory { get; }
    public bool IsCustomDataDirectory { get; }

    /// <summary>默认数据目录不可写时，自动改用便携数据目录（如程序目录下的 data）。</summary>
    public bool IsFallbackDataDirectory { get; }

    /// <summary>回退前尝试的默认数据目录；仅回退时设置。</summary>
    public string? RequestedDataDirectory { get; }

    /// <summary>回退原因（通常是默认目录的写入错误）；仅回退时设置。</summary>
    public string? DataDirectoryFallbackReason { get; }

    /// <summary>数据随程序目录保存（用户显式指定或自动回退），导出和开机自启参数也应跟随该目录。</summary>
    public bool UsesPortableDataDirectory => IsCustomDataDirectory || IsFallbackDataDirectory;

    public AppPaths(string? dataDirectory = null, string? defaultExportDirectory = null)
        : this(dataDirectory, defaultExportDirectory, isFallbackDataDirectory: false, requestedDataDirectory: null, fallbackReason: null)
    {
    }

    private AppPaths(
        string? dataDirectory,
        string? defaultExportDirectory,
        bool isFallbackDataDirectory,
        string? requestedDataDirectory,
        string? fallbackReason)
    {
        var customDataDirectory = !string.IsNullOrWhiteSpace(dataDirectory);
        IsCustomDataDirectory = customDataDirectory;
        IsFallbackDataDirectory = isFallbackDataDirectory;
        RequestedDataDirectory = requestedDataDirectory;
        DataDirectoryFallbackReason = fallbackReason;
        DataDirectory = Path.GetFullPath(dataDirectory ?? GetDefaultDataDirectory());
        DatabasePath = Path.Combine(DataDirectory, "labelprintcounter.db");
        LogDirectory = Path.Combine(DataDirectory, "logs");
        var export = defaultExportDirectory;
        if (string.IsNullOrWhiteSpace(export))
        {
            if (customDataDirectory || isFallbackDataDirectory)
            {
                // 指定/回退数据目录（便携或受限环境）时，导出默认也放在该目录下，避免依赖“文档”目录权限。
                export = Path.Combine(DataDirectory, "exports");
            }
            else
            {
                var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (string.IsNullOrWhiteSpace(documents))
                {
                    documents = DataDirectory;
                }

                export = Path.Combine(documents, "标签打印记数导出");
            }
        }

        DefaultExportDirectory = Path.GetFullPath(export);
    }

    /// <summary>默认数据目录：%LOCALAPPDATA%\LabelPrintCounter。</summary>
    public static string GetDefaultDataDirectory()
    {
        return Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppFolderName));
    }

    /// <summary>
    /// 解析启动数据目录：显式 --data-dir 原样使用；否则优先默认 LocalAppData 目录。
    /// 若默认目录不可写且其中没有既有数据库，则回退到程序目录 data、文档目录或 Roaming 目录。
    /// 已有默认数据库时绝不静默切换，以免把旧数据留在原地、界面却显示空库。
    /// </summary>
    public static AppPaths ResolveForStartup(string? dataDirectory)
    {
        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            return new AppPaths(dataDirectory);
        }

        var defaultDirectory = GetDefaultDataDirectory();
        var fallbackDirectories = GetFallbackDataDirectories(defaultDirectory);

        // 默认目录已有数据库：保持默认路径，让真实的权限错误暴露出来，避免把数据分叉。
        if (HasDatabase(defaultDirectory))
        {
            return new AppPaths();
        }

        // 之前因默认目录受限而使用过便携目录：继续保留该数据，而不是换回空库。
        foreach (var candidate in fallbackDirectories)
        {
            if (HasDatabase(candidate) && TryPrepareWritableDirectory(candidate, out _))
            {
                return new AppPaths(
                    candidate,
                    null,
                    isFallbackDataDirectory: true,
                    requestedDataDirectory: defaultDirectory,
                    fallbackReason: "检测到便携数据目录已有数据");
            }
        }

        if (TryPrepareWritableDirectory(defaultDirectory, out var defaultError))
        {
            return new AppPaths();
        }

        foreach (var candidate in fallbackDirectories)
        {
            if (TryPrepareWritableDirectory(candidate, out _))
            {
                return new AppPaths(
                    candidate,
                    null,
                    isFallbackDataDirectory: true,
                    requestedDataDirectory: defaultDirectory,
                    fallbackReason: string.IsNullOrWhiteSpace(defaultError) ? "默认数据目录不可写" : defaultError);
            }
        }

        // 全部候选都不可写：返回默认路径，由启动错误提示用户检查权限/安全软件。
        return new AppPaths();
    }

    private static IReadOnlyList<string> GetFallbackDataDirectories(string defaultDirectory)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(defaultDirectory) };

        void AddCandidate(string? parent, string leaf)
        {
            if (string.IsNullOrWhiteSpace(parent))
            {
                return;
            }

            try
            {
                var full = Path.GetFullPath(Path.Combine(parent, leaf));
                if (seen.Add(full))
                {
                    result.Add(full);
                }
            }
            catch (Exception)
            {
                // 无效路径不参与回退。
            }
        }

        // 便携优先：程序目录下的 data（不与 exe 混在一起，便于整体迁移/备份）。
        AddCandidate(AppContext.BaseDirectory, "data");

        // 程序目录只读时的备选。
        AddCandidate(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), AppFolderName);
        AddCandidate(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppFolderName);
        return result;
    }

    private static bool HasDatabase(string directory)
    {
        try
        {
            return File.Exists(Path.Combine(directory, "labelprintcounter.db"));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryPrepareWritableDirectory(string path, out string? error)
    {
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, ".write-probe-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                {
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(probe))
                    {
                        File.Delete(probe);
                    }
                }
                catch (Exception)
                {
                    // 临时探测文件清理失败不影响启动。
                }
            }

            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
