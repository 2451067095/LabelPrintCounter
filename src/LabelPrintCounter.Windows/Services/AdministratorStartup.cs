using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.EventLog;

namespace LabelPrintCounter.Windows.Services;

public enum StartupRoute { Continue, RequestConsent, Elevated, OtherAccount, Cancelled }

/// <summary>在抢占单实例、打开用户数据库、写自启项之前完成 UAC。只由主程序请求一次。</summary>
public static class AdministratorStartup
{
    private const string Ticket = "--print-startup-ticket=";
    private const string Caller = "--print-caller-sid=";
    private const int ChannelEnabled = 42;

    public static StartupRoute Decide(bool admin, bool diagnostics, bool relaunched, bool sameUser)
    {
        if (diagnostics) return StartupRoute.Continue;
        if (admin) return sameUser ? StartupRoute.Elevated : StartupRoute.OtherAccount;
        return relaunched ? StartupRoute.Cancelled : StartupRoute.RequestConsent;
    }

    public static ProcessStartInfo BuildRequest(string executable, string[] args, Guid ticket, string caller)
    {
        var info = new ProcessStartInfo
        {
            FileName = executable, Verb = "runas", UseShellExecute = true,
            WorkingDirectory = Environment.CurrentDirectory
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        // 环境变量未必随 UAC 传递，显式传递便携数据目录。
        if (!args.Any(a => a.Equals("--data-dir", StringComparison.OrdinalIgnoreCase) ||
                          a.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase)) &&
            Environment.GetEnvironmentVariable("LABELPRINTCOUNTER_DATA_DIR") is { Length: > 0 } path)
            info.ArgumentList.Add("--data-dir=" + Path.GetFullPath(path));
        info.ArgumentList.Add(Ticket + ticket.ToString("N"));
        info.ArgumentList.Add(Caller + caller);
        return info;
    }

    private static string EventName(Guid ticket) => @"Local\LabelPrintCounter.Startup." + ticket.ToString("N");

    public static async Task<(bool Exit, int Code, string Notice)> BeginAsync(string[] args)
    {
        var diagnostics = args.Any(a => a.Equals("--export-diagnostics", StringComparison.OrdinalIgnoreCase));
        if (diagnostics) return (false, 0, "");
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new InvalidOperationException("无法识别当前 Windows 用户。");
        var token = args.FirstOrDefault(a => a.StartsWith(Ticket, StringComparison.Ordinal));
        var transferred = Guid.TryParseExact(token?[Ticket.Length..], "N", out var ticket);
        var manual = args.Contains("--elevated-relaunch", StringComparer.OrdinalIgnoreCase);
        var route = Decide(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
            diagnostics, transferred || manual, !transferred || args.Contains(Caller + sid));
        if (route == StartupRoute.OtherAccount)
        {
            // 标准员工输入另一管理员的凭据时，只开固定通道。绝不以该管理员的身份打开员工数据或写 HKCU。
            var result = await new PrintServiceEventLogSource()
                .TryEnableOperationalLogAsync(new EventLogProfile(), CancellationToken.None);
            return (true, result.Success ? ChannelEnabled : 1, result.Message);
        }
        if (route == StartupRoute.Elevated)
        {
            if (transferred)
            {
                try
                {
                    using var ready = EventWaitHandle.OpenExisting(EventName(ticket));
                    ready.Set();
                }
                catch (WaitHandleCannotBeOpenedException)
                {
                    // 原进程可能已超时退出（UAC 停留超过 45 秒）；仍以当前管理员权限继续，由单实例互斥量兜底。
                }
                catch (UnauthorizedAccessException)
                {
                    // 事件 ACL 异常时不阻断管理员进程启动；后续单实例/数据目录仍按当前用户处理。
                }
            }
            return (false, 0, "以管理员身份启动。");
        }
        if (route == StartupRoute.Cancelled)
            return transferred ? (true, 1, "") : (false, 0, "未获得管理员权限。");

        try
        {
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位程序。");
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                return (false, 0, "开发宿主模式跳过自动授权，请使用应用 EXE。");
            ticket = Guid.NewGuid();
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(ticket));
            using var child = Process.Start(BuildRequest(executable, args, ticket, sid))
                ?? throw new InvalidOperationException("未能创建管理员进程。");
            var waiting = Stopwatch.StartNew();
            while (!child.HasExited)
            {
                if (ready.WaitOne(0)) return (true, 0, "");
                if (waiting.Elapsed > TimeSpan.FromSeconds(45))
                    return (false, 0, "管理员进程未及时响应，继续使用当前账号检查日志。");
                await Task.Delay(100);
            }
            if (ready.WaitOne(0)) return (true, 0, "");
            return (false, 0, child.ExitCode == ChannelEnabled
                ? "管理员已启用操作日志，继续以员工身份验证读取。"
                : "授权进程未完成日志配置，继续检查当前账号的读取权限。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, 0, "已取消管理员授权，将以当前权限监控打印队列并尝试读取日志。");
        }
        catch (Exception ex)
        {
            return (false, 0, "无法请求管理员权限，将以当前权限监控：" + ex.Message);
        }
    }
}
