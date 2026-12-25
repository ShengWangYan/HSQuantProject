using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HensieyeQuant.Services;

/// <summary>
/// 本地续用统计（实验 B / 4 周验证），不上传服务器。
/// 文件：%LOCALAPPDATA%\HensieyeQuant\experiment-retention.json
/// </summary>
public sealed class ExperimentRetentionStats
{
    private static readonly object Gate = new();
    private static ExperimentRetentionStats? _current;

    [JsonPropertyName("scoringDays")]
    public List<string> ScoringDays { get; set; } = new();

    [JsonPropertyName("cloudSaveDays")]
    public List<string> CloudSaveDays { get; set; } = new();

    [JsonPropertyName("submissionPackCount")]
    public int SubmissionPackCount { get; set; }

    [JsonPropertyName("firstSeenUnix")]
    public long FirstSeenUnix { get; set; }

    public static ExperimentRetentionStats Current
    {
        get
        {
            lock (Gate)
            {
                _current ??= Load();
                return _current;
            }
        }
    }

    private static string FilePath()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(root, AppPaths.FolderName, "experiment-retention.json");
    }

    private static ExperimentRetentionStats Load()
    {
        try
        {
            var path = FilePath();
            if (!File.Exists(path)) return new ExperimentRetentionStats { FirstSeenUnix = NowUnix() };

            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<ExperimentRetentionStats>(json);
            if (parsed is null) return new ExperimentRetentionStats { FirstSeenUnix = NowUnix() };
            if (parsed.FirstSeenUnix <= 0) parsed.FirstSeenUnix = NowUnix();
            return parsed;
        }
        catch
        {
            return new ExperimentRetentionStats { FirstSeenUnix = NowUnix() };
        }
    }

    private void Save()
    {
        lock (Gate)
        {
            try
            {
                var path = FilePath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var json = JsonSerializer.Serialize(this);
                File.WriteAllText(path, json);
                _current = this;
            }
            catch
            {
                // 统计失败不能影响主流程
            }
        }
    }

    private static long NowUnix() =>
        DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static string Today() =>
        DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void TouchDay(List<string> list)
    {
        var day = Today();
        if (!list.Contains(day)) list.Add(day);
        TrimOld(list);
    }

    private static void TrimOld(List<string> list)
    {
        var cutoff = DateTime.Now.Date.AddDays(-120).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        list.RemoveAll(d => string.CompareOrdinal(d, cutoff) < 0);
    }

    public void RecordScoringDay()
    {
        TouchDay(ScoringDays);
        Save();
    }

    public void RecordCloudSaveDay()
    {
        TouchDay(CloudSaveDays);
        Save();
    }

    public void RecordSubmissionPack()
    {
        SubmissionPackCount++;
        Save();
    }

    public int CountDaysInLast(int days, List<string> source)
    {
        var from = DateTime.Now.Date.AddDays(-(days - 1));
        return source.Count(d =>
        {
            if (!DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed))
                return false;
            return parsed.Date >= from;
        });
    }

    /// <summary>实验看板用的一行摘要（班主任端导出面板展示）。</summary>
    public string SummaryLine()
    {
        var score28 = CountDaysInLast(28, ScoringDays);
        var cloud28 = CountDaysInLast(28, CloudSaveDays);
        return string.Format(
            CultureInfo.CurrentCulture,
            Loc.T("experiment.retentionSummary"),
            score28,
            cloud28,
            SubmissionPackCount);
    }
}