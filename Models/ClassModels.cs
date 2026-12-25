using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HensieyeQuant.Models;

/// <summary>
/// 班级量化表的列模型与计算规则。
///
/// 这里逐字复刻网页端 head.html / classroom.html 的
/// FIXED_COLS / AUTO_COLS / isScoringColumn / calcTotal / recalcAll。
/// 两个页面的这部分代码是逐字符相同的副本，所以桌面端的班主任与教室工作台
/// 可以共用这一套计算，不需要分叉。
/// </summary>
public static class ClassQuant
{
    public const string KeyTotal = "total";
    public const string KeyRank = "rank";
    public const string KeyDaily = "daily";

    // ---- 缘由 / 评价（老师写完就留在这一行里，随表一起保存、上传、同步到 Excel）----
    /// <summary>缘由（含加减分缘由）</summary>
    public const string KeyReason = "reason";
    /// <summary>表现评价（自定义文字）</summary>
    public const string KeyComment = "comment";
    /// <summary>评价等级：很好 / 良好 / 一般 / 较差 / 很差</summary>
    public const string KeyRating = "rating";
    /// <summary>手动整行标红</summary>
    public const string KeyRed = "red";

    /// <summary>评价等级可选值（顺序 = 从好到差）</summary>
    public static readonly string[] Ratings = { "很好", "良好", "一般", "较差", "很差" };

    /// <summary>默认等级：一般（不标红）</summary>
    public const string DefaultRating = "一般";

    /// <summary>
    /// 等级低到需要整行标红。
    /// ★ 判据只用"老师自己选的等级"，不去猜评价文字里的词 ——
    ///   猜关键词迟早会误判（"不差"里也有个"差"）。
    /// </summary>
    public static bool IsLowRating(string? rating) => rating is "较差" or "很差";

    /// <summary>这一行是否要标红：手动标了，或者等级低。</summary>
    public static bool IsRowFlagged(JsonObject? student)
    {
        if (student is null) return false;
        if (QuantSheet.AsBool(student[KeyRed])) return true;
        return IsLowRating(QuantSheet.AsString(student[KeyRating]));
    }

    /// <summary>固定列（网页端 FIXED_COLS）</summary>
    public static readonly (string Key, string Label, string Type)[] FixedColumns =
    {
        ("no",    "学号", "text"),
        ("name",  "姓名", "text"),
        ("dorm",  "宿舍", "text"),
        (KeyDaily, "日常", "number"),
        // ★ 「缘由」是固定列里的特殊列：格子里放的是按钮（点了写缘由/评价），
        //   不是数据本身，所以类型单独标成 "reason"（它不会被算进总分）。
        (KeyReason, "缘由", "reason"),
    };

    /// <summary>自动计算列（网页端 AUTO_COLS）</summary>
    public static readonly (string Key, string Label, string Type)[] AutoColumns =
    {
        (KeyTotal, "总分", "auto-total"),
        (KeyRank,  "排名", "auto-rank"),
    };

    /// <summary>自定义列 type 值</summary>
    public const string CustomType = "custom";

    /// <summary>
    /// 该列是否计入总分。逐字对应网页端 isScoringColumn()：
    ///   auto-total / auto-rank → false
    ///   text                   → false
    ///   custom                 → 标签不以 '*' 开头才算分
    ///   其它                   → true
    /// </summary>
    public static bool IsScoringColumn(JsonObject? col)
    {
        var type = QuantSheet.AsString(col?["type"]);
        if (type is "auto-total" or "auto-rank") return false;
        if (type == "text") return false;
        if (type == CustomType)
        {
            var label = QuantSheet.AsString(col?["label"]);
            return !label.StartsWith("*", StringComparison.Ordinal);
        }
        return true;
    }

    /// <summary>自定义列是否是纯文本列（网页端用标签以 '*' 开头表示）</summary>
    public static bool IsTextColumn(JsonObject? col) =>
        QuantSheet.AsString(col?["type"]) == CustomType &&
        QuantSheet.AsString(col?["label"]).StartsWith("*", StringComparison.Ordinal);

    public static string ColumnKey(JsonObject? col) => QuantSheet.AsString(col?["key"]);

    public static string ColumnLabel(JsonObject? col) => QuantSheet.AsString(col?["label"]);

    /// <summary>
    /// 复刻 JavaScript 的 parseFloat：
    ///   · 跳过前导空白
    ///   · 解析最长的合法数字前缀（"3.5abc" → 3.5）
    ///   · 解析不出任何数字 → NaN
    /// .NET 的 double.TryParse 对 "3.5abc" 会直接失败，
    /// 和网页端行为不一致，所以单独实现。
    /// </summary>
    private static readonly Regex FloatPrefix =
        new(@"^\s*[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?", RegexOptions.Compiled);

    public static double ParseFloatLike(JsonNode? node)
    {
        if (node is null) return double.NaN;

        // 数值型节点直接用原值，最精确
        if (node is JsonValue value && value.TryGetValue<double>(out var direct))
        {
            return direct;
        }

        var text = QuantSheet.AsString(node);
        if (text.Length == 0) return double.NaN;

        var match = FloatPrefix.Match(text);
        if (!match.Success) return double.NaN;

        return double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : double.NaN;
    }

    /// <summary>复刻网页端 calcTotal()</summary>
    public static double CalcTotal(JsonObject? student, IReadOnlyList<JsonObject> customCols)
    {
        if (student is null) return 0;

        double sum = 0;

        // 固定列里 type == 'number' 的（目前只有 daily）
        foreach (var col in FixedColumns)
        {
            if (col.Type != "number") continue;
            var v = ParseFloatLike(student[col.Key]);
            if (!double.IsNaN(v)) sum += v;
        }

        // 计分的自定义列
        foreach (var col in customCols)
        {
            if (!IsScoringColumn(col)) continue;
            var v = ParseFloatLike(student[ColumnKey(col)]);
            if (!double.IsNaN(v)) sum += v;
        }

        return sum;
    }

    /// <summary>
    /// 复刻网页端 recalcAll()：先算总分，再按总分降序做排名。
    ///
    /// ★ 这里用的是**标准竞技排名**（名次 = 排序位置 + 1），即：
    ///     分数 100 / 90 / 90 / 80  →  名次 1 / 2 / 2 / **4**
    ///   注意它不是「稠密排名」1/2/2/3 —— 年级部子管理表用的才是稠密排名，
    ///   两套规则不一样，改任何一边时别顺手"统一"掉。
    ///
    /// 网页端用 `s.total !== lastScore` 判断"分数变了就换名次"。
    /// 因为已按降序排列，"不相等"等价于"比上一个低"，所以这里用 `<` 判断，
    /// 既完全等价，又避免浮点比较写成 !== 时的精度陷阱。
    /// </summary>
    public static void RecalcAll(IList<JsonObject> students, IReadOnlyList<JsonObject> customCols)
    {
        foreach (var student in students)
        {
            var total = CalcTotal(student, customCols);
            student[KeyTotal] = JsonValue.Create(total);
        }

        var sorted = students.OrderByDescending(s => QuantSheet.CellNumber(s, KeyTotal)).ToList();

        var rank = 0;
        double? lastScore = null;
        for (var i = 0; i < sorted.Count; i++)
        {
            var score = QuantSheet.CellNumber(sorted[i], KeyTotal);
            if (lastScore is null || score < lastScore.Value)
            {
                rank = i + 1;
                lastScore = score;
            }
            sorted[i][KeyRank] = JsonValue.Create(rank);
        }
    }

    /// <summary>
    /// 按名次把行**真正排好**（原地重排 students 的顺序）。
    ///
    /// ★ 和 RecalcAll 里那次排序规则完全一致（同样是稳定排序），区别只在于：
    ///   RecalcAll 排的是临时列表，只给每行写一个名次数字；
    ///   这里排的是真实的行顺序 —— 表格按名次显示，行才会真的"动"起来。
    /// ★ 同分的人保持原有相对位置（OrderByDescending 是稳定排序），
    ///   所以并列的人不会毫无理由地互相跳。
    /// </summary>
    /// <returns>顺序是否真的变了（没变就不用重绘，省掉一次整表刷新）。</returns>
    public static bool SortByRank(IList<JsonObject> students)
    {
        if (students.Count < 2) return false;

        var ordered = students.OrderByDescending(s => QuantSheet.CellNumber(s, KeyTotal)).ToList();

        var moved = false;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (!ReferenceEquals(ordered[i], students[i]))
            {
                moved = true;
                break;
            }
        }
        if (!moved) return false;

        students.Clear();
        foreach (var student in ordered) students.Add(student);
        return true;
    }

    /// <summary>
    /// 重算总分与名次，再按名次把行排好。
    /// 返回顺序是否变化 —— 调用方据此决定要不要整表重绘（让行移动动画播出来）。
    /// </summary>
    public static bool RecalculateAndSort(IList<JsonObject> students,
                                          IReadOnlyList<JsonObject> customCols)
    {
        RecalcAll(students, customCols);
        return SortByRank(students);
    }

    /// <summary>清空所有学生行上的自定义列字段（删除列时用）</summary>
    public static void RemoveColumnFromStudents(IEnumerable<JsonObject> students, string columnKey)
    {
        foreach (var student in students) student.Remove(columnKey);
    }
}

/// <summary>导入解析出来的一行（对应网页端 parseDocument 的返回元素）</summary>
public sealed class StudentImportRow
{
    public string No { get; init; } = "";
    public string Name { get; init; } = "";
    public string Rank { get; init; } = "";

    public bool IsEmpty => No.Length == 0 && Name.Length == 0;

    public string Display => (No.Length > 0 ? No : "—") + "  " + (Name.Length > 0 ? Name : "—")
                           + (Rank.Length > 0 ? "   第 " + Rank + " 名" : "");
}

/// <summary>
/// 学生名单解析。逐字复刻网页端 head.html / classroom.html 的 parseDocument()
/// （两边是逐字符相同的代码），保证导入结果与网页端一致。
/// </summary>
public static class StudentListParser
{
    // ★ 全部用 [0-9] 而不是 \d：
    //   JS 的 \d 只匹配 ASCII 数字，而 .NET 的 \d 连全角「０１２３」都算数字，
    //   用 \d 会让两端在同一份文件上得到不同结果。
    private static readonly Regex NoRegex = new(@"(?<![0-9])([0-9]{4})(?![0-9])", RegexOptions.Compiled);
    private static readonly Regex NameRegex = new(@"[\u4e00-\u9fa5]{2,4}", RegexOptions.Compiled);
    private static readonly Regex NameLabelRegex =
        new(@"^(?:姓名|名字)[：:\s]*([\u4e00-\u9fa5]{2,4})", RegexOptions.Compiled);
    private static readonly Regex RankInLabel =
        new(@"第\s*([0-9]{1,3})\s*名", RegexOptions.Compiled);
    private static readonly Regex RankAfterPaiMing =
        new(@"排名[：:\s]*([0-9]{1,3})", RegexOptions.Compiled);
    private static readonly Regex RankAfterMingCi =
        new(@"名次[：:\s]*([0-9]{1,3})", RegexOptions.Compiled);

    private static readonly Regex HeaderLike =
        new(@"学号|姓名|排名|名次|班级|序号|成绩|总分", RegexOptions.Compiled);
    private static readonly Regex HasFourDigits = new(@"[0-9]{4}", RegexOptions.Compiled);
    private static readonly Regex SeparatorLine =
        new(@"^[\s\-—_=]+$", RegexOptions.Compiled);

    private static readonly string[] BlackList =
    {
        "姓名", "学号", "班级", "排名", "名次", "成绩", "总分", "序号", "备注",
        "性别", "男生", "女生", "年级", "学校", "科目", "分数", "考试", "期中", "期末", "月考",
    };

    public static List<StudentImportRow> Parse(string? text)
    {
        var results = new List<StudentImportRow>();
        if (string.IsNullOrEmpty(text)) return results;

        var lines = text.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        var seenNo = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in lines)
        {
            // 表头行（含关键字且没有 4 位数学号）直接跳过
            if (HeaderLike.IsMatch(line) && !HasFourDigits.IsMatch(line)) continue;
            if (SeparatorLine.IsMatch(line)) continue;

            var no = "";
            var noMatch = NoRegex.Match(line);
            if (noMatch.Success) no = noMatch.Groups[1].Value;

            var rank = "";
            foreach (var pattern in new[] { RankInLabel, RankAfterPaiMing, RankAfterMingCi })
            {
                var m = pattern.Match(line);
                if (m.Success) { rank = m.Groups[1].Value; break; }
            }

            var name = "";
            var labelMatch = NameLabelRegex.Match(line);
            if (labelMatch.Success)
            {
                name = labelMatch.Groups[1].Value;
            }
            else
            {
                foreach (Match candidate in NameRegex.Matches(line))
                {
                    var value = candidate.Value;
                    if (BlackList.Contains(value, StringComparer.Ordinal)) continue;
                    if (value.Length is < 2 or > 4) continue;
                    name = value;
                    break;
                }
            }

            if (no.Length == 0 && name.Length == 0) continue;
            if (no.Length > 0 && !seenNo.Add(no)) continue;

            results.Add(new StudentImportRow { No = no, Name = name, Rank = rank });
        }

        return results;
    }
}
