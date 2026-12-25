using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// 学生名单导入的文件读取层。
///
/// 网页端用 SheetJS 读 xlsx、用 mammoth 读 docx，都是浏览器端库；
/// 桌面端不引入任何第三方包，自己实现：
///   · xlsx → XlsxReader（ZipArchive + XDocument）
///   · docx → 本文件（同样是 zip，正文在 word/document.xml，文本在 &lt;w:t&gt; 里）
///   · txt/csv → UTF-8 文本
///
/// 三种来源最终都汇成"一行一个学生"的文本，再交给 StudentListParser，
/// 保证与网页端 parseDocument() 的输入形态一致。
/// </summary>
public static class DocumentReader
{
    private static readonly XNamespace W =
        "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public enum Kind
    {
        Unknown,
        Xlsx,
        Docx,
        Text,
    }

    /// <summary>
    /// 判断文件真实类型。
    ///
    /// 优先看文件头：xlsx 与 docx 都是 zip（PK\x03\x04），
    /// 光看扩展名会误判（用户把 xlsx 改名成 .docx 很常见），
    /// 所以打开 zip 看里面是 xl/ 还是 word/。
    /// </summary>
    public static Kind Detect(byte[]? data, string? fileName)
    {
        var name = (fileName ?? "").ToLowerInvariant();

        if (data is { Length: >= 4 } && data[0] == 0x50 && data[1] == 0x4B)
        {
            try
            {
                using var stream = new MemoryStream(data);
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

                if (zip.GetEntry("word/document.xml") is not null) return Kind.Docx;
                if (zip.GetEntry("xl/workbook.xml") is not null) return Kind.Xlsx;

                foreach (var entry in zip.Entries)
                {
                    var n = entry.FullName;
                    if (n.StartsWith("xl/", StringComparison.OrdinalIgnoreCase)) return Kind.Xlsx;
                    if (n.StartsWith("word/", StringComparison.OrdinalIgnoreCase)) return Kind.Docx;
                }
            }
            catch
            {
                // 坏 zip：落到扩展名判断
            }
        }

        if (name.EndsWith(".xlsx") || name.EndsWith(".xlsm")) return Kind.Xlsx;
        if (name.EndsWith(".docx")) return Kind.Docx;
        return Kind.Text;
    }

    /// <summary>读成"一行一个学生"的文本行。任何异常都返回空列表，绝不抛。</summary>
    public static List<string> ReadLines(byte[]? data, string? fileName) =>
        Detect(data, fileName) switch
        {
            Kind.Xlsx => XlsxReader.ReadLines(data!),
            Kind.Docx => ReadDocxLines(data),
            _ => SplitTextLines(data),
        };

    /// <summary>读文件并直接解析成学生名单（导入功能的入口）</summary>
    public static List<StudentImportRow> ParseStudents(byte[]? data, string? fileName) =>
        StudentListParser.Parse(string.Join("\n", ReadLines(data, fileName)));

    private static List<string> ReadDocxLines(byte[]? data)
    {
        var lines = new List<string>();
        if (data is null || data.Length == 0) return lines;

        try
        {
            using var stream = new MemoryStream(data);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            var entry = zip.GetEntry("word/document.xml");
            if (entry is null) return lines;

            XDocument doc;
            using (var s = entry.Open())
            {
                try { doc = XDocument.Load(s); }
                catch { return lines; }
            }

            // 按 <w:p>（段落）分行；表格单元格里的段落也会按文档顺序取到，
            // 与网页端 mammoth 抽出来的文本形态一致。
            foreach (var paragraph in doc.Descendants(W + "p"))
            {
                var text = "";
                foreach (var run in paragraph.Descendants(W + "t")) text += run.Value;
                text = text.Trim();
                if (text.Length > 0) lines.Add(text);
            }
        }
        catch
        {
            return new List<string>();
        }

        return lines;
    }

    private static List<string> SplitTextLines(byte[]? data)
    {
        var lines = new List<string>();
        if (data is null || data.Length == 0) return lines;

        string text;
        try
        {
            text = Encoding.UTF8.GetString(data);
        }
        catch
        {
            return lines;
        }

        text = text.TrimStart('\uFEFF');   // 去掉 UTF-8 BOM，否则首行会多一个不可见字符
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 0) lines.Add(line);
        }
        return lines;
    }
}
