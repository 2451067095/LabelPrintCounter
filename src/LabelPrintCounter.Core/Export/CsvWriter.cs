using System.Globalization;
using System.Text;

namespace LabelPrintCounter.Core.Export;

/// <summary>RFC 4180 风格 CSV 写入器（UTF-8 BOM，便于 Excel 正确识别中文）。</summary>
public static class CsvWriter
{
    public static void Write(
        string filePath,
        IReadOnlyList<string> headers,
        IEnumerable<IReadOnlyList<object?>> rows)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var writer = new StreamWriter(filePath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        writer.WriteLine(string.Join(",", headers.Select(header => Quote(header))));
        foreach (var row in rows)
        {
            writer.WriteLine(string.Join(",", row.Select(value => Quote(FormatCell(value)))));
        }
    }

    public static string FormatCell(object? value)
    {
        var text = value switch
        {
            null => string.Empty,
            string s => ProtectFormula(s),
            bool b => b ? "是" : "否",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };
        return text;
    }

    private static string ProtectFormula(string text)
    {
        if (text.Length == 0)
        {
            return text;
        }

        // 手工输入/文档名可能被 Excel 当作公式；文本单元格以单引号开头可强制按文本显示。
        return text[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + text : text;
    }

    private static string Quote(string? field)
    {
        var value = field ?? string.Empty;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
