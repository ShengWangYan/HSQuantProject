using System;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace HensieyeQuant.Services;

/// <summary>
/// 25 位产品密钥的**离线**解析与格式校验（服务端那一半见 app/licensing.py）。
///
/// ★★ 两条铁律：
///   ① 这里的字母表 / 位布局 / CheckKey **必须**与服务端 licensing.py 完全一致，
///      否则客户端会把"服务器认的密钥"判成格式错误（反过来也一样）。
///      —— 改这里就必须同步改那边（两处相距很远，所以写在这里备查）。
///   ② 它**只判断"格式与校验位对不对"**（挡手抄错、挡瞎编的串），**不代表密钥有效** ——
///      密钥真不真、有没有被别人用掉，一律由**服务器**裁决。
///      为什么：校验是**对称**的（CheckKey 就写在这个文件里，谁都拿得到），
///      所以它天然不是安全边界，只是"输入体验"的一部分 ——
///      真正防伪的是**许可证上的 ECDSA 签名**（客户端只能验、伪造不出来，
///      见 Services/LicenseCache.cs）。
///
/// 密钥长这样：BQ7Q4-MK6V8-Y2X3T-R4W5P-9K6HM（5 组 × 5 位）
/// 位布局（共 114 位）：
///     product 8 | edition 4 | serial 40 | reserved 14 | check 48
/// </summary>
internal static class ProductKey
{
    /// <summary>24 个字符 —— 与微软同一套：去掉了 0/O、1/I/L、A/E/S、U/Z 这些容易念错看错的字形。</summary>
    private const string Alphabet = "BCDFGHJKMPQRTVWXY2346789";

    private const int Base = 24;
    private const int KeyLength = 25;
    private const int Group = 5;

    /// <summary>校验位用的那把 key（★ 必须与服务端 licensing.CHECK_KEY 一模一样）。</summary>
    private const string CheckKey = "HSQuant.ProductKey.Check.v1";

    /// <summary>产品代码（'H' = Hensieye）—— 别的产品的密钥会被判成 wrong_product。</summary>
    private const int ProductCode = 0x48;

    private const int DataBits = 66;
    private const int CheckBits = 48;
    private const int ReservedBits = 14;

    private static readonly BigInteger MaskSerial = (BigInteger.One << 40) - 1;
    private static readonly BigInteger MaskReserved = (BigInteger.One << ReservedBits) - 1;

    /// <summary>授权类型（下标 = 密钥里那 4 位的值），与 licensing.EDITIONS 一一对应。</summary>
    public static readonly string[] Editions = { "trial", "normal", "pro", "campus", "team" };

    /// <summary>一把密钥的解析结果。</summary>
    public sealed class Parsed
    {
        /// <summary>格式与校验位都对 —— ★ 注意：**不表示这把密钥有效**（那要问服务器）。</summary>
        public bool Ok { get; init; }

        /// <summary>清洗后的 25 位连续串（大写、无横线）。</summary>
        public string Flat { get; init; } = "";

        public int Product { get; init; }

        /// <summary>授权类型（trial / normal / pro / campus / team）；解析失败时为空串。</summary>
        public string Edition { get; init; } = "";

        public long Serial { get; init; }

        /// <summary>没通过时的原因：wrong_length / bad_chars / bad_check / wrong_product / bad_edition。</summary>
        public string Reason { get; init; } = "";
    }

    /// <summary>
    /// 清洗用户输入：只留字母数字、全部大写。
    /// 例：'bq7q4 mk6v8-y2x3t-r4w5p-9k6hm' → 'BQ7Q4MK6V8Y2X3TR4W5P9K6HM'
    /// ★ 与服务器 licensing.normalize 同一种做法：两边都自己洗，谁也不指望对方先洗过。
    /// </summary>
    public static string Normalize(string? key)
    {
        var source = key ?? "";
        var builder = new StringBuilder(source.Length);

        foreach (var ch in source)
        {
            if (ch >= '0' && ch <= '9') builder.Append(ch);
            else if (ch >= 'A' && ch <= 'Z') builder.Append(ch);
            else if (ch >= 'a' && ch <= 'z') builder.Append(char.ToUpperInvariant(ch));
        }

        return builder.ToString();
    }

    /// <summary>把 25 位连续串拼成"5 组、横线分开"的样子（给人看 / 手抄的那种）。</summary>
    public static string Format(string? key)
    {
        var flat = Normalize(key);
        if (flat.Length == 0) return "";

        var parts = new string[(flat.Length + Group - 1) / Group];
        for (var i = 0; i < parts.Length; i++)
        {
            var start = i * Group;
            parts[i] = flat.Substring(start, Math.Min(Group, flat.Length - start));
        }

        return string.Join("-", parts);
    }

    /// <summary>
    /// 解析一把密钥（**只看格式与校验位**）。
    /// ★ 界面用它做"边输边提示"：格式不对就别白跑一趟服务器。
    /// </summary>
    public static Parsed Parse(string? key)
    {
        var flat = Normalize(key);

        if (flat.Length != KeyLength)
        {
            return new Parsed { Flat = flat, Reason = "wrong_length" };
        }

        var value = BigInteger.Zero;
        foreach (var ch in flat)
        {
            var index = Alphabet.IndexOf(ch);
            if (index < 0)
            {
                return new Parsed { Flat = flat, Reason = "bad_chars" };
            }

            value = value * Base + index;
        }

        var data = value >> CheckBits;
        var check = value & ((BigInteger.One << CheckBits) - 1);

        if (check != CheckBitsOf(data))
        {
            return new Parsed { Flat = flat, Reason = "bad_check" };
        }

        var product = (int)((data >> (DataBits - 8)) & 0xFF);
        var editionCode = (int)((data >> (DataBits - 12)) & 0xF);
        var serial = (long)((data >> ReservedBits) & MaskSerial);

        if (product != ProductCode) return new Parsed { Flat = flat, Reason = "wrong_product" };
        if (editionCode >= Editions.Length) return new Parsed { Flat = flat, Reason = "bad_edition" };

        return new Parsed
        {
            Ok = true,
            Flat = flat,
            Product = product,
            Edition = Editions[editionCode],
            Serial = serial,
        };
    }

    /// <summary>格式对不对（给"激活"按钮做即时反馈用，见 LoginView）。</summary>
    public static bool IsWellFormed(string? key) => Parse(key).Ok;

    /// <summary>
    /// 校验位：前 66 位的 HMAC-SHA256 取前 6 字节。
    /// ★ 这一段必须与 licensing._check_bits 一个字节都不差。
    /// </summary>
    private static BigInteger CheckBitsOf(BigInteger data)
    {
        var raw = ToBigEndian(data, 9);

        using var mac = new HMACSHA256(Encoding.UTF8.GetBytes(CheckKey));
        var digest = mac.ComputeHash(raw);

        return new BigInteger(digest.Take(6).ToArray(), isUnsigned: true, isBigEndian: true);
    }

    /// <summary>把大整数摆成固定长度的**大端**字节串（不够就在前面补 0）。</summary>
    private static byte[] ToBigEndian(BigInteger value, int size)
    {
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);

        if (raw.Length == size) return raw;

        var buffer = new byte[size];

        if (raw.Length < size)
        {
            Array.Copy(raw, 0, buffer, size - raw.Length, raw.Length);
            return buffer;
        }

        // 理论上不会发生（值域就是 66 位）：真发生了就取低 9 字节
        Array.Copy(raw, raw.Length - size, buffer, 0, size);
        return buffer;
    }
}
