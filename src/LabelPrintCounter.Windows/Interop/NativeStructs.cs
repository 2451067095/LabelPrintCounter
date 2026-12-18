using System.Runtime.InteropServices;

namespace LabelPrintCounter.Windows.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct SYSTEMTIME
{
    public ushort wYear;
    public ushort wMonth;
    public ushort wDayOfWeek;
    public ushort wDay;
    public ushort wHour;
    public ushort wMinute;
    public ushort wSecond;
    public ushort wMilliseconds;

    public DateTime? ToUtcOrNull()
    {
        if (wYear < 1980 || wMonth is < 1 or > 12 || wDay is < 1 or > 31 ||
            wHour > 23 || wMinute > 59 || wSecond > 59 || wMilliseconds > 999)
        {
            return null;
        }

        try
        {
            return new DateTime(wYear, wMonth, wDay, wHour, wMinute, wSecond, wMilliseconds, DateTimeKind.Utc);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

/// <summary>
/// PRINTER_INFO_2W（winspool.h）。字段顺序与 Microsoft Learn
/// https://learn.microsoft.com/windows/win32/printdocs/printer-info-2 一致。
/// </summary>
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct PRINTER_INFO_2W
{
    [MarshalAs(UnmanagedType.LPWStr)] public string? pServerName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pPrinterName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pShareName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pPortName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pDriverName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pComment;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pLocation;
    public IntPtr pDevMode;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pSepFile;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pPrintProcessor;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pDatatype;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pParameters;
    public IntPtr pSecurityDescriptor;
    public uint Attributes;
    public uint Priority;
    public uint DefaultPriority;
    public uint StartTime;
    public uint UntilTime;
    public uint Status;
    public uint cJobs;
    public uint AveragePPM;
}

/// <summary>
/// JOB_INFO_2W（winspool.h）。字段顺序按 Microsoft Learn JOB_INFO_2 页面：
/// ... Status, Priority, Position, StartTime, UntilTime, TotalPages, Size, Submitted, Time, PagesPrinted。
/// </summary>
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct JOB_INFO_2W
{
    public uint JobId;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pPrinterName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pMachineName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pUserName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pDocument;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pNotifyName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pDatatype;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pPrintProcessor;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pParameters;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pDriverName;
    public IntPtr pDevMode;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pStatus;
    public IntPtr pSecurityDescriptor;
    public uint Status;
    public uint Priority;
    public uint Position;
    public uint StartTime;
    public uint UntilTime;
    public uint TotalPages;
    public uint Size;
    public SYSTEMTIME Submitted;
    public uint Time;
    public uint PagesPrinted;
}

/// <summary>
/// JOB_INFO_1W 仅用于 GetJob/EnumJobs Level=1 的兼容读取与测试；主采集使用 JOB_INFO_2W。
/// </summary>
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct JOB_INFO_1W
{
    public uint JobId;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pPrinterName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pMachineName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pUserName;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pDocument;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pDatatype;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pStatus;
    public uint Status;
    public uint Priority;
    public uint Position;
    public uint TotalPages;
    public uint PagesPrinted;
    public SYSTEMTIME Submitted;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PRINTER_DEFAULTSW
{
    public IntPtr pDatatype;
    public IntPtr pDevMode;
    public uint DesiredAccess;
}
