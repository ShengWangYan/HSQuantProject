using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace HensieyeQuant.Services;

/// <summary>
/// 表格导出的其它三种格式：CSV / Excel 2003（SpreadsheetML）/ Word（docx）。
/// （xlsx 由 <see cref="XlsxWriter"/> 负责，那是个手写的 OOXML 包。）
///
/// ★ 三个的共同点：都吃同一份"导出表格"（<see cref="ClassSheetStore.BuildGrid"/>），
///   所以四种格式的内容**完全一致** —— 换格式不会换数据。
/// ★ 都不依赖第三方库：CSV 自己拼，SpreadsheetML 是纯 XML，
///   docx 用 BCL 自带的 ZipArchive 打一个最小 OOXML 包。
/// </summary>
internal static class TableExporters
{
    // ============================================================
    //  CSV
    // ============================================================

    /// <summary>
    /// 逗号分隔文本。
    ///
    /// ★ 一定要带 UTF-8 BOM：不带的话 Excel 会按系统本地编码去读，
    ///   中文全变乱码 —— 这是 CSV 最常见的坑。
    /// </summary>
    public static byte[] Csv(IReadOnlyList<string> header, IReadOnlyList<object?[]> rows)
    {
        var sb = new StringBuilder();

        WriteCsvLine(sb, header.Cast<object?>());
        foreach (var row in rows) WriteCsvLine(sb, row);

        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());

        var result = new byte[bom.Length + body.Length];
        Buffer.BlockCopy(bom, 0, result, 0, bom.Length);
        Buffer.BlockCopy(body, 0, result, bom.Length, body.Length);

        return result;
    }

    private static void WriteCsvLine(StringBuilder sb, IEnumerable<object?> cells)
    {
        var first = true;

        foreach (var cell in cells)
        {
            if (!first) sb.Append(',');
            first = false;

            sb.Append(EscapeCsv(CellText(cell)));
        }

        sb.Append("\r\n");
    }

    /// <summary>含逗号 / 引号 / 换行的单元格要用双引号包起来，内部的引号写成两个。</summary>
    private static string EscapeCsv(string text)
    {
        var needsQuote = text.IndexOf(',') >= 0
                      || text.IndexOf('"') >= 0
                      || text.IndexOf('\r') >= 0
                      || text.IndexOf('\n') >= 0;

        return needsQuote ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
    }

    // ============================================================
    //  xls（Excel 97-2003 直接认的 SpreadsheetML 2003）
    // ============================================================

    /// <summary>
    /// Excel 2003 的 SpreadsheetML（纯 XML，扩展名仍是 .xls）。
    ///
    /// ★ 为什么不写真正的老式 xls：那是 BIFF 二进制格式，要按字节拼，
    ///   为一个"兼容旧版"的选项写一套二进制写入器并不划算。
    /// ★ 为什么不干脆把 xlsx 换个扩展名叫 .xls：Excel 会弹
    ///   "格式与扩展名不符，文件可能已损坏"的警告 —— 用户会以为文件坏了。
    ///   SpreadsheetML 是微软自己定义的、Excel 原生认的格式，
    ///   扩展名 .xls、双击直接打开、没有任何警告。
    /// </summary>
    public static byte[] Xls(
        string sheetName,
        string title,
        string meta,
        IReadOnlyList<string> header,
        IReadOnlyList<object?[]> rows)
    {
        var sb = new StringBuilder();

        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n");
        sb.Append("<?mso-application progid=\"Excel.Sheet\"?>\r\n");
        sb.Append("<Workbook xmlns=\"urn:schemas-microsoft-com:office:spreadsheet\"\r\n");
        sb.Append("          xmlns:ss=\"urn:schemas-microsoft-com:office:spreadsheet\">\r\n");

        // 两种样式：表头（粗体 + 浅蓝底）与说明行（灰色小字）
        sb.Append("<Styles>\r\n");
        sb.Append("<Style ss:ID=\"head\"><Font ss:Bold=\"1\"/>");
        sb.Append("<Interior ss:Color=\"#E8EEF7\" ss:Pattern=\"Solid\"/></Style>\r\n");
        sb.Append("<Style ss:ID=\"meta\"><Font ss:Color=\"#666666\" ss:Size=\"10\"/></Style>\r\n");
        sb.Append("</Styles>\r\n");

        sb.Append("<Worksheet ss:Name=\"").Append(Xml(sheetName)).Append("\">\r\n<Table>\r\n");

        AppendTextRow(sb, title, "head");
        AppendTextRow(sb, meta, "meta");

        // 表头行
        sb.Append("<Row>");
        foreach (var name in header)
        {
            sb.Append("<Cell ss:StyleID=\"head\"><Data ss:Type=\"String\">")
              .Append(Xml(name))
              .Append("</Data></Cell>");
        }
        sb.Append("</Row>\r\n");

        // 数据行：数值写成 Number，Excel 里能直接求和/排序
        foreach (var row in rows)
        {
            sb.Append("<Row>");

            foreach (var cell in row)
            {
                if (cell is double number)
                {
                    sb.Append("<Cell><Data ss:Type=\"Number\">")
                      .Append(number.ToString("0.####", CultureInfo.InvariantCulture))
                      .Append("</Data></Cell>");
                }
                else
                {
                    sb.Append("<Cell><Data ss:Type=\"String\">")
                      .Append(Xml(CellText(cell)))
                      .Append("</Data></Cell>");
                }
            }

            sb.Append("</Row>\r\n");
        }

        sb.Append("</Table>\r\n</Worksheet>\r\n</Workbook>\r\n");

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static void AppendTextRow(StringBuilder sb, string text, string style)
    {
        sb.Append("<Row><Cell ss:StyleID=\"").Append(style)
          .Append("\"><Data ss:Type=\"String\">").Append(Xml(text))
          .Append("</Data></Cell></Row>\r\n");
    }

    // ============================================================
    //  docx（最小 OOXML 包 + 一张表格）
    // ============================================================

    /// <summary>
    /// Word 文档（.docx）。
    ///
    /// ★ 为什么值得单独做一个：老师拿到名单常常是要**打印**或者**丢进群里**，
    ///   Word 文档比表格文件更适合这两件事（套页眉、写批注、发群里直接能看）。
    /// ★ 包结构只要三个部件：[Content_Types].xml、_rels/.rels、word/document.xml。
    ///   少任何一个 Word 都会说"文件已损坏"。
    /// ★ 页面设成横向：表格列数多，纵向排会挤成一团。
    /// </summary>
    public static byte[] Docx(
        string title,
        string meta,
        IReadOnlyList<string> header,
        IReadOnlyList<object?[]> rows)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddPart(zip, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/word/document.xml\" " +
                "ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                "</Types>");

            AddPart(zip, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" " +
                "Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" " +
                "Target=\"word/document.xml\"/>" +
                "</Relationships>");

            AddPart(zip, "word/document.xml", DocumentXml(title, meta, header, rows));
        }

        return buffer.ToArray();
    }

    private static void AddPart(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);

        using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);

        stream.Write(bytes, 0, bytes.Length);
    }

    private static string DocumentXml(
        string title,
        string meta,
        IReadOnlyList<string> header,
        IReadOnlyList<object?[]> rows)
    {
        var sb = new StringBuilder();

        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">");
        sb.Append("<w:body>");

        sb.Append(Paragraph(title, bold: true, halfPoints: 32));
        sb.Append(Paragraph(meta, bold: false, halfPoints: 16));

        sb.Append("<w:tbl><w:tblPr><w:tblBorders>");
        foreach (var side in new[] { "top", "left", "bottom", "right", "insideH", "insideV" })
        {
            sb.Append("<w:").Append(side).Append(" w:val=\"single\" w:sz=\"4\" w:color=\"9A9A9A\"/>");
        }
        sb.Append("</w:tblBorders></w:tblPr>");

        sb.Append("<w:tr>");
        foreach (var name in header) sb.Append(Cell(name, bold: true));
        sb.Append("</w:tr>");

        foreach (var row in rows)
        {
            sb.Append("<w:tr>");
            foreach (var cell in row) sb.Append(Cell(CellText(cell), bold: false));
            sb.Append("</w:tr>");
        }

        sb.Append("</w:tbl>");

        // 页面设置：A4 横向（列多，纵向会挤）
        sb.Append("<w:sectPr>");
        sb.Append("<w:pgSz w:w=\"16838\" w:h=\"11906\" w:orient=\"landscape\"/>");
        sb.Append("<w:pgMar w:top=\"1134\" w:right=\"1134\" w:bottom=\"1134\" w:left=\"1134\"/>");
        sb.Append("</w:sectPr>");

        sb.Append("</w:body></w:document>");

        return sb.ToString();
    }

    private static string Paragraph(string text, bool bold, int halfPoints)
    {
        var sb = new StringBuilder();

        sb.Append("<w:p><w:pPr><w:rPr>");
        sb.Append("<w:sz w:val=\"").Append(halfPoints).Append("\"/>");
        if (bold) sb.Append("<w:b/>");
        sb.Append("</w:rPr></w:pPr>");

        sb.Append("<w:r><w:rPr>");
        sb.Append("<w:sz w:val=\"").Append(halfPoints).Append("\"/>");
        if (bold) sb.Append("<w:b/>");
        sb.Append("</w:rPr><w:t xml:space=\"preserve\">").Append(Xml(text)).Append("</w:t></w:r>");

        sb.Append("</w:p>");

        return sb.ToString();
    }

    private static string Cell(string text, bool bold)
    {
        var sb = new StringBuilder();

        sb.Append("<w:tc><w:tcPr><w:tcW w:w=\"0\" w:type=\"auto\"/></w:tcPr>");
        sb.Append("<w:p><w:pPr><w:rPr>");
        if (bold) sb.Append("<w:b/>");
        sb.Append("</w:rPr></w:pPr>");

        sb.Append("<w:r><w:rPr>");
        if (bold) sb.Append("<w:b/>");
        sb.Append("</w:rPr><w:t xml:space=\"preserve\">").Append(Xml(text)).Append("</w:t></w:r>");

        sb.Append("</w:p></w:tc>");

        return sb.ToString();
    }

    // ============================================================
    //  公共辅助
    // ============================================================

    /// <summary>单元格 → 文本：数字去掉多余小数位，空值给空串。</summary>
    private static string CellText(object? cell) => cell switch
    {
        null => "",
        double number => number.ToString("0.####", CultureInfo.InvariantCulture),
        _ => cell.ToString() ?? "",
    };

    /// <summary>XML 转义（四种格式里 CSV 之外的三个都要用）。</summary>
    private static string Xml(string? text) => (text ?? "")
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;")
        .Replace("\"", "&quot;");
}
