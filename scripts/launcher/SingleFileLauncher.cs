using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

[assembly: AssemblyTitle("标签打印记数")]
[assembly: AssemblyDescription("标签打印记数单文件启动器")]
[assembly: AssemblyProduct("标签打印记数")]
[assembly: AssemblyCompany("深圳市顺嘉印刷有限公司")]
[assembly: AssemblyCopyright("Copyright © 2026 深圳市顺嘉印刷有限公司")]
[assembly: AssemblyVersion("__VERSION__.0")]
[assembly: AssemblyFileVersion("__VERSION__.0")]
[assembly: AssemblyInformationalVersion("__VERSION__")]

namespace LabelPrintCounter.Launcher
{
    /// <summary>
    /// 单文件启动器（.NET Framework 4.8，系统自带，无需安装运行时）。
    /// 把文件夹版（主程序 + 6 个原生 DLL）压缩后作为资源内嵌；首次启动解压到
    /// %LOCALAPPDATA%\LabelPrintCounter\app\&lt;版本&gt;（不可写时回退到程序目录），
    /// 再启动真正的主程序。不依赖 %TEMP%\.net 自解压，避免安全软件拦截临时目录写入导致
    /// “双击无反应”。失败时会弹窗说明并建议改用文件夹版。
    /// </summary>
    internal static class Program
    {
        private static readonly string AppVersion = "__VERSION__-" +
            Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString("N");
        private const string PayloadResourceName = "payload.zip";
        private const string AppExeName = "标签打印记数.exe";

        private static readonly string[] PayloadFiles = new string[]
        {
            "标签打印记数.exe",
            "D3DCompiler_47_cor3.dll",
            "e_sqlite3.dll",
            "PenImc_cor3.dll",
            "PresentationNative_cor3.dll",
            "vcruntime140_cor3.dll",
            "wpfgfx_cor3.dll",
        };

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string launcherPath = Assembly.GetExecutingAssembly().Location;
            string launcherDir = Path.GetDirectoryName(launcherPath);
            try
            {
                string targetDir = ResolveTargetDirectory(launcherDir);
                string exePath = Path.Combine(targetDir, AppExeName);
                if (!IsPayloadReady(targetDir))
                {
                    ExtractPayload(targetDir);
                }

                var startInfo = new ProcessStartInfo();
                startInfo.FileName = exePath;
                startInfo.Arguments = BuildArguments(args, launcherDir);
                startInfo.WorkingDirectory = targetDir;
                startInfo.UseShellExecute = false;
                Process.Start(startInfo);
                // 先启动，再清理旧版本；清理时跳过含 data 的目录和正在运行的旧版本，避免升级丢数据。
                CleanupOldVersions(targetDir);
                return 0;
            }
            catch (Exception ex)
            {
                TryWriteLog(launcherDir, ex);
                MessageBox.Show(
                    "无法启动 标签打印记数。\r\n\r\n" +
                    ex.Message +
                    "\r\n\r\n请检查是否允许程序写入当前用户目录或程序所在目录。\r\n" +
                    "也可以改用文件夹版：解压 zip 后保持 标签打印记数.exe 与 6 个 DLL 在同一目录，直接运行 exe。",
                    "标签打印记数",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return 1;
            }
        }

        private static string ResolveTargetDirectory(string launcherDir)
        {
            var candidates = new List<string>();
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "LabelPrintCounter", "app", AppVersion));
            }
            candidates.Add(Path.Combine(launcherDir, "LabelPrintCounter-runtime", AppVersion));
            candidates.Add(Path.Combine(launcherDir, ".labelprintcounter", AppVersion));

            Exception lastError = null;
            foreach (string candidate in candidates)
            {
                try
                {
                    Directory.CreateDirectory(candidate);
                    string probe = Path.Combine(candidate, ".write-test-" + Guid.NewGuid().ToString("N"));
                    File.WriteAllText(probe, "ok");
                    File.Delete(probe);
                    return candidate;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            throw new InvalidOperationException(
                "找不到可写的运行目录（已尝试 LocalAppData 与程序所在目录）。" +
                (lastError != null ? " " + lastError.Message : string.Empty),
                lastError);
        }

        private static bool IsPayloadReady(string targetDir)
        {
            foreach (string file in PayloadFiles)
            {
                string path = Path.Combine(targetDir, file);
                if (!File.Exists(path) || new FileInfo(path).Length <= 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static void ExtractPayload(string targetDir)
        {
            string tempDir = targetDir + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                Directory.CreateDirectory(tempDir);
                using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResourceName))
                {
                    if (resource == null)
                    {
                        throw new InvalidOperationException("单文件内缺少运行文件（payload.zip）。");
                    }

                    using (var archive = new ZipArchive(resource, ZipArchiveMode.Read))
                    using (var splash = new SplashForm(archive.Entries.Count))
                    {
                        splash.Show();
                        Application.DoEvents();
                        int index = 0;
                        int total = Math.Max(1, archive.Entries.Count);
                        string tempRoot = Path.GetFullPath(tempDir) + Path.DirectorySeparatorChar;
                        foreach (ZipArchiveEntry entry in archive.Entries)
                        {
                            if (string.IsNullOrEmpty(entry.Name))
                            {
                                continue;
                            }

                            string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar)
                                .Replace('\\', Path.DirectorySeparatorChar);
                            string destination = Path.GetFullPath(Path.Combine(tempDir, relative));
                            if (!destination.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new InvalidOperationException("单文件内的文件路径无效：" + entry.FullName);
                            }

                            string parent = Path.GetDirectoryName(destination);
                            if (!string.IsNullOrEmpty(parent))
                            {
                                Directory.CreateDirectory(parent);
                            }

                            entry.ExtractToFile(destination, true);
                            index++;
                            splash.UpdateProgress(index, total, entry.Name);
                            Application.DoEvents();
                        }

                        splash.Close();
                    }
                }

                // 不递归删除损坏的缓存，保留可能共存的便携数据及未知文件。
                Directory.CreateDirectory(targetDir);
                foreach (string file in PayloadFiles)
                {
                    File.Copy(Path.Combine(tempDir, file), Path.Combine(targetDir, file), true);
                }

            }
            finally
            {
                if (tempDir != null && Directory.Exists(tempDir))
                {
                    try
                    {
                        Directory.Delete(tempDir, true);
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static void CleanupOldVersions(string targetDir)
        {
            try
            {
                DirectoryInfo versionDir = new DirectoryInfo(targetDir);
                DirectoryInfo appDir = versionDir.Parent;
                if (appDir == null)
                {
                    return;
                }

                foreach (DirectoryInfo old in appDir.GetDirectories())
                {
                    if (string.Equals(old.FullName, versionDir.FullName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        if ((old.Attributes & FileAttributes.ReparsePoint) != 0 ||
                            old.GetDirectories().Length != 0 ||
                            !File.Exists(Path.Combine(old.FullName, AppExeName)) ||
                            Array.Exists(old.GetFiles(), f => Array.IndexOf(PayloadFiles, f.Name) < 0))
                        {
                            // 旧版本可能把便携数据回退在 <version>\data；保留数据目录，不能自动删除。
                            continue;
                        }

                        if (IsDirectoryInUse(old.FullName))
                        {
                            continue;
                        }

                        old.Delete(true);
                    }
                    catch
                    {
                        // 旧版本可能仍在运行；跳过清理即可。
                    }
                }
            }
            catch
            {
            }
        }

        private static string BuildArguments(string[] args, string launcherDir)
        {
            var forwarded = new List<string>();
            bool hasDataDir = false;
            foreach (string arg in args)
            {
                forwarded.Add(arg);
                if (arg != null && arg.StartsWith("--data-dir", StringComparison.OrdinalIgnoreCase))
                {
                    hasDataDir = true;
                }
            }

            // 便携用法：单文件 exe 与旧 data 目录放在一起时，自动沿用该数据目录。
            if (!hasDataDir)
            {
                string portableData = Path.Combine(launcherDir, "data");
                if (Directory.Exists(portableData))
                {
                    forwarded.Add("--data-dir=" + portableData);
                }
                else
                {
                    // 兼容 v1.6.x：LocalAppData 不可写时，数据可能回退在旧运行目录 <version>\data。
                    // 升级后自动沿用最近使用的旧数据目录，并避免清理旧目录时误删数据库。
                    string legacyData = FindLegacyDataDirectory(launcherDir);
                    if (!string.IsNullOrEmpty(legacyData))
                    {
                        forwarded.Add("--data-dir=" + legacyData);
                    }
                }
            }

            var builder = new StringBuilder();
            foreach (string arg in forwarded)
            {
                if (builder.Length > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(QuoteArgument(arg));
            }

            return builder.ToString();
        }

        /// <summary>
        /// 查找单文件启动器历史上可能使用的数据目录：
        /// 1) 启动器旁的 LabelPrintCounter-runtime\<版本>\data；
        /// 2) 启动器旁的 .labelprintcounter\<版本>\data；
        /// 3) %LOCALAPPDATA%\LabelPrintCounter\app\<版本>\data。
        /// 取最近写入 labelprintcounter.db 的目录。找不到时由主程序使用默认数据目录。
        /// </summary>
        private static string FindLegacyDataDirectory(string launcherDir)
        {
            var roots = new List<string>();
            roots.Add(Path.Combine(launcherDir, "LabelPrintCounter-runtime"));
            roots.Add(Path.Combine(launcherDir, ".labelprintcounter"));
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
            {
                roots.Add(Path.Combine(localAppData, "LabelPrintCounter", "app"));
            }

            string best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (string root in roots)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                try
                {
                    foreach (string versionDir in Directory.GetDirectories(root))
                    {
                        string dataDir = Path.Combine(versionDir, "data");
                        string db = Path.Combine(dataDir, "labelprintcounter.db");
                        if (!File.Exists(db))
                        {
                            continue;
                        }

                        DateTime time;
                        try
                        {
                            time = File.GetLastWriteTimeUtc(db);
                        }
                        catch
                        {
                            continue;
                        }

                        if (time > bestTime)
                        {
                            bestTime = time;
                            best = dataDir;
                        }
                    }
                }
                catch
                {
                }
            }

            return best;
        }

        /// <summary>判断目录下是否有正在运行的主程序；无法枚举进程时保守返回 true（不清理）。</summary>
        private static bool IsDirectoryInUse(string directory)
        {
            string prefix;
            try
            {
                prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                         Path.DirectorySeparatorChar;
            }
            catch
            {
                return true;
            }

            try
            {
                foreach (Process process in Process.GetProcessesByName("标签打印记数"))
                {
                    try
                    {
                        string path = process.MainModule != null ? process.MainModule.FileName : null;
                        if (!string.IsNullOrEmpty(path) &&
                            Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
                return true;
            }

            return false;
        }

        private static string QuoteArgument(string arg)
        {
            if (arg == null)
            {
                return "\"\"";
            }

            if (arg.Length == 0)
            {
                return "\"\"";
            }

            if (arg.IndexOfAny(new char[] { ' ', '\t', '"' }) < 0)
            {
                return arg;
            }

            var builder = new StringBuilder();
            builder.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1);
                    builder.Append('"');
                    backslashes = 0;
                }
                else
                {
                    builder.Append('\\', backslashes);
                    builder.Append(c);
                    backslashes = 0;
                }
            }

            builder.Append('\\', backslashes * 2);
            builder.Append('"');
            return builder.ToString();
        }

        private static void TryWriteLog(string launcherDir, Exception ex)
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LabelPrintCounter",
                    "logs");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "launcher.log");
                File.AppendAllText(
                    path,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " 启动失败：" + ex + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch
            {
                try
                {
                    File.AppendAllText(
                        Path.Combine(launcherDir, "launcher-error.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " 启动失败：" + ex + Environment.NewLine,
                        Encoding.UTF8);
                }
                catch
                {
                }
            }
        }

        private sealed class SplashForm : Form
        {
            private readonly Label _statusLabel;
            private readonly ProgressBar _progressBar;

            public SplashForm(int total)
            {
                Text = "标签打印记数";
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MaximizeBox = false;
                MinimizeBox = false;
                ControlBox = false;
                StartPosition = FormStartPosition.CenterScreen;
                ShowInTaskbar = false;
                TopMost = true;
                ClientSize = new Size(420, 112);
                BackColor = Color.White;
                Font = new Font("Microsoft YaHei UI", 9F);

                var title = new Label();
                title.Text = "首次启动，正在准备运行文件…";
                title.AutoSize = true;
                title.Location = new Point(20, 16);
                title.Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold);

                _statusLabel = new Label();
                _statusLabel.Text = "请稍候";
                _statusLabel.AutoSize = true;
                _statusLabel.Location = new Point(20, 44);
                _statusLabel.ForeColor = Color.FromArgb(90, 100, 115);

                _progressBar = new ProgressBar();
                _progressBar.Location = new Point(20, 74);
                _progressBar.Size = new Size(380, 12);
                _progressBar.Minimum = 0;
                _progressBar.Maximum = Math.Max(1, total);

                Controls.Add(title);
                Controls.Add(_statusLabel);
                Controls.Add(_progressBar);

                try
                {
                    Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                }
                catch
                {
                }
            }

            public void UpdateProgress(int done, int total, string fileName)
            {
                _progressBar.Maximum = Math.Max(1, total);
                _progressBar.Value = Math.Min(done, _progressBar.Maximum);
                _statusLabel.Text = string.Format("正在解压：{0}（{1}/{2}）", fileName, done, total);
            }
        }
    }
}
