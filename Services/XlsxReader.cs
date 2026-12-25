using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace HensieyeQuant.Services;

/// <summary>
/// 最小 xlsx 读取器：纯 .NET 基础库实现（ZipArchive + XDocument），不需要任何第三方包。
///
/// 用途只有一个 —— 从导入的 Excel 里把文本抠出来，
/// 再用正则提取班级号（与网页端的做法一致）。
/// 因此不做公式计算、不处理样式、不做列位置对齐：只要单元格文本。
///
/// xlsx 的本质是一个 zip，结构如下（本类只读前两个）：
///   xl/sharedStrings.xml   所有文本型单元格的字符串池
///   xl/worksheets/sheet1.xml  第一个工作表的单元格
/// </summary>
public static class XlsxReader
{
    private static readonly XNamespace Main =
        "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    /// <summary>
    /// 读取第一个工作表的所有单元格文本，按行分组。
    /// 输入不是合法 xlsx（用户选错文件、文件损坏、内容被截断）时返回空列表，
    /// **绝不抛异常** —— 导入失败只是没有数据，不能让程序崩掉。
    /// </summary>
    public static List<List<string>> ReadFirstSheet(byte[] data)
    {
        var result = new List<List<string>>();
        if (data is null || data.Length == 0) return result;

        try
        {
            using var stream = new MemoryStream(data);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

            var shared = ReadSharedStrings(zip);

            // 绝大多数 Excel 文件的第一个工作表都在这个固定路径
            var sheet = zip.GetEntry("xl/worksheets/sheet1.xml");
            if (sheet is null)
            {
                // 兜底：文件里第一个 worksheets/*.xml
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase) &&
                        entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    {
                        sheet = entry;
                        break;
                    }
                }
            }
            if (sheet is null) return result;

            XDocument doc;
            using (var s = sheet.Open())
            {
                try { doc = XDocument.Load(s); }
                catch { return result; }
            }

            foreach (var rowElement in doc.Descendants(Main + "row"))
            {
                // ★ 按单元格引用（A1/B1…）对齐列：成绩单里空格很常见，
                //   若不按列号填，后面的科目会对错位。
                var cells = new Dictionary<int, string>();
                var maxCol = -1;
                foreach (var cell in rowElement.Elements(Main + "c"))
                {
                    var col = ColumnIndexFromRef((string?)cell.Attribute("r"));
                    if (col < 0) col = maxCol + 1;
                    cells[col] = ReadCellText(cell, shared);
                    if (col > maxCol) maxCol = col;
                }

                var row = new List<string>(Math.Max(0, maxCol + 1));
                for (var i = 0; i <= maxCol; i++)
                    row.Add(cells.TryGetValue(i, out var text) ? text : "");
                result.Add(row);
            }
        }
        catch
        {
            // ZipArchive 对非 zip 数据会抛 InvalidDataException（"Central Directory corrupt"），
            // 这里连同其它一切解析异常一起吞掉
            return new List<List<string>>();
        }

        return result;
    }

    private static List<string> ReadSharedStrings(ZipArchive zip)
    {
        var list = new List<string>();
        var entry = zip.GetEntry("xl/sharedStrings.xml");
        if (entry is null) return list;

        XDocument doc;
        using (var s = entry.Open())
        {
            try { doc = XDocument.Load(s); }
            catch { return list; }
        }

        foreach (var si in doc.Descendants(Main + "si"))
        {
            // 一个 si 可能被拆成多个 <t>（富文本），要拼起来
            var text = "";
            foreach (var t in si.Descendants(Main + "t"))
            {
                text += t.Value;
            }
            list.Add(text);
        }
        return list;
    }

    /// <summary>"A1" / "BC12" → 0 起列号；解析不了返回 -1。</summary>
    private static int ColumnIndexFromRef(string? cellRef)
    {
        if (string.IsNullOrWhiteSpace(cellRef)) return -1;
        var col = 0;
        var i = 0;
        while (i < cellRef.Length)
        {
            var raw = cellRef[i];
            if (raw is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z')) break;
            var ch = char.ToUpperInvariant(raw);
            col = col * 26 + (ch - 'A' + 1);
            i++;
        }
        return i == 0 ? -1 : col - 1;
    }

    private static string ReadCellText(XElement cell, List<string> shared)
    {
        var type = (string?)cell.Attribute("t") ?? "";

        // t="s" → 值是指向共享字符串池的索引
        if (type == "s")
        {
            var v = cell.Element(Main + "v")?.Value;
            if (int.TryParse(v, out var index) && index >= 0 && index < shared.Count)
            {
                return shared[index];
            }
            return "";
        }

        // t="inlineStr" → 文本直接内嵌
        if (type == "inlineStr")
        {
            var text = "";
            foreach (var t in cell.Descendants(Main + "t")) text += t.Value;
            return text;
        }

        // t="str"（公式结果）与不带 t 的数值，都取 <v>
        return cell.Element(Main + "v")?.Value ?? "";
    }

    /// <summary>
    /// 自由文本里的 2~3 位数字。
    ///
    /// 边界用 (?&lt;![0-9.]) … (?![0-9.]) 而不是 \b，出于两个原因：
    ///
    /// 1) .NET 的 \b 默认按 Unicode 判定，中文算"单词字符"，
    ///    于是 "高一80班" 里 80 前面没有边界、\b 根本匹配不到；
    ///    而网页端 JS 的 \b 只按 ASCII 判定，同样的文本却能匹配到。
    ///    用显式边界，两端行为才一致。
    ///
    /// 2) 把小数点也算进边界，是为了修掉网页端一个真实的误判：
    ///    "2.89" 这种分数，JS 的 \b 会在小数点后匹配到 "89"，
    ///    结果凭空多出一个 89 班。加上小数点边界后就不会了。
    ///
    /// 同时禁止前后是数字，避免从 "1234" 里抠出 "123"。
    /// </summary>
    private static readonly Regex LooseNumber =
        new(@"(?<![0-9.])(\d{2,3})(?![0-9.])", RegexOptions.Compiled);

    /// <summary>形如「80 班」「80班」的完整单元格</summary>
    private static readonly Regex ClassWithSuffix =
        new(@"^(\d{2,3})\s*班$", RegexOptions.Compiled);

    /// <summary>纯 2~3 位整数的完整单元格</summary>
    private static readonly Regex PureNumber =
        new(@"^\d{2,3}$", RegexOptions.Compiled);

    public static List<int> ExtractClassNumbers(string? text, int start, int end)
    {
        var list = new List<int>();
        if (string.IsNullOrEmpty(text)) return list;

        var seen = new HashSet<int>();
        foreach (Match m in LooseNumber.Matches(text))
        {
            if (!TryKeep(m.Groups[1].Value, start, end, seen)) continue;
            list.Add(int.Parse(m.Groups[1].Value));
        }
        return list;
    }

    /// <summary>
    /// 从表格里精确提取班级号 —— 导入功能的主路径。
    ///
    /// 策略分两级，避免把分数当班级：
    ///   1) 优先只认形如「80 班 / 80班」的单元格（最可靠）
    ///   2) 一个都没有时，才退而认「完整单元格就是一个 2~3 位整数」
    /// 像 "2.89"（分数）、"2026-09-21"（日期）这类都进不了这两级。
    /// </summary>
    public static List<int> ExtractClassNumbers(List<List<string>> sheet, int start, int end)
    {
        var withSuffix = new List<int>();
        var withSuffixSeen = new HashSet<int>();
        var plain = new List<int>();
        var plainSeen = new HashSet<int>();

        if (sheet is null) return withSuffix;

        foreach (var row in sheet)
        {
            if (row is null) continue;
            foreach (var raw in row)
            {
                var cell = (raw ?? "").Trim();
                if (cell.Length == 0) continue;

                var suffixMatch = ClassWithSuffix.Match(cell);
                if (suffixMatch.Success)
                {
                    if (TryKeep(suffixMatch.Groups[1].Value, start, end, withSuffixSeen))
                        withSuffix.Add(int.Parse(suffixMatch.Groups[1].Value));
                    continue;
                }

                if (PureNumber.IsMatch(cell) && TryKeep(cell, start, end, plainSeen))
                {
                    plain.Add(int.Parse(cell));
                }
            }
        }

        return withSuffix.Count > 0 ? withSuffix : plain;
    }

    private static bool TryKeep(string text, int start, int end, HashSet<int> seen)
    {
        if (!int.TryParse(text, out var n)) return false;
        if (n < start || n > end) return false;
        return seen.Add(n);
    }

    /// <summary>把整张表拍平成一段文本（返回剩余文本类来源时使用）</summary>
    public static string Flatten(List<List<string>> sheet)
    {
        var parts = new List<string>();
        foreach (var row in sheet)
        {
            foreach (var cell in row)
            {
                if (!string.IsNullOrEmpty(cell)) parts.Add(cell);
            }
        }
        return string.Join("\n", parts);
    }

    /// <summary>
    /// 把每个表格行拍成**一行**文本（单元格之间用空格连接）。
    /// 学生名单导入用这条路径：网页端把 xlsx 转成"一行一个学生"的文本后再解析，
    /// 这里保持一致，否则学号/姓名的提取结果会不一样。
    /// </summary>
    public static List<string> ReadLines(byte[] data)
    {
        var lines = new List<string>();
        var sheet = ReadFirstSheet(data);
        foreach (var row in sheet)
        {
            var text = string.Join(" ", row.Where(c => !string.IsNullOrWhiteSpace(c)));
            text = text.Trim();
            if (text.Length > 0) lines.Add(text);
        }
        return lines;
    }
}
