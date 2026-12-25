using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace HensieyeQuant.Services;

/// <summary>
/// 界面文案的翻译服务。
///
/// 用法：
///   · 代码里        Loc.T("nav.sheets")
///   · XAML 里       {x:Bind L('nav.sheets')}   （L 是页面里那个一行方法，转调这里）
///   · 带参数        Loc.T("reason.exported", fileName)   ← 文案里写 {0}
///
/// ★ 词条放在**程序目录的 Strings\&lt;语言&gt;.json**（key → 文本），
///   不编译进 exe。这样改文案、审校译文都不用重新编译：
///   直接编辑 json、重开软件即可。
///
/// ★ 缺词兜底顺序：当前语言 → 中文 → key 本身。
///   所以译文没跟上时显示的是中文而不是空白；连中文都没有才会露出 key，
///   一眼就能看出漏了哪一条（不会静默显示成空字符串）。
///
/// ★ 语言切换后会重建界面（见 SettingsPage / MainWindow.ApplyLanguage），
///   因此取词不必计较开销：每次构造页面读一次字典就够。
///
/// ★ 为什么不用 WinUI 自带的 .resw + x:Uid：
///   那套资源系统要改 x:Uid、而且运行时换语言通常得重启应用；
///   这里要求"选完语言当场整屏变"，所以自己拿一份字典最直接。
/// </summary>
internal static class Loc
{
    /// <summary>支持的语言。Code 是 BCP-47，Name 用**该语言自己**的写法（语言名不翻译）。</summary>
    public static readonly (string Code, string Name)[] Supported =
    {
        ("zh-CN", "简体中文（中国大陆）"),
        ("en-US", "English (United States)"),
        ("ja-JP", "日本語（日本）"),
        ("ko-KR", "한국어（대한민국）"),
    };

    /// <summary>兜底语言：译文缺词时用它。</summary>
    private const string FallbackCode = "zh-CN";

    private static readonly object Gate = new();
    private static Dictionary<string, string> _map = new();
    private static Dictionary<string, string> _fallback = new();

    /// <summary>当前语言（永远是 Supported 里的某一个）。</summary>
    public static string Current { get; private set; } = FallbackCode;

    /// <summary>把任意字符串规整成受支持的语言代码；不认识就返回中文。</summary>
    public static string Normalize(string? code)
    {
        foreach (var (value, _) in Supported)
        {
            if (string.Equals(value, code, StringComparison.OrdinalIgnoreCase)) return value;
        }
        return FallbackCode;
    }

    /// <summary>切到某个语言（读词条表）。失败不影响运行：取词会一路兜底。</summary>
    public static void SetLanguage(string? code)
    {
        var target = Normalize(code);
        var map = Load(target);

        // 中文表同时充当兜底表；本身就是中文时不必读两遍
        var fallback = string.Equals(target, FallbackCode, StringComparison.OrdinalIgnoreCase)
            ? map
            : Load(FallbackCode);

        lock (Gate)
        {
            Current = target;
            _map = map;
            _fallback = fallback;
        }
    }

    /// <summary>取词。查不到就退回中文，再没有就把 key 露出来（便于发现漏词）。</summary>
    public static string T(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";

        Dictionary<string, string> map, fallback;
        lock (Gate)
        {
            map = _map;
            fallback = _fallback;
        }

        if (map.TryGetValue(key, out var text) && !string.IsNullOrEmpty(text)) return text;
        if (fallback.TryGetValue(key, out var zh) && !string.IsNullOrEmpty(zh)) return zh;
        return key;
    }

    /// <summary>带参数的取词：文案里的 {0} {1} 会换成实参（用于"已导出：{0}"这类动态文案）。</summary>
    public static string T(string key, params object?[] args)
    {
        var text = T(key);

        if (args.Length == 0) return text;

        try
        {
            return string.Format(text, args);
        }
        catch
        {
            // 文案里的占位符与实际参数对不上时不要把界面搞崩：原样返回
            return text;
        }
    }

    /// <summary>读一份词条表；文件缺失或格式坏掉都返回空表（不影响软件运行）。</summary>
    private static Dictionary<string, string> Load(string code)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Strings", code + ".json");
            if (!File.Exists(path)) return new Dictionary<string, string>();

            using var fs = File.OpenRead(path);
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(fs);
            return raw ?? new Dictionary<string, string>();
        }
        catch
        {
            return new Dictionary<string, string>();
        }
    }
}
