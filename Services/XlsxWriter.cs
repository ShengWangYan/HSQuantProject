using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HensieyeQuant.Services;

/// <summary>
/// 本地生成 .xlsx（不再依赖服务器）。
///
/// 逐字移植服务端 server.py 的 build_xlsx_bytes()：同样的样式表、
/// 同样的宽度自动估算、同样的冻结首行与自动筛选，所以导出的文件
/// 与以前"服务端生成"的那份在观感上完全一致 —— 只是现在由本机渲染。
///
/// 输出的是一个只含 6 个部件的最小 OOXML 包（Content_Types / rels /
/// workbook / styles / sheet1），用 Build 出来的字节可以直接被
/// Excel、WPS、LibreOffice 打开，不需要任何第三方表格库。
/// </summary>
public static class XlsxWriter
{
    private const string NsXl = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string NsXlR = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string NsPkg = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string XmlHead = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>";

    // cellXfs 样式索引（与服务端常量一一对应，不要随意调换顺序）
    private const int StDefault = 0, StTitle = 1, StMeta = 2, StHead = 3;
    private const int StText = 4, StNum = 5, StEmph = 6, StMoney = 7, StDec = 8;
    private const int StyleCount = 9;

    private static readonly Regex IllegalXml =
        new(@"[\x00-\x08\x0b\x0c\x0e-\x1f]", RegexOptions.Compiled);

    /// <summary>
    /// 渲染工作簿。
    /// rows 里的元素允许是 string（按文本写）、数值类型（按数字写）或 null（空单元格）。
    /// </summary>
    public static byte[] Build(
        string sheetName = "Sheet1",
        string title = "",
        string meta = "",
        IReadOnlyList<string>? header = null,
        IReadOnlyList<object?[]>? rows = null,
        IReadOnlyList<double>? widths = null,
        IReadOnlyCollection<int>? numberCols = null,
        IReadOnlyCollection<int>? decimalCols = null,
        IReadOnlyCollection<int>? moneyCols = null,
        IReadOnlyCollection<int>? emphasisCols = null)
    {
        var head = (header ?? Array.Empty<string>()).Select(h => h ?? "").ToList();
        var body = (rows ?? Array.Empty<object?[]>()).Select(r => r ?? Array.Empty<object?>()).ToList();

        var ncols = Math.Max(1, Math.Max(head.Count, body.Count == 0 ? 0 : body.Max(r => r.Length)));

        var numbers = ToIndexSet(numberCols);
        var decimals = ToIndexSet(decimalCols);
        var money = ToIndexSet(moneyCols);
        var emphasis = ToIndexSet(emphasisCols);

        var cursor = 0;
        int? titleRow = null;
        if (title.Length > 0) { titleRow = cursor; cursor++; }
        int? metaRow = null;
        if (meta.Length > 0) { metaRow = cursor; cursor++; }
        var headRow = cursor;
        cursor++;
        var firstDataRow = cursor;

        var xmlRows = new List<string>();

        if (titleRow is not null)
        {
            xmlRows.Add(RowXml(titleRow.Value,
                new[] { InlineCell("A" + (titleRow.Value + 1), StTitle, title) }, "30"));
        }
        if (metaRow is not null)
        {
            xmlRows.Add(RowXml(metaRow.Value,
                new[] { InlineCell("A" + (metaRow.Value + 1), StMeta, meta) }, "20"));
        }
        if (head.Count > 0)
        {
            var cells = new List<string>();
            for (var ci = 0; ci < head.Count; ci++)
            {
                cells.Add(InlineCell(ColLetter(ci) + (headRow + 1), StHead, head[ci]));
            }
            xmlRows.Add(RowXml(headRow, cells, "26"));
        }

        for (var ri = 0; ri < body.Count; ri++)
        {
            var rowIdx = firstDataRow + ri;
            var row = body[ri];
            var cells = new List<string>();

            for (var ci = 0; ci < ncols; ci++)
            {
                var value = ci < row.Length ? row[ci] : null;
                var reference = ColLetter(ci) + (rowIdx + 1);

                var style = emphasis.Contains(ci) ? StEmph
                          : money.Contains(ci) ? StMoney
                          : decimals.Contains(ci) ? StDec
                          : numbers.Contains(ci) ? StNum
                          : StText;

                var numericStyle = style is StNum or StDec or StMoney or StEmph;

                if (numericStyle && LooksNumeric(value))
                {
                    cells.Add("<c r=\"" + reference + "\" s=\"" + style + "\"><v>"
                              + NumText(value) + "</v></c>");
                }
                else if (value is null || AsText(value).Length == 0)
                {
                    cells.Add("<c r=\"" + reference + "\" s=\"" + StText + "\"/>");
                }
                else
                {
                    cells.Add(InlineCell(reference, StText, AsText(value)));
                }
            }

            xmlRows.Add(RowXml(rowIdx, cells));
        }

        var lastRow = Math.Max(1, firstDataRow + body.Count);
        var lastCol = ColLetter(ncols - 1);

        var colWidths = NormalizeWidths(widths, head, body, ncols);
        var colsXml = "<cols>" + string.Join("", Enumerable.Range(0, ncols).Select(i =>
            "<col min=\"" + (i + 1) + "\" max=\"" + (i + 1) + "\" width=\""
            + colWidths[i].ToString("0.00", CultureInfo.InvariantCulture)
            + "\" customWidth=\"1\"/>")) + "</cols>";

        // 冻结到表头下面那一行：滚动时标题与表头始终可见
        var freeze = firstDataRow;
        var view = "<sheetViews><sheetView tabSelected=\"1\" workbookViewId=\"0\">";
        if (freeze > 0)
        {
            var cell = "A" + (freeze + 1);
            view += "<pane ySplit=\"" + freeze + "\" topLeftCell=\"" + cell
                    + "\" activePane=\"bottomLeft\" state=\"frozen\"/>"
                    + "<selection pane=\"bottomLeft\" activeCell=\"" + cell
                    + "\" sqref=\"" + cell + "\"/>";
        }
        view += "</sheetView></sheetViews>";

        var merges = new List<string>();
        if (titleRow is not null) merges.Add("A" + (titleRow.Value + 1) + ":" + lastCol + (titleRow.Value + 1));
        if (metaRow is not null) merges.Add("A" + (metaRow.Value + 1) + ":" + lastCol + (metaRow.Value + 1));
        var mergeXml = merges.Count > 0
            ? "<mergeCells count=\"" + merges.Count + "\">"
              + string.Join("", merges.Select(m => "<mergeCell ref=\"" + m + "\"/>"))
              + "</mergeCells>"
            : "";
        var filterXml = (head.Count > 0 && body.Count > 0)
            ? "<autoFilter ref=\"A" + (headRow + 1) + ":" + lastCol + lastRow + "\"/>"
            : "";

        var sheetXml = string.Concat(
            XmlHead,
            "<worksheet xmlns=\"", NsXl, "\" xmlns:r=\"", NsXlR, "\">",
            "<dimension ref=\"A1:", lastCol, lastRow.ToString(CultureInfo.InvariantCulture), "\"/>",
            view,
            "<sheetFormatPr defaultRowHeight=\"20\" customHeight=\"1\"/>",
            colsXml,
            "<sheetData>", string.Concat(xmlRows), "</sheetData>",
            filterXml,
            mergeXml,
            "</worksheet>");

        var workbookXml = string.Concat(
            XmlHead,
            "<workbook xmlns=\"", NsXl, "\" xmlns:r=\"", NsXlR, "\">",
            "<sheets><sheet name=\"", Esc(SafeSheetName(sheetName)),
            "\" sheetId=\"1\" r:id=\"rId1\"/></sheets>",
            "</workbook>");

        var workbookRels = string.Concat(
            XmlHead,
            "<Relationships xmlns=\"", NsPkg, "\">",
            "<Relationship Id=\"rId1\" Type=\"", NsXlR, "/worksheet\" Target=\"worksheets/sheet1.xml\"/>",
            "<Relationship Id=\"rId2\" Type=\"", NsXlR, "/styles\" Target=\"styles.xml\"/>",
            "</Relationships>");

        var rootRels = string.Concat(
            XmlHead,
            "<Relationships xmlns=\"", NsPkg, "\">",
            "<Relationship Id=\"rId1\" Type=\"", NsXlR, "/officeDocument\" Target=\"xl/workbook.xml\"/>",
            "</Relationships>");

        var contentTypes = string.Concat(
            XmlHead,
            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">",
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>",
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>",
            "<Override PartName=\"/xl/workbook.xml\" ContentType=\""
            + "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>",
            "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\""
            + "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>",
            "<Override PartName=\"/xl/styles.xml\" ContentType=\""
            + "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>",
            "</Types>");

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(zip, "[Content_Types].xml", contentTypes);
            AddEntry(zip, "_rels/.rels", rootRels);
            AddEntry(zip, "xl/workbook.xml", workbookXml);
            AddEntry(zip, "xl/_rels/workbook.xml.rels", workbookRels);
            AddEntry(zip, "xl/styles.xml", StylesXml());
            AddEntry(zip, "xl/worksheets/sheet1.xml", sheetXml);
        }
        return buffer.ToArray();
    }

    private static void AddEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = new UTF8Encoding(false).GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static HashSet<int> ToIndexSet(IReadOnlyCollection<int>? source)
    {
        var set = new HashSet<int>();
        if (source is null) return set;
        foreach (var item in source) set.Add(item);
        return set;
    }

    private static string RowXml(int rowIdx, IEnumerable<string> cells, string? height = null)
    {
        var attrs = " r=\"" + (rowIdx + 1) + "\"";
        if (!string.IsNullOrEmpty(height)) attrs += " ht=\"" + height + "\" customHeight=\"1\"";
        return "<row" + attrs + ">" + string.Concat(cells) + "</row>";
    }

    private static string InlineCell(string reference, int style, string text) =>
        "<c r=\"" + reference + "\" s=\"" + style + "\" t=\"inlineStr\"><is><t xml:space=\"preserve\">"
        + Esc(text) + "</t></is></c>";

    private static string AsText(object? value) => value switch
    {
        null => "",
        string s => s,
        bool b => b ? "true" : "false",
        double d => NumText(d),
        float f => NumText(f),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary>
    /// 能否按数字写入。逐字对应服务端 _looks_numeric()：
    /// 学号 "007" 这类保留为文本，绝不因为"看起来像数字"而丢掉前导零。
    /// </summary>
    private static bool LooksNumeric(object? value)
    {
        if (value is bool) return false;
        if (value is double or float or int or long or decimal) return true;
        if (value is not string raw) return false;

        var text = raw.Trim().Replace(",", "");
        if (text.Length == 0) return false;

        var body = text.TrimStart('+', '-');
        if (body.Length > 1 && body[0] == '0' && !body.Contains('.')) return false;

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    /// <summary>数字文本：整数走整数形式，其余最多 10 位有效数字（等价 Python 的 '%.10g'）。</summary>
    private static string NumText(object? value)
    {
        double number;
        switch (value)
        {
            case double d: number = d; break;
            case float f: number = f; break;
            case int i: number = i; break;
            case long l: number = l; break;
            case decimal m: number = (double)m; break;
            case string s when double.TryParse(s.Trim().Replace(",", ""),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed): number = parsed; break;
            default: return AsText(value);
        }

        if (number == Math.Floor(number) && Math.Abs(number) < 1e15)
        {
            return ((long)number).ToString(CultureInfo.InvariantCulture);
        }
        return number.ToString("G10", CultureInfo.InvariantCulture);
    }

    private static List<double> NormalizeWidths(
        IReadOnlyList<double>? widths, List<string> header, List<object?[]> rows, int ncols)
    {
        var list = widths is { Count: > 0 } ? widths.Take(ncols).ToList() : new List<double>();

        if (list.Count == 0)
        {
            // 没给宽度就按内容估算：中文按 2 个字符宽算，取前 80 行的最大值
            for (var ci = 0; ci < ncols; ci++)
            {
                double width = 9;
                var samples = new List<object?>();
                if (ci < header.Count) samples.Add(header[ci]);
                foreach (var row in rows.Take(80))
                {
                    if (ci < row.Length) samples.Add(row[ci]);
                }

                foreach (var sample in samples)
                {
                    var text = sample is null ? "" : AsText(sample);
                    var size = text.Sum(ch => ch > 127 ? 2 : 1) + 4;
                    if (size > width) width = size;
                }
                list.Add(width);
            }
        }

        for (var i = 0; i < list.Count; i++) list[i] = Math.Min(42, Math.Max(8, list[i]));
        while (list.Count < ncols) list.Add(10);
        return list;
    }

    private static string ColLetter(int index)
    {
        var letters = "";
        var idx = index + 1;
        while (idx > 0)
        {
            var rem = (idx - 1) % 26;
            letters = (char)('A' + rem) + letters;
            idx = (idx - 1) / 26;
        }
        return letters;
    }

    private static string SafeSheetName(string? name)
    {
        var text = new string((name ?? "Sheet1").Where(c => !"[]:*?/\\".Contains(c)).ToArray());
        text = text.Trim();
        if (text.Length == 0) text = "Sheet1";
        return text.Length > 31 ? text[..31] : text;
    }

    /// <summary>XML 转义，并剔除 Excel 不接受的控制字符。</summary>
    private static string Esc(string? value)
    {
        var text = IllegalXml.Replace(value ?? "", "");
        return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                   .Replace("\"", "&quot;").Replace("'", "&apos;");
    }

    private static string StylesXml() =>
        XmlHead +
        "<styleSheet xmlns=\"" + NsXl + "\">" +
        "<numFmts count=\"1\"><numFmt numFmtId=\"164\" formatCode=\"0.###\"/></numFmts>" +
        "<fonts count=\"5\">" +
        "<font><sz val=\"11\"/></font>" +
        "<font><b/><sz val=\"15\"/><color rgb=\"FF1F1F1F\"/></font>" +
        "<font><b/><sz val=\"11\"/><color rgb=\"FF041E49\"/></font>" +
        "<font><sz val=\"10\"/><color rgb=\"FF5E5E5E\"/></font>" +
        "<font><b/><sz val=\"11\"/><color rgb=\"FF1A73E8\"/></font>" +
        "</fonts>" +
        "<fills count=\"4\">" +
        "<fill><patternFill patternType=\"none\"/></fill>" +
        "<fill><patternFill patternType=\"gray125\"/></fill>" +
        "<fill><patternFill patternType=\"solid\">" +
        "<fgColor rgb=\"FFD3E3FD\"/><bgColor indexed=\"64\"/></patternFill></fill>" +
        "<fill><patternFill patternType=\"solid\">" +
        "<fgColor rgb=\"FFE8F0FE\"/><bgColor indexed=\"64\"/></patternFill></fill>" +
        "</fills>" +
        "<borders count=\"2\">" +
        "<border><left/><right/><top/><bottom/><diagonal/></border>" +
        "<border>" +
        "<left style=\"thin\"><color rgb=\"FFD5D5D5\"/></left>" +
        "<right style=\"thin\"><color rgb=\"FFD5D5D5\"/></right>" +
        "<top style=\"thin\"><color rgb=\"FFD5D5D5\"/></top>" +
        "<bottom style=\"thin\"><color rgb=\"FFD5D5D5\"/></bottom>" +
        "<diagonal/>" +
        "</border>" +
        "</borders>" +
        "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
        "<cellXfs count=\"" + StyleCount + "\">" +
        "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
        "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\" applyAlignment=\"1\">" +
        "<alignment horizontal=\"center\" vertical=\"center\"/></xf>" +
        "<xf numFmtId=\"0\" fontId=\"3\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\" applyAlignment=\"1\">" +
        "<alignment horizontal=\"center\" vertical=\"center\"/></xf>" +
        "<xf numFmtId=\"0\" fontId=\"2\" fillId=\"2\" borderId=\"1\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" " +
        "applyBorder=\"1\" applyAlignment=\"1\">" +
        "<alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>" +
        "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyAlignment=\"1\">" +
        "<alignment horizontal=\"center\" vertical=\"center\"/></xf>" +
        "<xf numFmtId=\"164\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyNumberFormat=\"1\" " +
        "applyBorder=\"1\" applyAlignment=\"1\">" +
        "<alignment horizontal=\"center\" vertical=\"center\"/></xf>" +
        "<xf numFmtId=\"0\" fontId=\"4\" fillId=\"3\" borderId=\"1\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" " +
        "applyBorder=\"1\" applyAlignment=\"1\">" +
        "<alignment horizontal=\"center\" vertical=\"center\"/></xf>" +
        "<xf numFmtId=\"4\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyNumberFormat=\"1\" " +
        "applyBorder=\"1\" applyAlignment=\"1\">" +
        "<alignment horizontal=\"center\" vertical=\"center\"/></xf>" +
        "<xf numFmtId=\"2\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyNumberFormat=\"1\" " +
        "applyBorder=\"1\" applyAlignment=\"1\">" +
        "<alignment horizontal=\"center\" vertical=\"center\"/></xf>" +
        "</cellXfs>" +
        "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>" +
        "</styleSheet>";
}
