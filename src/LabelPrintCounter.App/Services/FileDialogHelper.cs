using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace LabelPrintCounter.App.Services;

internal static class FileDialogHelper
{
    public static string? Save(
        Window? owner,
        string initialDirectory,
        string defaultFileName,
        string extension,
        string filter)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(initialDirectory))
            {
                Directory.CreateDirectory(initialDirectory);
            }
        }
        catch
        {
            // 目录创建失败由保存对话框/后续写入给出错误。
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出",
            InitialDirectory = initialDirectory,
            FileName = defaultFileName,
            DefaultExt = extension,
            Filter = filter,
            AddExtension = true,
            OverwritePrompt = true,
        };
        var result = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        return result == true ? dialog.FileName : null;
    }

    public static string TimestampedName(string prefix, string extension) =>
        $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}.{extension}";
}
