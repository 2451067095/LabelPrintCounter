using System.Text;
using System.IO;

namespace LabelPrintCounter.App.Services;

public sealed class FileLogger
{
    private readonly string _path;
    private readonly object _gate = new();
    private DateOnly _currentDate = DateOnly.MinValue;

    public FileLogger(string path)
    {
        _path = path;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    public void Info(string message) => Write("INFO", message, null);

    public void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private void Write(string level, string message, Exception? exception)
    {
        try
        {
            lock (_gate)
            {
                EnsureCurrentDayFile(DateTime.Now);
                var builder = new StringBuilder();
                builder.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                    .Append(" [").Append(level).Append("] ")
                    .AppendLine(message);
                if (exception is not null)
                {
                    builder.AppendLine(exception.ToString());
                }

                File.AppendAllText(_path, builder.ToString(), new UTF8Encoding(false));
            }
        }
        catch
        {
            // 日志失败不影响主流程。
        }
    }

    /// <summary>
    /// 按天轮转：跨日后把前一天的 app.log 改名为 app-YYYYMMDD.log（重名时追加时间/序号），
    /// 再新建 app.log。旧的归档文件由 CacheCleanupService 按保留天数清理。
    /// </summary>
    private void EnsureCurrentDayFile(DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        if (_currentDate == today)
        {
            return;
        }

        try
        {
            if (File.Exists(_path))
            {
                var lastWrite = File.GetLastWriteTime(_path);
                if (lastWrite.Date < now.Date)
                {
                    try
                    {
                        File.Move(_path, BuildArchivePath(lastWrite));
                    }
                    catch
                    {
                        // 文件被占用等情况下继续写入当前 app.log，不丢日志。
                    }
                }
            }
        }
        catch
        {
        }

        _currentDate = today;
    }

    private string BuildArchivePath(DateTime lastWrite)
    {
        var directory = Path.GetDirectoryName(_path) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(_path);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = "app";
        }

        var date = lastWrite.ToString("yyyyMMdd");
        var candidate = Path.Combine(directory, $"{stem}-{date}.log");
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        candidate = Path.Combine(directory, $"{stem}-{lastWrite:yyyyMMdd-HHmmss}.log");
        var suffix = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{stem}-{lastWrite:yyyyMMdd-HHmmss}-{suffix}.log");
            suffix++;
        }

        return candidate;
    }
}
