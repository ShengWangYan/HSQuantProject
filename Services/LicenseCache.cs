using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// 本地缓存的那一份许可证（就是服务器签发的 body + sig + pub 原件）。
/// </summary>
internal sealed class CachedLicense
{
    /// <summary>许可证正文（base64）。★ 验签必须针对**这些原始字节**，不能重新序列化一遍。</summary>
    public string Body { get; set; } = "";

    /// <summary>签名（base64，ECDSA P-256 + SHA-256，DER 格式）。</summary>
    public string Sig { get; set; } = "";

    /// <summary>服务器下发的公钥（base64，DER SPKI）。</summary>
    public string Pub { get; set; } = "";

    /// <summary>授权类型（trial / normal / pro / campus / team）。</summary>
    public string Edition { get; set; } = "";

    /// <summary>许可证里绑定的**硬件指纹**（见 HardwareId）。</summary>
    public string Hardware { get; set; } = "";

    /// <summary>到期时刻（unix 秒）—— 服务器说了算，客户端只读。</summary>
    public long ExpiresAt { get; set; }

    /// <summary>离线宽限（秒）：最后一次成功复验之后还能离线用多久。</summary>
    public long GraceSeconds { get; set; } = 7 * 86400;

    /// <summary>最后一次**成功联网复验**的时刻（unix 秒）。宽限从它开始算。</summary>
    public long VerifiedAt { get; set; }

    /// <summary>这一份是怎么来的：activate / purchase / verify（排查用）。</summary>
    public string Source { get; set; } = "";
}

/// <summary>
/// 许可证的**本地缓存 + 离线验签**（软件授权系统的客户端那一半）。
///
/// ★★ 为什么要有它（对应"客户端离线验签"这条要求）：
///    服务器签发的许可证带 **ECDSA P-256 签名**。客户端内置/拿到公钥之后，
///    **不需要联网**就能判断"这份授权是不是服务器给的、有没有被改过、过没过期、
///    是不是这台电脑" —— 于是断网也能正常用，而不是一断网就锁死。
///
/// ★★ 缓存在哪、怎么放：
///    %LOCALAPPDATA%\HensieyeQuant\license.dat，用 **DPAPI**（当前用户）加密 ——
///    与 session.dat 同一套做法（见 Services/SessionStore.cs）：
///    换个 Windows 账号就解不开，也不能复制到别的机器上直接用。
///
/// ★★ 三道判据（见 IsUsable）：
///    ① 签名对（伪造不出来）        ② 没到期        ③ 硬件对得上 + 没超离线宽限
///    任何一条不过 = 这份授权不算数（回到"未激活"）。
/// </summary>
internal static class LicenseCache
{
    /// <summary>DPAPI 的附加熵：与 session.dat 用不同的值，两份文件互不通用。</summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("HensieyeQuant.License.v1");

    private static readonly object Gate = new();

    /// <summary>内存里的那一份（进程启动时 Load 一次）。</summary>
    public static CachedLicense? Current { get; private set; }

    private static string Dir
    {
        get
        {
            try
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    AppPaths.FolderName);
            }
            catch
            {
                return "";
            }
        }
    }

    private static string FilePath => Dir.Length == 0 ? "" : Path.Combine(Dir, "license.dat");

    // ============================================================
    //  读 / 写 / 清
    // ============================================================

    /// <summary>从磁盘读回上次缓存的那一份（启动时调一次；读不到 / 解不开就是null）。</summary>
    public static CachedLicense? Load()
    {
        lock (Gate)
        {
            try
            {
                var path = FilePath;
                if (path.Length == 0 || !File.Exists(path))
                {
                    Current = null;
                    return null;
                }

                var packed = File.ReadAllBytes(path);
                var raw = ProtectedData.Unprotect(packed, Entropy, DataProtectionScope.CurrentUser);

                var license = JsonSerializer.Deserialize<CachedLicense>(raw);
                Current = license;

                return license;
            }
            catch
            {
                // 文件坏了 / 换了 Windows 账号解不开 → 当作没有（用户重新激活即可）
                Current = null;
                return null;
            }
        }
    }

    /// <summary>存盘（DPAPI 加密后原子替换）。★ 存不上不算失败：内存里那份照样能用。</summary>
    public static void Save(CachedLicense? license)
    {
        lock (Gate)
        {
            Current = license;

            try
            {
                var path = FilePath;
                if (path.Length == 0) return;

                Directory.CreateDirectory(Dir);

                if (license is null)
                {
                    if (File.Exists(path)) File.Delete(path);
                    return;
                }

                var raw = JsonSerializer.SerializeToUtf8Bytes(license);
                var packed = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);

                var tmp = path + ".tmp";
                File.WriteAllBytes(tmp, packed);
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                StartupLog.WriteException("许可证缓存写盘失败（内存里那份仍然有效）", ex);
            }
        }
    }

    /// <summary>清掉（退出登录 / 授权被判无效时调）。</summary>
    public static void Clear() => Save(null);

    // ============================================================
    //  从服务器下发的 license 对象接一份进来
    // ============================================================

    /// <summary>
    /// 把服务器返回的那个 license 对象（{body, sig, pub, expiresAt…}）接成一份缓存。
    ///
    /// ★ **先验签再收**：签名不过的一律丢掉（不联网也能判，见类注释）。
    /// ★ 验不过返回 null —— 调用方据此当作"这次没拿到授权"。
    /// </summary>
    public static CachedLicense? FromServer(JsonObject? license, string source)
    {
        if (license is null) return null;

        var body = JsonHelp.GetString(license, "body");
        var sig = JsonHelp.GetString(license, "sig");
        var pub = JsonHelp.GetString(license, "pub");

        if (body.Length == 0 || sig.Length == 0 || pub.Length == 0) return null;
        if (!VerifySignature(body, sig, pub)) return null;

        var payload = PayloadOf(body);
        if (payload is null) return null;

        var cached = new CachedLicense
        {
            Body = body,
            Sig = sig,
            Pub = pub,
            Edition = JsonHelp.GetString(payload, "edition"),
            Hardware = JsonHelp.GetString(payload, "hw"),
            ExpiresAt = LongOf(payload, "exp"),
            GraceSeconds = LongOf(payload, "grace"),
            VerifiedAt = Now(),
            Source = source ?? "",
        };

        if (cached.GraceSeconds <= 0) cached.GraceSeconds = 7 * 86400;

        return cached;
    }

    // ============================================================
    //  验签 / 判据
    // ============================================================

    /// <summary>
    /// **离线验签**：用许可证里带的公钥验 body 的原始字节。
    ///
    /// ★★★ 那个 DSASignatureFormat 参数**不能省**（2026-10-15 实测踩到的坑）：
    ///   服务端（Python cryptography）签出来的是 **DER 编码**（SEQUENCE{ r, s }，
    ///   P-256 下通常是 70~72 字节）；而 .NET 的 <c>ECDsa.VerifyData(…, hash)</c>
    ///   这个重载**默认按 P1363（定长 64 字节）解析** —— 于是签名明明是好的，
    ///   验出来却永远是 false（本地实测：不带参数 False、带 Rfc3279DerSequence True）。
    ///   ★ 反过来说：哪天服务器改成输出 P1363 裸签名，这里也要跟着改回默认。
    /// ★ 任何一步出错都返回 false（验签这件事只能是"要么明确通过，要么不算数"）。
    /// </summary>
    public static bool VerifySignature(string bodyBase64, string sigBase64, string pubBase64)
    {
        try
        {
            var body = Convert.FromBase64String(bodyBase64);
            var sig = Convert.FromBase64String(sigBase64);
            var pub = Convert.FromBase64String(pubBase64);

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(pub, out _);

            return ecdsa.VerifyData(body, sig, HashAlgorithmName.SHA256,
                                    DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 这份缓存现在还算不算数。
    ///
    /// 返回 false 时 <paramref name="reason"/> 说明是哪一条不过：
    ///   none       没有缓存（没激活过）
    ///   signature  签名不对（文件被改过 / 不是我们签的）
    ///   hardware   硬件指纹对不上（换了电脑，或克隆了系统盘）
    ///   expired    到期了
    ///   stale      太久没联网复验（超过离线宽限，见类注释）
    /// </summary>
    public static bool IsUsable(CachedLicense? license, out string reason)
    {
        reason = "none";
        if (license is null) return false;

        if (!VerifySignature(license.Body, license.Sig, license.Pub))
        {
            reason = "signature";
            return false;
        }

        var hw = license.Hardware ?? "";
        if (hw.Length > 0 && !string.Equals(hw, HardwareId.Value, StringComparison.OrdinalIgnoreCase))
        {
            reason = "hardware";
            return false;
        }

        var now = Now();

        if (license.ExpiresAt > 0 && license.ExpiresAt < now)
        {
            reason = "expired";
            return false;
        }

        // ★ 离线宽限：最后一次成功复验之后 N 天之内，断网也认（见类注释）
        var grace = license.GraceSeconds > 0 ? license.GraceSeconds : 7 * 86400;
        if (license.VerifiedAt > 0 && now > license.VerifiedAt + grace)
        {
            reason = "stale";
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>许可证正文里的 payload（解析失败返回 null）。</summary>
    public static JsonObject? PayloadOf(string bodyBase64)
    {
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(bodyBase64));
            return JsonNode.Parse(text) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把许可证里的一个数字取出来（JSON 数字节点，容错）。</summary>
    private static long LongOf(JsonObject payload, string key)
    {
        try
        {
            var node = payload[key];
            if (node is null) return 0;

            var text = node.ToJsonString().Trim().Trim('"');
            return long.TryParse(text, out var value) ? value : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>当前的 unix 秒。</summary>
    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}
