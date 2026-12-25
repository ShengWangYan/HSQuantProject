using System.Collections.Generic;

namespace HensieyeQuant.Services.GradeAnalysis;

/// <summary>识别出的一列科目成绩。</summary>
public sealed record GradeSubjectColumn(int Index, string Name, double FullScore);

/// <summary>一名学生的一行成绩。</summary>
public sealed record GradeStudentRow(
    string No,
    string Name,
    IReadOnlyList<double?> Scores,
    double? Total);

/// <summary>识别后的成绩表结构。</summary>
public sealed class GradeSheet
{
    public string SourceName { get; init; } = "";
    public int HeaderRowIndex { get; init; }
    public int? NameColumn { get; init; }
    public int? NoColumn { get; init; }
    public IReadOnlyList<GradeSubjectColumn> Subjects { get; init; } = [];
    public IReadOnlyList<GradeStudentRow> Students { get; init; } = [];
}

/// <summary>单科统计。</summary>
public sealed class SubjectStats
{
    public string Name { get; init; } = "";
    public double FullScore { get; init; }
    public int Count { get; init; }
    public double Mean { get; init; }
    public double Median { get; init; }
    public double StdDev { get; init; }
    public double Max { get; init; }
    public double Min { get; init; }
    public double PassRate { get; init; }
    public double ExcellentRate { get; init; }
    public string Level { get; init; } = "";
}

/// <summary>一条分析建议（短标签，不作教程）。</summary>
public sealed record GradeAdvice(string Tag, string Text, string Severity);

/// <summary>整份成绩单的分析结果。</summary>
public sealed class GradeReport
{
    public string SourceName { get; init; } = "";
    public int StudentCount { get; init; }
    public int SubjectCount { get; init; }
    public string StrongestSubject { get; init; } = "";
    public string WeakestSubject { get; init; } = "";
    public double AveragePassRate { get; init; }
    public int MultiFailCount { get; init; }
    public IReadOnlyList<SubjectStats> Subjects { get; init; } = [];
    public IReadOnlyList<GradeAdvice> Advices { get; init; } = [];
    public IReadOnlyList<string> WatchList { get; init; } = [];
}
