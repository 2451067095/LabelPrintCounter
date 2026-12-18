using System.Text;

namespace LabelPrintCounter.Core.Models;

/// <summary>winspool.h 中的 JOB_STATUS_* 常量（与印刷后台 API 一致）。</summary>
public static class JobStatusFlags
{
    public const uint Paused = 0x00000001;
    public const uint Error = 0x00000002;
    public const uint Deleting = 0x00000004;
    public const uint Spooling = 0x00000008;
    public const uint Printing = 0x00000010;
    public const uint Offline = 0x00000020;
    public const uint PaperOut = 0x00000040;
    public const uint Printed = 0x00000080;
    public const uint Deleted = 0x00000100;
    public const uint BlockedDevQ = 0x00000200;
    public const uint UserIntervention = 0x00000400;
    public const uint Restart = 0x00000800;
    public const uint Complete = 0x00001000;
    public const uint Retained = 0x00002000;
    public const uint RenderingLocally = 0x00004000;
}

/// <summary>winspool.h 中的 PRINTER_STATUS_* 与 PRINTER_ATTRIBUTE_* 常量。</summary>
public static class PrinterStatusFlags
{
    public const uint Paused = 0x00000001;
    public const uint Error = 0x00000002;
    public const uint PendingDeletion = 0x00000004;
    public const uint PaperJam = 0x00000008;
    public const uint PaperOut = 0x00000010;
    public const uint ManualFeed = 0x00000020;
    public const uint PaperProblem = 0x00000040;
    public const uint Offline = 0x00000080;
    public const uint IOActive = 0x00000100;
    public const uint Busy = 0x00000200;
    public const uint Printing = 0x00000400;
    public const uint OutputBinFull = 0x00000800;
    public const uint NotAvailable = 0x00001000;
    public const uint Waiting = 0x00002000;
    public const uint Processing = 0x00004000;
    public const uint Initializing = 0x00008000;
    public const uint WarmingUp = 0x00010000;
    public const uint TonerLow = 0x00020000;
    public const uint NoToner = 0x00040000;
    public const uint PagePunt = 0x00080000;
    public const uint UserIntervention = 0x00100000;
    public const uint OutOfMemory = 0x00200000;
    public const uint DoorOpen = 0x00400000;
    public const uint ServerUnknown = 0x00800000;
    public const uint PowerSave = 0x01000000;
    public const uint ServerOffline = 0x02000000;
    public const uint DriverUpdateNeeded = 0x04000000;

    public const uint AttributeQueued = 0x00000001;
    public const uint AttributeDirect = 0x00000002;
    public const uint AttributeDefault = 0x00000004;
    public const uint AttributeShared = 0x00000008;
    public const uint AttributeNetwork = 0x00000010;
    public const uint AttributeHidden = 0x00000020;
    public const uint AttributeLocal = 0x00000040;
    public const uint AttributeKeepPrintedJobs = 0x00000100;
    public const uint AttributeWorkOffline = 0x00000400;
    public const uint AttributeRawOnly = 0x00001000;

    public static bool IsOffline(uint flags) =>
        (flags & (Offline | ServerOffline | ServerUnknown)) != 0;

    public static bool IsPaperOut(uint flags) => (flags & PaperOut) != 0;

    public static bool IsError(uint flags) =>
        (flags & (Error | PaperJam | PaperProblem | NoToner | DoorOpen | OutOfMemory | PagePunt)) != 0;

    public static bool IsPaused(uint flags) => (flags & Paused) != 0;

    public static bool IsUserIntervention(uint flags) => (flags & (UserIntervention | ManualFeed)) != 0;

    public static bool IsPrinterActive(uint flags) =>
        (flags & (IOActive | Busy | Printing | Processing | Initializing | WarmingUp | Waiting)) != 0;
}

/// <summary>把 Win32 状态位翻译为便于界面/日志显示的文本。</summary>
public static class PrintStatusFormatter
{
    public static string DescribePrinterStatus(uint flags)
    {
        if (flags == 0)
        {
            return "就绪";
        }

        var parts = new List<string>();
        if (PrinterStatusFlags.IsPaperOut(flags)) parts.Add("缺纸");
        if (PrinterStatusFlags.IsOffline(flags)) parts.Add("离线");
        if ((flags & PrinterStatusFlags.Error) != 0) parts.Add("错误");
        if ((flags & PrinterStatusFlags.PaperJam) != 0) parts.Add("卡纸");
        if ((flags & PrinterStatusFlags.PaperProblem) != 0) parts.Add("纸张问题");
        if ((flags & PrinterStatusFlags.NoToner) != 0) parts.Add("墨粉不足");
        if ((flags & PrinterStatusFlags.TonerLow) != 0) parts.Add("墨粉偏低");
        if ((flags & PrinterStatusFlags.DoorOpen) != 0) parts.Add("舱门打开");
        if ((flags & PrinterStatusFlags.OutOfMemory) != 0) parts.Add("内存不足");
        if ((flags & PrinterStatusFlags.OutputBinFull) != 0) parts.Add("出纸箱已满");
        if ((flags & PrinterStatusFlags.PagePunt) != 0) parts.Add("无法打印当前页");
        if ((flags & PrinterStatusFlags.UserIntervention) != 0) parts.Add("需人工干预");
        if ((flags & PrinterStatusFlags.ManualFeed) != 0) parts.Add("手动进纸");
        if ((flags & PrinterStatusFlags.Paused) != 0) parts.Add("已暂停");
        if ((flags & PrinterStatusFlags.NotAvailable) != 0) parts.Add("不可用");
        if ((flags & PrinterStatusFlags.PendingDeletion) != 0) parts.Add("正在删除");
        if (PrinterStatusFlags.IsPrinterActive(flags)) parts.Add("活动");
        if ((flags & PrinterStatusFlags.ServerUnknown) != 0) parts.Add("打印服务器未知");
        if ((flags & PrinterStatusFlags.ServerOffline) != 0) parts.Add("打印服务器离线");
        if ((flags & PrinterStatusFlags.PowerSave) != 0) parts.Add("节能");
        if ((flags & PrinterStatusFlags.DriverUpdateNeeded) != 0) parts.Add("驱动需更新");

        return parts.Count == 0 ? $"状态位 0x{flags:X}" : string.Join(" / ", parts);
    }

    public static string DescribeJobStatus(uint flags)
    {
        if (flags == 0)
        {
            return "队列中";
        }

        var parts = new List<string>();
        if ((flags & JobStatusFlags.Deleting) != 0) parts.Add("正在删除");
        if ((flags & JobStatusFlags.PaperOut) != 0) parts.Add("缺纸");
        if ((flags & JobStatusFlags.Offline) != 0) parts.Add("离线");
        if ((flags & JobStatusFlags.Error) != 0) parts.Add("错误");
        if ((flags & JobStatusFlags.UserIntervention) != 0) parts.Add("需人工干预");
        if ((flags & JobStatusFlags.BlockedDevQ) != 0) parts.Add("阻塞");
        if ((flags & JobStatusFlags.Paused) != 0) parts.Add("已暂停");
        if ((flags & JobStatusFlags.Printing) != 0) parts.Add("打印中");
        if ((flags & JobStatusFlags.RenderingLocally) != 0) parts.Add("本地呈现");
        if ((flags & JobStatusFlags.Spooling) != 0) parts.Add("正在生成后台文件");
        if ((flags & JobStatusFlags.Printed) != 0) parts.Add("已发送到打印机");
        if ((flags & JobStatusFlags.Complete) != 0) parts.Add("已提交完成");
        if ((flags & JobStatusFlags.Retained) != 0) parts.Add("已保留");
        if ((flags & JobStatusFlags.Restart) != 0) parts.Add("重新启动");
        if ((flags & JobStatusFlags.Deleted) != 0) parts.Add("已删除");
        return string.Join(" / ", parts);
    }

    public static string DescribeFlagsHex(uint flags)
    {
        var sb = new StringBuilder();
        sb.Append("0x").Append(flags.ToString("X8"));
        return sb.ToString();
    }
}
