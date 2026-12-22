using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LabelPrintCounter.Windows.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace LabelPrintCounter.App.Services;

/// <summary>
/// 生成现场诊断包：运行日志、数据库快照、近期任务/事件 CSV、设置、模板识别状态、开机自启与 WPS 桥接状态。
/// 方便用户直接发回日志定位“任务没显示 / 模板没识别 / 关机后不监控”等问题，不包含文件内容或密码。
/// </summary>
public sealed class DiagnosticsExportService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly AppServices _services;

    public DiagnosticsExportService(AppServices services)
    {
        _services = services;
    }

    public string Export(string destinationZip, string diagnosticsText = "", string wpsBridgeStatus = "")
    {
        var destination = Path.GetFullPath(destinationZip);
        var parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var buildRoot = Path.Combine(_services.Paths.DataDirectory, "diagnostics", "build-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(buildRoot);
        try
        {
            var logsDir = Path.Combine(buildRoot, "logs");
            var dataDir = Path.Combine(buildRoot, "database");
            var exportDir = Path.Combine(buildRoot, "exports");
            var analysisDir = Path.Combine(buildRoot, "analysis");
            var systemDir = Path.Combine(buildRoot, "system");
            Directory.CreateDirectory(logsDir);
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(exportDir);
            Directory.CreateDirectory(analysisDir);
            Directory.CreateDirectory(systemDir);

            // 1) 日志：包含当前 app.log 与按天归档的 app-*.log（运行中也可读，共享读）。
            var logFiles = new List<string>();
            foreach (var source in Directory.EnumerateFiles(_services.Paths.LogDirectory, "*.log").OrderBy(path => path))
            {
                try
                {
                    var target = Path.Combine(logsDir, Path.GetFileName(source));
                    using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var output = File.Create(target);
                    input.CopyTo(output);
                    logFiles.Add(Path.GetFileName(source));
                }
                catch
                {
                    // 单个日志读取失败不影响打包。
                }
            }

            // 2) 数据库在线备份（包含 WAL 中尚未 checkpoint 的登记记录）。
            var dbSnapshot = Path.Combine(dataDir, "labelprintcounter.db");
            _services.DataCleanup.BackupDatabase(dbSnapshot);
            // 备份目标是独立文件；清理 SQLite 可能生成的空 WAL/SHM 旁文件，避免诊断包内出现多余文件。
            foreach (var sidecar in new[] { dbSnapshot + "-wal", dbSnapshot + "-shm" })
            {
                try
                {
                    if (File.Exists(sidecar))
                    {
                        File.Delete(sidecar);
                    }
                }
                catch
                {
                }
            }

            // 3) 从快照导出近期任务/事件/审核/打印机，便于不装 SQLite 工具也能直接看。
            ExportCsv(dbSnapshot, exportDir,
                "recent_jobs.csv",
                "SELECT id,printer_name,document_name,template_name,category,total_pages,registered_quantity,status,quantity_source,quantity_confidence,needs_review,error_message,submitted_at_utc,first_seen_utc,ended_at_utc,source,is_reprint,reprint_of_job_id FROM print_jobs ORDER BY id DESC LIMIT 500");
            ExportCsv(dbSnapshot, exportDir,
                "recent_events.csv",
                "SELECT id,job_db_id,printer_name,document_name,event_type,error_code,error_description,pages,notes,event_time_utc,recorded_at_utc FROM print_events ORDER BY id DESC LIMIT 1500");
            ExportCsv(dbSnapshot, exportDir,
                "recent_audit.csv",
                "SELECT id,job_db_id,action,field_name,old_value,new_value,operator_name,operated_at_utc,notes FROM audit_log ORDER BY id DESC LIMIT 500");
            ExportCsv(dbSnapshot, exportDir,
                "printers.csv",
                "SELECT printer_name,server_name,port_name,driver_name,is_default,status_flags,job_count,last_seen_utc FROM printers ORDER BY last_seen_utc DESC");

            // 4) 设置与模板识别/桥接状态。
            File.WriteAllText(Path.Combine(buildRoot, "settings.json"), JsonSerializer.Serialize(_services.Settings, JsonOptions), new UTF8Encoding(false));

            var office = _services.OfficeContext.GetStatus();
            var bridge = _services.WpsBridge.GetStatus();
            var officeBuilder = new StringBuilder();
            officeBuilder.AppendLine("标签模板识别状态");
            officeBuilder.AppendLine("最近尝试：" + (office.LastAttemptAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "无"));
            officeBuilder.AppendLine("最近捕获：" + (office.LastCaptureAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "无"));
            officeBuilder.AppendLine("最近错误：" + (string.IsNullOrWhiteSpace(office.LastError) ? "无" : office.LastError));
            officeBuilder.AppendLine("最近采样：");
            foreach (var snapshot in office.RecentSnapshots.OrderByDescending(item => item.ObservedAtUtc).Take(30))
            {
                var sheets = string.Join(" / ", snapshot.EffectiveSelectedSheets.Select(sheet => sheet.Name));
                officeBuilder.AppendLine($"  {snapshot.ObservedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} | {snapshot.ProgramId} | {snapshot.WorkbookName} | 选中：{sheets}");
            }
            officeBuilder.AppendLine();
            officeBuilder.AppendLine("WPS 桥接状态");
            officeBuilder.AppendLine("WPS 检测：" + bridge.WpsDetected);
            officeBuilder.AppendLine("加载项已安装：" + bridge.AddinInstalled + "；已变更：" + bridge.AddinChanged);
            officeBuilder.AppendLine("服务端错误：" + (string.IsNullOrWhiteSpace(bridge.ServerError) ? "无" : bridge.ServerError));
            officeBuilder.AppendLine("端口：" + bridge.Port + "；收到上下文次数：" + bridge.ContextsReceived);
            officeBuilder.AppendLine("最近上下文：" + (bridge.LastContextAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "无") + " | " + bridge.LastWorkbookName + " / " + bridge.LastSheetName);
            officeBuilder.AppendLine();
            officeBuilder.AppendLine("设置页摘要");
            officeBuilder.AppendLine(string.IsNullOrWhiteSpace(wpsBridgeStatus) ? "无" : wpsBridgeStatus);
            File.WriteAllText(Path.Combine(analysisDir, "office-context.txt"), officeBuilder.ToString(), new UTF8Encoding(false));

            // 5) 系统/自启信息。
            var autoStart = BuildAutostartInfo();
            File.WriteAllText(Path.Combine(systemDir, "autostart.txt"), autoStart, new UTF8Encoding(false));

            var summary = BuildSummary(logFiles, diagnosticsText, officeBuilder.ToString());
            File.WriteAllText(Path.Combine(buildRoot, "summary.txt"), summary, new UTF8Encoding(false));

            if (File.Exists(destination))
            {
                File.Delete(destination);
            }

            ZipFile.CreateFromDirectory(buildRoot, destination, CompressionLevel.Optimal, includeBaseDirectory: false);
            return destination;
        }
        finally
        {
            try
            {
                if (Directory.Exists(buildRoot))
                {
                    Directory.Delete(buildRoot, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private string BuildSummary(IReadOnlyList<string> logFiles, string diagnosticsText, string officeText)
    {
        var entry = Assembly.GetEntryAssembly();
        var version = entry?.GetName().Version?.ToString() ?? "unknown";
        var fileVersion = FileVersionInfo.GetVersionInfo(Environment.ProcessPath ?? string.Empty).FileVersion ?? version;
        var builder = new StringBuilder();
        builder.AppendLine("标签打印记数 · 现场诊断包");
        builder.AppendLine("生成时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        builder.AppendLine("程序版本：" + fileVersion);
        builder.AppendLine("程序路径：" + (Environment.ProcessPath ?? "unknown"));
        builder.AppendLine("数据目录：" + _services.Paths.DataDirectory);
        builder.AppendLine("日志目录：" + _services.Paths.LogDirectory);
        builder.AppendLine("数据库：" + _services.Paths.DatabasePath);
        builder.AppendLine("监控写入节流计数：轮询=" + _services.Monitor.CycleCount +
                           "；活动任务写库=" + _services.Monitor.ActivePersistCount +
                           "；打印机状态写库=" + _services.Monitor.PrinterPersistCount);
        if (_services.Paths.DataDirectory.Contains("OneDrive", StringComparison.OrdinalIgnoreCase))
        {
            builder.AppendLine("性能提示：数据目录位于 OneDrive 同步目录；建议移出同步盘/暂停同步，避免 SQLite 高频写入被同步或安全软件拖慢。");
        }
        builder.AppendLine("关闭窗口行为：最小化到托盘=" + _services.Settings.MinimizeToTrayOnClose + "；已记住选择=" + _services.Settings.CloseActionChosen);
        builder.AppendLine("开机自启设置：" + _services.Settings.AutoStart);
        builder.AppendLine("包含日志：" + (logFiles.Count == 0 ? "无" : string.Join("、", logFiles)));
        builder.AppendLine();
        builder.AppendLine("=== 设置页运行诊断 ===");
        builder.AppendLine(string.IsNullOrWhiteSpace(diagnosticsText) ? "（未获取）" : diagnosticsText);
        builder.AppendLine();
        builder.AppendLine("=== 模板识别与 WPS 桥接 ===");
        builder.AppendLine(officeText);
        builder.AppendLine();
        builder.AppendLine("说明：");
        builder.AppendLine("- 本包用于排查“打印任务未显示 / 模板未识别 / 关机后不再监控”等问题。");
        builder.AppendLine("- database\\labelprintcounter.db 为只读快照；exports\\*.csv 可直接用 Excel/WPS 打开。");
        builder.AppendLine("- 若 Windows“打印服务事件日志”未启用，历史打印记录无法从系统日志补回；本包只能包含软件运行期间的记录。");
        return builder.ToString();
    }

    private static string BuildAutostartInfo()
    {
        var builder = new StringBuilder();
        builder.AppendLine("HKCU Run 启动项：");
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
            var value = key?.GetValue("标签打印记数") as string;
            builder.AppendLine("  标签打印记数 = " + (string.IsNullOrWhiteSpace(value) ? "（未设置）" : value));
            var legacy = key?.GetValue("LabelPrintCounter") as string;
            if (!string.IsNullOrWhiteSpace(legacy))
            {
                builder.AppendLine("  LabelPrintCounter（旧）= " + legacy);
            }
        }
        catch (Exception ex)
        {
            builder.AppendLine("  读取失败：" + ex.Message);
        }

        builder.AppendLine("启动文件夹快捷方式：");
        try
        {
            var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            builder.AppendLine("  目录：" + startup);
            foreach (var name in new[] { "标签打印记数.lnk", "LabelPrintCounter.lnk" })
            {
                var path = Path.Combine(startup, name);
                builder.AppendLine("  " + name + " = " + (File.Exists(path) ? "存在" : "不存在"));
            }
        }
        catch (Exception ex)
        {
            builder.AppendLine("  读取失败：" + ex.Message);
        }

        return builder.ToString();
    }

    private static void ExportCsv(string databasePath, string outputDirectory, string fileName, string sql)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();

        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var builder = new StringBuilder();
        var header = new List<string>();
        for (var i = 0; i < reader.FieldCount; i++)
        {
            header.Add(EscapeCsv(reader.GetName(i)));
        }

        builder.AppendLine(string.Join(",", header));
        while (reader.Read())
        {
            var cells = new List<string>(reader.FieldCount);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                cells.Add(EscapeCsv(reader.IsDBNull(i) ? string.Empty : Convert.ToString(reader.GetValue(i)) ?? string.Empty));
            }

            builder.AppendLine(string.Join(",", cells));
        }

        File.WriteAllText(Path.Combine(outputDirectory, fileName), builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static string EscapeCsv(string value)
    {
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        return value;
    }
}
