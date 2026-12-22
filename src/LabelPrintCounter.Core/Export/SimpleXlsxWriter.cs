using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace LabelPrintCounter.Core.Export;

public sealed class XlsxSheet
{
    public string Name { get; set; } = "Sheet";
    public IReadOnlyList<string> Headers { get; set; } = Array.Empty<string>();
    public IReadOnlyList<IReadOnlyList<object?>> Rows { get; set; } = Array.Empty<IReadOnlyList<object?>>();
}

/// <summary>
/// 轻量 OpenXML(.xlsx) 生成器：只依赖 .NET 自带的 System.IO.Compression，
/// 生成单个样式、内联字符串（inlineStr）的工作簿。无第三方商业组件。
/// </summary>
public static class SimpleXlsxWriter
{
    private const string SpreadsheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelationshipNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static void Write(string filePath, IReadOnlyList<XlsxSheet> sheets)
    {
        if (sheets.Count == 0)
        {
            throw new ArgumentException("至少需要一个工作表。", nameof(sheets));
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var safeNames = BuildSafeSheetNames(sheets);
        using var stream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);

        AddXml(archive, "[Content_Types].xml", BuildContentTypes(sheets.Count));
        AddXml(archive, "_rels/.rels", BuildRootRelationships());
        AddXml(archive, "xl/workbook.xml", BuildWorkbook(safeNames));
        AddXml(archive, "xl/_rels/workbook.xml.rels", BuildWorkbookRelationships(sheets.Count));
        AddXml(archive, "xl/styles.xml", StylesXml);

        for (var i = 0; i < sheets.Count; i++)
        {
            AddXml(archive, $"xl/worksheets/sheet{i + 1}.xml", BuildWorksheet(sheets[i]));
        }
    }

    private static string BuildContentTypes(int sheetCount)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
        sb.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
        sb.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
        sb.Append("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
        sb.Append("<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
        for (var i = 1; i <= sheetCount; i++)
        {
            sb.Append($"<Override PartName=\"/xl/worksheets/sheet{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        }

        sb.Append("</Types>");
        return sb.ToString();
    }

    private static string BuildRootRelationships() => """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
          <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
        </Relationships>
        """;

    private static string BuildWorkbook(IReadOnlyList<string> sheetNames)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append($"<workbook xmlns=\"{SpreadsheetNs}\" xmlns:r=\"{RelationshipNs}\">");
        sb.Append("<sheets>");
        for (var i = 0; i < sheetNames.Count; i++)
        {
            sb.Append($"<sheet name=\"{EscapeAttribute(sheetNames[i])}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>");
        }

        sb.Append("</sheets></workbook>");
        return sb.ToString();
    }

    private static string BuildWorkbookRelationships(int sheetCount)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
        for (var i = 1; i <= sheetCount; i++)
        {
            sb.Append($"<Relationship Id=\"rId{i}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i}.xml\"/>");
        }

        sb.Append($"<Relationship Id=\"rId{sheetCount + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
        sb.Append("</Relationships>");
        return sb.ToString();
    }

    private static string BuildWorksheet(XlsxSheet sheet)
    {
        var headers = sheet.Headers;
        var rows = sheet.Rows;
        var columnCount = Math.Max(headers.Count, rows.Count == 0 ? 0 : rows.Max(r => r.Count));

        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append($"<worksheet xmlns=\"{SpreadsheetNs}\">");
        sb.Append("<sheetViews><sheetView workbookViewId=\"0\">");
        sb.Append("<pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/>");
        sb.Append("<selection pane=\"bottomLeft\" activeCell=\"A2\" sqref=\"A2\"/>");
        sb.Append("</sheetView></sheetViews>");
        sb.Append("<sheetFormatPr defaultRowHeight=\"17\"/>");

        if (columnCount > 0)
        {
            sb.Append("<cols>");
            for (var c = 0; c < columnCount; c++)
            {
                double width = 12;
                if (c < headers.Count)
                {
                    width = Math.Max(width, DisplayWidth(headers[c]) + 3);
                }

                foreach (var row in rows.Take(300))
                {
                    if (c < row.Count)
                    {
                        width = Math.Max(width, DisplayWidth(ConvertToText(row[c])) + 3);
                    }
                }

                width = Math.Min(Math.Max(width, 10), 60);
                sb.Append($"<col min=\"{c + 1}\" max=\"{c + 1}\" width=\"{width.ToString("0.##", CultureInfo.InvariantCulture)}\" customWidth=\"1\"/>");
            }

            sb.Append("</cols>");
        }

        sb.Append("<sheetData>");
        if (headers.Count > 0)
        {
            sb.Append("<row r=\"1\" ht=\"22\" customHeight=\"1\">");
            for (var c = 0; c < headers.Count; c++)
            {
                sb.Append($"<c r=\"{ColumnName(c)}1\" s=\"1\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{EscapeText(headers[c])}</t></is></c>");
            }

            sb.Append("</row>");
        }

        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            var rowNumber = r + 2;
            sb.Append($"<row r=\"{rowNumber}\">");
            for (var c = 0; c < row.Count; c++)
            {
                var reference = $"{ColumnName(c)}{rowNumber}";
                var value = row[c];
                if (IsNumeric(value))
                {
                    var number = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0";
                    sb.Append($"<c r=\"{reference}\" s=\"3\"><v>{number}</v></c>");
                }
                else
                {
                    var text = ConvertToText(value);
                    sb.Append($"<c r=\"{reference}\" s=\"2\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{EscapeText(text)}</t></is></c>");
                }
            }

            sb.Append("</row>");
        }

        sb.Append("</sheetData>");
        if (headers.Count > 0)
        {
            sb.Append($"<autoFilter ref=\"A1:{ColumnName(headers.Count - 1)}{Math.Max(1, rows.Count + 1)}\"/>");
        }

        sb.Append("</worksheet>");
        return sb.ToString();
    }

    private static bool IsNumeric(object? value) => value is
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private static string ConvertToText(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        bool b => b ? "是" : "否",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static IReadOnlyList<string> BuildSafeSheetNames(IReadOnlyList<XlsxSheet> sheets)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(sheets.Count);
        for (var i = 0; i < sheets.Count; i++)
        {
            var raw = string.IsNullOrWhiteSpace(sheets[i].Name) ? $"Sheet{i + 1}" : sheets[i].Name.Trim();
            foreach (var invalid in new[] { '[', ']', ':', '*', '?', '/', '\\' })
            {
                raw = raw.Replace(invalid, ' ');
            }

            if (raw.Length > 31)
            {
                raw = raw[..31];
            }

            raw = raw.Trim('\'');
            if (raw.Length == 0)
            {
                raw = $"Sheet{i + 1}";
            }

            var candidate = raw;
            var suffix = 2;
            while (!used.Add(candidate))
            {
                var suffixText = $"({suffix++})";
                candidate = raw[..Math.Min(raw.Length, 31 - suffixText.Length)] + suffixText;
            }

            result.Add(candidate);
        }

        return result;
    }

    private static double DisplayWidth(string text)
    {
        double width = 0;
        foreach (var ch in text)
        {
            width += ch > 0x2E7F ? 2 : 1;
        }

        return width;
    }

    private static string ColumnName(int zeroBasedIndex)
    {
        var name = string.Empty;
        var value = zeroBasedIndex + 1;
        while (value > 0)
        {
            value--;
            name = (char)('A' + value % 26) + name;
            value /= 26;
        }

        return name;
    }

    private static string EscapeText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var cleaned = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch == '\t' || ch == '\n' || ch == '\r' || ch >= 0x20)
            {
                cleaned.Append(ch);
            }
        }

        return SecurityElement.Escape(cleaned.ToString()) ?? string.Empty;
    }

    private static string EscapeAttribute(string value) => EscapeText(value);

    private static void AddXml(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    private const string StylesXml = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
          <numFmts count="1">
            <numFmt numFmtId="164" formatCode="#,##0"/>
          </numFmts>
          <fonts count="2">
            <font><sz val="11"/><name val="Microsoft YaHei"/><family val="2"/></font>
            <font><b/><sz val="11"/><color rgb="FFFFFFFF"/><name val="Microsoft YaHei"/><family val="2"/></font>
          </fonts>
          <fills count="3">
            <fill><patternFill patternType="none"/></fill>
            <fill><patternFill patternType="gray125"/></fill>
            <fill><patternFill patternType="solid"><fgColor rgb="FF1F4E79"/><bgColor indexed="64"/></patternFill></fill>
          </fills>
          <borders count="2">
            <border><left/><right/><top/><bottom/><diagonal/></border>
            <border>
              <left style="thin"><color rgb="FFB7C9E2"/></left>
              <right style="thin"><color rgb="FFB7C9E2"/></right>
              <top style="thin"><color rgb="FFB7C9E2"/></top>
              <bottom style="thin"><color rgb="FFB7C9E2"/></bottom>
              <diagonal/>
            </border>
          </borders>
          <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
          <cellXfs count="4">
            <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
            <xf numFmtId="0" fontId="1" fillId="2" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1">
              <alignment horizontal="center" vertical="center" wrapText="1"/>
            </xf>
            <xf numFmtId="0" fontId="0" fillId="0" borderId="1" xfId="0" applyBorder="1" applyAlignment="1">
              <alignment vertical="top" wrapText="1"/>
            </xf>
            <xf numFmtId="164" fontId="0" fillId="0" borderId="1" xfId="0" applyNumberFormat="1" applyBorder="1" applyAlignment="1">
              <alignment vertical="top" horizontal="right"/>
            </xf>
          </cellXfs>
          <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
          <dxfs count="0"/>
        </styleSheet>
        """;
}
