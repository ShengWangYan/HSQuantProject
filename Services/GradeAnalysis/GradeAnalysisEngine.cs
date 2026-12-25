using System;
using System.Collections.Generic;
using System.Linq;

namespace HensieyeQuant.Services.GradeAnalysis;

/// <summary>
/// 高中成绩规则分析引擎（无 AI）：均值/中位/标准差/及格率/优秀率 + 分层建议。
/// </summary>
public static class GradeAnalysisEngine
{
    public static GradeReport Analyze(GradeSheet sheet)
    {
        if (sheet.Students.Count == 0 || sheet.Subjects.Count == 0)
        {
            return new GradeReport
            {
                SourceName = sheet.SourceName,
                Advices = [new GradeAdvice("识别", "未识别到有效成绩列", "warn")],
            };
        }

        var subjectStats = new List<SubjectStats>();
        for (var i = 0; i < sheet.Subjects.Count; i++)
        {
            var sub = sheet.Subjects[i];
            var values = sheet.Students
                .Select(s => s.Scores[i])
                .Where(v => v is not null)
                .Select(v => v!.Value)
                .OrderBy(v => v)
                .ToList();

            if (values.Count == 0) continue;

            var mean = values.Average();
            var median = Median(values);
            var std = StdDev(values, mean);
            var passLine = sub.FullScore * 0.60;
            var excellentLine = sub.FullScore * 0.85;
            var passRate = values.Count(v => v >= passLine) / (double)values.Count;
            var excellentRate = values.Count(v => v >= excellentLine) / (double)values.Count;

            subjectStats.Add(new SubjectStats
            {
                Name = sub.Name,
                FullScore = sub.FullScore,
                Count = values.Count,
                Mean = Round1(mean),
                Median = Round1(median),
                StdDev = Round1(std),
                Max = Round1(values[^1]),
                Min = Round1(values[0]),
                PassRate = passRate,
                ExcellentRate = excellentRate,
                Level = LevelOf(passRate, mean / sub.FullScore, std / sub.FullScore),
            });
        }

        var strongest = subjectStats.OrderByDescending(s => s.Mean / s.FullScore).FirstOrDefault();
        var weakest = subjectStats.OrderBy(s => s.Mean / s.FullScore).FirstOrDefault();

        var multiFail = 0;
        var watch = new List<string>();
        foreach (var student in sheet.Students)
        {
            var fails = 0;
            for (var i = 0; i < sheet.Subjects.Count; i++)
            {
                var score = student.Scores[i];
                if (score is null) continue;
                if (score.Value < sheet.Subjects[i].FullScore * 0.60) fails++;
            }

            if (fails >= 2)
            {
                multiFail++;
                var label = student.Name.Length > 0 ? student.Name : student.No;
                if (label.Length > 0 && watch.Count < 12)
                    watch.Add(label + "（" + fails + " 科）");
            }
        }

        var avgPass = subjectStats.Count > 0 ? subjectStats.Average(s => s.PassRate) : 0;

        return new GradeReport
        {
            SourceName = sheet.SourceName,
            StudentCount = sheet.Students.Count,
            SubjectCount = subjectStats.Count,
            StrongestSubject = strongest?.Name ?? "",
            WeakestSubject = weakest?.Name ?? "",
            AveragePassRate = avgPass,
            MultiFailCount = multiFail,
            Subjects = subjectStats,
            Advices = BuildAdvices(subjectStats, multiFail, avgPass, strongest, weakest),
            WatchList = watch,
        };
    }

    private static List<GradeAdvice> BuildAdvices(
        List<SubjectStats> subjects,
        int multiFail,
        double avgPass,
        SubjectStats? strongest,
        SubjectStats? weakest)
    {
        var list = new List<GradeAdvice>();

        if (avgPass < 0.55)
            list.Add(new GradeAdvice("整体", "全班平均及格率偏低", "warn"));
        else if (avgPass >= 0.85)
            list.Add(new GradeAdvice("整体", "全班及格情况较好", "ok"));

        foreach (var s in subjects)
        {
            if (s.PassRate < 0.50)
                list.Add(new GradeAdvice(s.Name, "及格率 " + Pct(s.PassRate) + "，需补基础", "warn"));
            else if (s.ExcellentRate >= 0.35 && s.PassRate >= 0.80)
                list.Add(new GradeAdvice(s.Name, "优秀率 " + Pct(s.ExcellentRate) + "，可作示范", "ok"));

            if (s.StdDev >= s.FullScore * 0.18)
                list.Add(new GradeAdvice(s.Name, "分化明显，建议分层辅导", "info"));

            if (s.Mean < s.FullScore * 0.55)
                list.Add(new GradeAdvice(s.Name, "均分偏低（" + s.Mean.ToString("0.#") + "）", "warn"));
        }

        if (strongest is not null && weakest is not null &&
            !string.Equals(strongest.Name, weakest.Name, StringComparison.Ordinal) &&
            strongest.Mean / strongest.FullScore - weakest.Mean / weakest.FullScore >= 0.12)
        {
            list.Add(new GradeAdvice(
                "学科",
                "优势「" + strongest.Name + "」／薄弱「" + weakest.Name + "」",
                "info"));
        }

        if (multiFail >= 3)
            list.Add(new GradeAdvice("关注", multiFail + " 人多科不及格", "warn"));
        else if (multiFail > 0)
            list.Add(new GradeAdvice("关注", multiFail + " 人多科未及格", "info"));

        if (list.Count == 0)
            list.Add(new GradeAdvice("结论", "各科表现平稳", "ok"));

        return list.Take(10).ToList();
    }

    private static string LevelOf(double passRate, double meanRatio, double stdRatio)
    {
        if (passRate >= 0.85 && meanRatio >= 0.75) return "优";
        if (passRate >= 0.70 && meanRatio >= 0.65) return "良";
        if (passRate >= 0.55) return "中";
        if (stdRatio >= 0.18) return "分化";
        return "弱";
    }

    private static double Median(IReadOnlyList<double> sorted)
    {
        var n = sorted.Count;
        if (n == 0) return 0;
        if (n % 2 == 1) return sorted[n / 2];
        return (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
    }

    private static double StdDev(IReadOnlyList<double> values, double mean)
    {
        if (values.Count <= 1) return 0;
        var sum = 0.0;
        foreach (var v in values)
        {
            var d = v - mean;
            sum += d * d;
        }
        return Math.Sqrt(sum / (values.Count - 1));
    }

    private static double Round1(double v) => Math.Round(v, 1);

    private static string Pct(double rate) => (rate * 100).ToString("0") + "%";
}
