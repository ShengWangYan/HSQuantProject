using System;
using System.IO;
using System.Text.Json.Nodes;

namespace HensieyeQuant.Services;

/// <summary>
/// 习惯回路：连续使用天数（Duolingo 连胜式）。
///
/// ★ 每天第一次打开软件时记一笔；中间断一天就从头开始。
///   连续的天数越多，说明老师越离不开它 —— 这是"留存"最直观的那把尺。
/// ★ 只存本机一份 streak.json，不分账号（与 announcement.json 同一口径）：
///   这是"这台机器上的人每天有没有打开"的事实，跟账号无关。
/// ★ 全程 try/catch：记不上最多是"今天没记到"，绝不影响软件启动。
/// </summary>
public static class Streak
{
    private static string FilePath => Path.Combine(LocalData.Root, "streak.json");

    /// <summary>当前连续天数（今天已记入）。</summary>
    public static int Current { get; private set; }

    /// <summary>历史最长连续天数。</summary>
    public static int Best { get; private set; }

    /// <summary>今天是不是第一次打开（界面可据此弹一句"第 N 天"的鼓励）。</summary>
    public static bool IsFirstOpenToday { get; private set; }

    /// <summary>启动时调用：把"今天打开过"记下来，并算出当前连胜。</summary>
    public static void RecordOpen()
    {
        try
        {
            var today = DateTime.Today;
            var todayKey = today.ToString("yyyy-MM-dd");
            var yesterdayKey = today.AddDays(-1).ToString("yyyy-MM-dd");

            var last = "";
            var days = 0;
            var best = 0;

            var node = LocalData.ReadObject(FilePath);
            if (node is not null)
            {
                last = node["last"]?.GetValue<string>() ?? "";
                days = node["days"]?.GetValue<int>() ?? 0;
                best = node["best"]?.GetValue<int>() ?? 0;
            }

            if (last == todayKey)
            {
                // 今天已经记过：保持原值，不再重写
                IsFirstOpenToday = false;
            }
            else
            {
                IsFirstOpenToday = true;
                days = (last == yesterdayKey) ? days + 1 : 1;
                if (days > best) best = days;

                LocalData.Write(FilePath, new JsonObject
                {
                    ["last"] = todayKey,
                    ["days"] = days,
                    ["best"] = best,
                });
            }

            Current = days;
            Best = best;
        }
        catch
        {
            // 读不到 / 写不进都当"第 1 天"继续，绝不拖垮启动
            Current = Math.Max(1, Current);
            Best = Math.Max(1, Best);
        }
    }
}
