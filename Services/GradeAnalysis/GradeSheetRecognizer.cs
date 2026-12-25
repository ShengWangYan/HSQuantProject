using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace HensieyeQuant.Services.GradeAnalysis;

/// <summary>
/// 成绩单结构识别（无 AI）：找表头、姓名/学号列、科目分列。
/// 面向高中常见表头（语文/数学/英语…、总分、学号、姓名）。
/// </summary>
public static class GradeSheetRecognizer
{
    private static readonly string[] NameHeaders =
        ["姓名", "名字", "学生", "学员", "name", "Name"];

    private static readonly string[] NoHeaders =
        ["学号", "考号", "准考证", "编号", "序号", "no", "No", "ID"];

    private static readonly string[] SkipHeaders =
    [
        "班级", "班别", "学校", "年级", "备注", "说明", "教师", "班主任",
        "排名", "名次", "位次", "等第", "等级", "班级排名", "校次",
        "rank", "Rank", "class", "Class",
    ];

    private static readonly string[] TotalHeaders =
        ["总分", "合计", "总成绩", "全科", "total", "Total", "sum", "Sum"];

    private static readonly string[] KnownSubjects =
    [
        "语文", "数学", "英语", "物理", "化学", "生物", "历史", "地理", "政治",
        "道法", "道德与法治", "日语", "俄语", "技术", "信息技术", "通用技术",
        "体育", "音乐", "美术", "科学", "文综", "理综",
    ];

    private static readonly Regex ScoreLike = new(@"^\d+(\.\d+)?$", RegexOptions.Compiled);

    public static GradeSheet Recognize(IReadOnlyList<IReadOnlyList<string>> grid, string sourceName)
    {
        var empty = new GradeSheet { SourceName = sourceName };
        if (grid is null || grid.Count == 0) return empty;

        var headerRow = FindHeaderRow(grid);
        if (headerRow < 0) return empty;

        var header = Pad(grid[headerRow]);
        var nameCol = FindHeaderColumn(header, NameHeaders);
        var noCol = FindHeaderColumn(header, NoHeaders);
        var totalCol = FindHeaderColumn(header, TotalHeaders);

        var subjects = new List<GradeSubjectColumn>();
        for (var c = 0; c < header.Count; c++)
        {
            if (c == nameCol || c == noCol || c == totalCol) continue;
            var title = header[c].Trim();
            if (title.Length == 0) continue;
            if (MatchesAny(title, SkipHeaders)) continue;
            if (MatchesAny(title, NameHeaders) || MatchesAny(title, NoHeaders)) continue;

            if (!LooksLikeSubject(title, grid, headerRow, c)) continue;

            var full = InferFullScore(grid, headerRow, c);
            subjects.Add(new GradeSubjectColumn(c, CleanSubjectName(title), full));
        }

        if (subjects.Count == 0) return empty;

        var students = new List<GradeStudentRow>();
        for (var r = headerRow + 1; r < grid.Count; r++)
        {
            var row = Pad(grid[r], header.Count);
            var name = nameCol is int nc ? row[nc].Trim() : "";
            var no = noCol is int oc ? row[oc].Trim() : "";

            var scores = new List<double?>();
            var anyScore = false;
            foreach (var sub in subjects)
            {
                var value = ParseScore(row[sub.Index]);
                scores.Add(value);
                if (value is not null) anyScore = true;
            }

            if (!anyScore) continue;
            if (name.Length == 0 && no.Length == 0 && !anyScore) continue;

            double? total = totalCol is int tc ? ParseScore(row[tc]) : null;
            if (total is null)
            {
                var sum = 0.0;
                var n = 0;
                foreach (var s in scores)
                {
                    if (s is null) continue;
                    sum += s.Value;
                    n++;
                }
                if (n > 0) total = sum;
            }

            if (name.Length == 0 && no.Length == 0)
                name = "第" + (students.Count + 1) + "行";

            students.Add(new GradeStudentRow(no, name, scores, total));
        }

        return new GradeSheet
        {
            SourceName = sourceName,
            HeaderRowIndex = headerRow,
            NameColumn = nameCol,
            NoColumn = noCol,
            Subjects = subjects,
            Students = students,
        };
    }

    private static int FindHeaderRow(IReadOnlyList<IReadOnlyList<string>> grid)
    {
        var limit = Math.Min(grid.Count, 12);
        var best = -1;
        var bestScore = 0;

        for (var r = 0; r < limit; r++)
        {
            var row = grid[r];
            var score = 0;
            foreach (var cell in row)
            {
                var t = (cell ?? "").Trim();
                if (t.Length == 0) continue;
                if (MatchesAny(t, NameHeaders) || MatchesAny(t, NoHeaders)) score += 3;
                if (MatchesAny(t, TotalHeaders)) score += 2;
                if (KnownSubjects.Any(s => t.Contains(s, StringComparison.Ordinal))) score += 2;
                if (t.Contains("分", StringComparison.Ordinal) && t.Length <= 8) score += 1;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = r;
            }
        }

        return bestScore >= 3 ? best : -1;
    }

    private static int? FindHeaderColumn(IReadOnlyList<string> header, string[] keys)
    {
        for (var i = 0; i < header.Count; i++)
        {
            if (MatchesAny(header[i], keys)) return i;
        }
        return null;
    }

    private static bool LooksLikeSubject(
        string title, IReadOnlyList<IReadOnlyList<string>> grid, int headerRow, int col)
    {
        if (KnownSubjects.Any(s => title.Contains(s, StringComparison.Ordinal))) return true;
        if (title.EndsWith("分", StringComparison.Ordinal) && title.Length <= 6) return true;

        var numeric = 0;
        var total = 0;
        for (var r = headerRow + 1; r < grid.Count && r < headerRow + 40; r++)
        {
            var row = Pad(grid[r], col + 1);
            var cell = row[col].Trim();
            if (cell.Length == 0) continue;
            total++;
            if (ParseScore(cell) is not null) numeric++;
        }

        return total >= 3 && numeric * 2 >= total;
    }

    private static double InferFullScore(
        IReadOnlyList<IReadOnlyList<string>> grid, int headerRow, int col)
    {
        double max = 0;
        for (var r = headerRow + 1; r < grid.Count; r++)
        {
            var row = Pad(grid[r], col + 1);
            var v = ParseScore(row[col]);
            if (v is null) continue;
            if (v.Value > max) max = v.Value;
        }

        if (max <= 0) return 100;
        if (max <= 100) return 100;
        if (max <= 120) return 120;
        if (max <= 150) return 150;
        return Math.Ceiling(max / 10.0) * 10.0;
    }

    private static string CleanSubjectName(string title)
    {
        var t = title.Trim();
        foreach (var suffix in new[] { "成绩", "分数", "得分", "（分）", "(分)" })
        {
            if (t.EndsWith(suffix, StringComparison.Ordinal) && t.Length > suffix.Length)
                t = t[..^suffix.Length].Trim();
        }
        return t.Length > 0 ? t : title.Trim();
    }

    private static bool MatchesAny(string text, string[] keys)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return false;
        foreach (var key in keys)
        {
            if (t.Equals(key, StringComparison.OrdinalIgnoreCase)) return true;
            if (t.Contains(key, StringComparison.OrdinalIgnoreCase) && t.Length <= key.Length + 4)
                return true;
        }
        return false;
    }

    public static double? ParseScore(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return null;
        if (t is "/" or "-" or "—" or "缺" or "缺考" or "请假") return null;

        t = t.Replace("分", "", StringComparison.Ordinal).Trim();
        if (!ScoreLike.IsMatch(t)) return null;
        if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return null;
        if (value < 0 || value > 300) return null;
        return value;
    }

    private static List<string> Pad(IReadOnlyList<string> row, int min = 0)
    {
        var list = row?.Select(c => c ?? "").ToList() ?? [];
        while (list.Count < min) list.Add("");
        return list;
    }
}
