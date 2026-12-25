using System;

namespace HensieyeQuant.Services;

/// <summary>
/// 法律 / 版权信息（设置页「软件信息」里那两行；登录层右下角也用）。
///
/// ★ 只写**真实存在**的东西：
///     · 版权行署名产品名 Hensieye；版本行署名团队名"恒惜软件团队"；
///       **不写公司名** —— 编一个不存在的公司属于虚假陈述，反而给自己添法律风险；
///     · 标注版本号（取自程序集，与更新提示用的是同一个数）。
///
/// ★ 刻意**不写**：® 注册商标、"已注册 / 已备案"、ICP 备案号、许可证编号。
/// ★ 文案在 Strings/*.json 的 legal.rights / legal.note，由 Loc.T 取当前语言。
/// </summary>
internal static class Legal
{
    /// <summary>这个软件是哪一年做的（版权年份的起点）。</summary>
    private const int StartYear = 2026;

    /// <summary>
    /// 版权行，例如 "© 2026 Hensieye　保留所有权利"。
    ///
    /// ★★ 每次读取都**重新取词**，不是启动时算一次的只读快照（2026-10-15 修的 bug）：
    ///    原来写的是 <c>{ get; } = Compose(...)</c> —— 类型第一次被用到时就按
    ///    **当时那种语言**把文案定死了，之后再换语言，这两行永远是老语言
    ///    （用户报的正是"登录界面换了语言，右下角版权不变"）。
    ///    现在改成表达式体属性：谁在什么时候读，就按**当时**的语言取一遍。
    /// ★ 开销可以忽略：全工程只有界面上那几处会在刷新文案时读它
    ///   （登录层刷新 / 学生首页刷新 / 片尾字幕那一层）。
    /// </summary>
    public static string RightsText => Compose("legal.rights", Years());

    /// <summary>
    /// 版本与团队行，例如 "版本 1.0.1 · 恒惜软件团队"（末尾不带句号）。
    /// ★ 与上面那行同一个道理：每次读取都重新取词（见 <see cref="RightsText"/>）。
    /// </summary>
    public static string NoteText => Compose("legal.note", AppVersion.Text);

    /// <summary>
    /// 取词并填占位符。★ 任何一步失败都返回空串：一行声明绝不能让人用不了软件。
    /// </summary>
    private static string Compose(string key, string argument)
    {
        try
        {
            return string.Format(Loc.T(key), argument);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 版权年份：2026 年做的这个软件，之后再打开会自己变成 "2026–2027" 这种写法。
    /// ★ 不写死年份：写死"© 2026"过几年就显得陈旧，写死区间又得每年改一次代码。
    /// </summary>
    private static string Years()
    {
        var year = DateTime.Now.Year;
        return year > StartYear ? StartYear + "–" + year : StartYear.ToString();
    }
}
