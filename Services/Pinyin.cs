using System;

namespace HensieyeQuant.Services;

/// <summary>
/// 姓名 → **拼音首字母**（记分面板下方那排 A–Z 用它筛人）。
///
/// ★ 为什么需要它：汉字的首字母**不是能从码位推出来的** ——
///   `张`(U+5F20) 与 `Z` 之间没有任何关系，必须有张"字 → 拼音"的表。
///   所以这里用现成的库（TinyPinyin.Net，netstandard/net5.0，无额外依赖），
///   而不是自己随手编一张表：那种表生僻字一定漏、多音字一定错。
///
/// ★ 取不到就归到「#」那一栏（见 <see cref="Initial"/>）：
///   宁可多一个"其它"分组，也不能让人**在面板里找不到**。
/// </summary>
internal static class Pinyin
{
    /// <summary>装不下 A–Z 的（生僻字、纯符号）统一归到这一栏。</summary>
    public const char Other = '#';

    /// <summary>
    /// 姓名的拼音首字母（大写 `A`–`Z`；取不到返回 <see cref="Other"/>）。
    ///
    /// ★ 取的是**第一个字**的首字母：中文姓名按"姓"分组，英文/拼音姓名取自己的首字母。
    /// ★ 全程 try/catch：拼音库遇到不在表里的字可能抛异常 ——
    ///   分组不对是小事，记分面板打不开是大事。
    /// </summary>
    public static char Initial(string? name)
    {
        try
        {
            var text = (name ?? "").Trim();
            if (text.Length == 0) return Other;

            // ① 汉字：问库要整串的首字母（"张三" → "ZS"），取第一个就是"姓的首字母"
            var initials = TinyPinyin.PinyinHelper.GetPinyinInitials(text);

            if (!string.IsNullOrEmpty(initials))
            {
                var first = char.ToUpperInvariant(initials[0]);
                if (first >= 'A' && first <= 'Z') return first;
            }

            // ② 本来就是字母的姓名（英文名 / 拼音）：直接用它的首字母
            var head = char.ToUpperInvariant(text[0]);
            if (head >= 'A' && head <= 'Z') return head;

            // ③ 生僻字 / 符号：归到「#」那一栏
            return Other;
        }
        catch
        {
            return Other;
        }
    }

    /// <summary>这一位学生的姓名属于哪一栏（供 A–Z 筛选用）。</summary>
    public static char InitialOf(System.Text.Json.Nodes.JsonObject? student) =>
        Initial(student is null ? "" : Models.QuantSheet.Cell(student, "name"));
}
