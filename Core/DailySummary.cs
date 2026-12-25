using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using HensieyeQuant.Models;
using HensieyeQuant.Services;

namespace HensieyeQuant.Core;

/// <summary>
/// 每日总结里的一个学生条目。
/// 左列（总分为正）与右列（总分为负）都用它。
/// </summary>
public sealed class DailyStudent
{
    public string No { get; init; } = "";
    public string Name { get; init; } = "";
    public double Total { get; init; }
    public double DayDelta { get; init; }

    public string TotalText => FormatNum(Total);
    public string DayDeltaText => (DayDelta > 0 ? "+" : "") + FormatNum(DayDelta);

    /// <summary>
    /// 带学号的显示名（例如 "0001 张三"）。
    /// 「每日整理」整页与总结播报窗显示的是同一种写法（见 DailyViewPage.MakeRow）。
    /// </summary>
    public string DisplayName => (No.Length > 0 ? No + " " : "") + Name;

    /// <summary>播报窗模板里单独一行的小字：今日增减（例如 "今日 +2"）。</summary>
    public string DayDeltaLabel => "今日 " + DayDeltaText;

    /// <summary>
    /// 播报窗的模板是"一个总分、两条 TextBlock"：绿色一条、红色一条，
    /// 靠这两个 Visibility 二选一显示 —— 所以模板里不调函数、不写转换器。
    /// 总分为 0 归到正分那一列，与服务端的规则一致（total &gt;= 0 进 positive）。
    /// </summary>
    public Microsoft.UI.Xaml.Visibility PositiveVisibility =>
        Total >= 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <inheritdoc cref="PositiveVisibility"/>
    public Microsoft.UI.Xaml.Visibility NegativeVisibility =>
        Total < 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    private static string FormatNum(double v) =>
        v == Math.Floor(v) && Math.Abs(v) < 1e15
            ? ((long)v).ToString()
            : v.ToString("0.##");
}

/// <summary>
/// 今日总结：正分在左、负分在右。
/// </summary>
public sealed class DailySummary
{
    public IReadOnlyList<DailyStudent> Positive { get; init; } = Array.Empty<DailyStudent>();
    public IReadOnlyList<DailyStudent> Negative { get; init; } = Array.Empty<DailyStudent>();

    /// <summary>服务器给的原始日期（可能是 20261002 这种存档文件名写法）。</summary>
    public string Date { get; init; } = "";

    /// <summary>
    /// 界面上直接显示的中文日期：2026年10月2日。
    ///
    /// ★ 服务器给什么写法都得认：存档文件名是 20261002，
    ///   接口里也可能是 2026-10-02 / 2026/10/2 / 2026.10.2。
    ///   认不出来就原样返回，绝不显示成空白。
    /// </summary>
    public string DateText => FormatDate(Date);

    private static string FormatDate(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return "";

        // 20261002 → 2026-10-02
        if (text.Length == 8 && long.TryParse(text, out _))
        {
            text = text[..4] + "-" + text.Substring(4, 2) + "-" + text.Substring(6, 2);
        }

        var parts = text.Replace('/', '-').Replace('.', '-').Split('-');
        if (parts.Length >= 3
            && int.TryParse(parts[0], out var year)
            && int.TryParse(parts[1], out var month)
            && int.TryParse(parts[2], out var day))
        {
            return year + "年" + month + "月" + day + "日";
        }

        // 认不出来就原样返回（能走到这里说明 text 一定非空，前面已挡掉空串）
        return text;
    }

    /// <summary>服务器有没有把这次总结存档成 Data/userdaily/…txt。</summary>
    public bool Saved { get; init; }

    public string FileName { get; init; } = "";

    /// <summary>今天这个账号有没有过任何加减分（没有就不播报）。</summary>
    public bool HasActivity { get; init; }

    public static DailySummary Empty => new();

    public static DailySummary From(JsonObject body)
    {
        return new DailySummary
        {
            Positive = ParseList(JsonHelp.GetArray(body, "positive")),
            Negative = ParseList(JsonHelp.GetArray(body, "negative")),
            Date = JsonHelp.GetString(body, "date"),
            Saved = JsonHelp.GetBool(body, "saved"),
            FileName = JsonHelp.GetString(body, "fileName"),
            HasActivity = JsonHelp.GetBool(body, "hasActivity"),
        };
    }

    private static List<DailyStudent> ParseList(JsonArray? arr)
    {
        var list = new List<DailyStudent>();
        if (arr is null) return list;

        foreach (var node in arr)
        {
            if (node is not JsonObject o) continue;
            list.Add(new DailyStudent
            {
                No = JsonHelp.GetString(o, "no"),
                Name = JsonHelp.GetString(o, "name"),
                Total = QuantSheet.CellNumber(o, "total"),
                DayDelta = QuantSheet.CellNumber(o, "dayDelta"),
            });
        }
        return list;
    }
}

/// <summary>
/// 每日总结的数据层：从服务器拉取今天的总结。
/// </summary>
public sealed class DailyStore
{
    private readonly AuthApi _api;

    public DailyStore(AuthApi api) => _api = api;

    public async Task<DailySummary> LoadAsync(string className)
    {
        try
        {
            var result = await _api.DailySummaryAsync(className).ConfigureAwait(true);
            if (result.Ok && result.Body is not null) return DailySummary.From(result.Body);
        }
        catch
        {
            // 拉不到就算了：返回空的，不打扰使用
        }
        return DailySummary.Empty;
    }
}
