using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// 班级周报的"事实"来源：从一张班级表算出交给 AI 的数据清单，
/// 以及 AI 不可用时拼出的本地版本。
///
/// ★ 为什么要独立成一个模块：周报有**两个**触发点 ——
///   ① 打开表格页时；② 定时器到点时（那一刻表格页可能根本没打开）。
///   两处必须用同一套数据和同一套段落结构，否则同一天生成的两份会不一样。
///
/// ★ 结构必须与 AI 输出对齐：正文是按【小标题】分段渲染的（见 ClassQuantPage.RenderReport），
///   本地版要是格式不对，就排不出段落和表格。
/// </summary>
internal static class ReportFacts
{
    /// <summary>周报里用到的学生一行（姓名 / 总分 / 排名）。</summary>
    public sealed record Row(string Name, double Total, long Rank);

    /// <summary>按总分从高到低排出全班。</summary>
    public static List<Row> OrderedStudents(QuantSheet? sheet)
    {
        if (sheet is null) return new List<Row>();

        return sheet.Students
            .Select(s => new Row(
                QuantSheet.Cell(s, "name"),
                QuantSheet.CellNumber(s, ClassQuant.KeyTotal),
                QuantSheet.AsLong(s[ClassQuant.KeyRank])))
            .OrderByDescending(r => r.Total)
            .ToList();
    }

    /// <summary>
    /// 交给 AI 的"事实清单"。
    ///
    /// ★ 为什么先算好再给模型：模型只该看到**已经算准的结论**，
    ///   不该让它自己做加减和排名 —— 那样既费 token，又可能算错。
    /// </summary>
    public static string Build(QuantSheet? sheet)
    {
        if (sheet is null || sheet.Students.Count == 0) return "";

        var rows = OrderedStudents(sheet);
        var sum = rows.Sum(r => r.Total);
        var average = rows.Count > 0 ? sum / rows.Count : 0;

        var lines = new List<string>
        {
            "学生总数：" + rows.Count + " 人",
            "总分合计：" + Number(sum),
            "平均分：" + Number(average),
            "最高分：" + Number(rows[0].Total) + "（" + Name(rows[0].Name) + "）",
            "最低分：" + Number(rows[^1].Total) + "（" + Name(rows[^1].Name) + "）",
            "总分前五：" + string.Join("；", rows.Take(5).Select(r => Name(r.Name) + " " + Number(r.Total))),
            "总分后五：" + string.Join("；", rows.TakeLast(5).Select(r => Name(r.Name) + " " + Number(r.Total))),
        };

        // 各列（考核项）的平均值：让模型能看出"哪一项整体偏弱"
        var byColumn = new List<string>();

        foreach (var col in ClassQuant.FixedColumns)
        {
            if (col.Key is "no" or "name" or "dorm" or ClassQuant.KeyReason) continue;
            if (col.Type != "number") continue;

            AppendColumnAverage(sheet, col.Key, col.Label, byColumn);
        }

        foreach (var col in sheet.Columns)
        {
            var key = ClassQuant.ColumnKey(col);
            var label = ClassQuant.ColumnLabel(col);
            if (ClassQuant.IsTextColumn(col)) continue;

            AppendColumnAverage(sheet, key, label, byColumn);
        }

        if (byColumn.Count > 0) lines.Add("各项平均：" + string.Join("；", byColumn));

        lines.Add("统计时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));

        return string.Join("\n", lines);
    }

    private static void AppendColumnAverage(QuantSheet sheet, string key, string label, List<string> into)
    {
        double total = 0;
        var counted = 0;

        foreach (var student in sheet.Students)
        {
            var value = ClassQuant.ParseFloatLike(student[key]);
            if (double.IsNaN(value)) continue;

            total += value;
            counted++;
        }

        if (counted > 0) into.Add(label + "平均 " + Number(total / counted));
    }

    /// <summary>
    /// AI 不可用时的本地版本：同样的四段结构，只有文字朴素一些。
    /// ★ 有它，周报功能就不会因为第三方挂了而整个失效。
    /// </summary>
    public static string Local(QuantSheet? sheet)
    {
        var rows = OrderedStudents(sheet);
        if (rows.Count == 0) return "";

        var sum = rows.Sum(r => r.Total);
        var average = sum / rows.Count;

        var sb = new StringBuilder();

        sb.AppendLine(Loc.T("report.mark.summary"));
        sb.AppendLine(Loc.T("report.localSummary",
            rows.Count, Number(sum), Number(average),
            Number(rows[0].Total), Name(rows[0].Name),
            Number(rows[^1].Total), Name(rows[^1].Name)));
        sb.AppendLine();

        sb.AppendLine(Loc.T("report.mark.good"));
        sb.AppendLine(Loc.T("report.localGood",
            string.Join("、", rows.Take(3).Select(r => Name(r.Name) + "（" + Number(r.Total) + "）"))));
        sb.AppendLine();

        sb.AppendLine(Loc.T("report.mark.watch"));
        sb.AppendLine(Loc.T("report.localWatch",
            string.Join("、", rows.TakeLast(3).Select(r => Name(r.Name) + "（" + Number(r.Total) + "）"))));
        sb.AppendLine();

        sb.AppendLine(Loc.T("report.mark.advice"));
        sb.AppendLine(Loc.T("report.localAdvice"));

        return sb.ToString().Trim();
    }

    /// <summary>周报标题栏/文件名还原出来的时间显示用。</summary>
    public static string Name(string name) => name.Length > 0 ? name : "（未填姓名）";

    private static string Number(double value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);
}
