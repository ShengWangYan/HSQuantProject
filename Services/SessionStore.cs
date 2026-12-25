using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HensieyeQuant.Services;

/// <summary>
/// 会话保险箱：把令牌与账号信息加密后落盘（%LOCALAPPDATA%\HensieyeQuant\session.dat）。
///
/// ★ 为什么必须加密、而且用 DPAPI：
///   access / refresh 令牌等价于"账号本身"——谁拿到谁就能读写这个老师的数据。
///   明文文件放进 %LOCALAPPDATA% 里，等于把钥匙压在门口地垫下。
///   Windows DPAPI（DataProtectionScope.CurrentUser）的密钥由系统用**当前用户
///   的登录凭据**派生并保管：别的 Windows 账户解不开，把文件拷到另一台电脑
///   也解不开。这是 Windows 上做本地凭据保护的标准做法，不需要自己管密钥。
///
/// ★ 只存令牌，**永远不存口令**。口令只在校验那一刻存在于内存里。
/// </summary>
public static class SessionStore
{
    private static readonly byte[] Entropy =
        Encoding.UTF8.GetBytes("HensieyeQuant.session.v1");

    private static string Dir
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppPaths.FolderName);
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    private static string SessionPath => Path.Combine(Dir, "session.dat");

    private static string DevicePath => Path.Combine(Dir, "device.id");

    /// <summary>
    /// 本机标识：首次运行时生成一个随机 GUID 并长期保留。
    /// 服务器用它把许可证绑到这**一台**电脑上（换机需要重新登录）。
    /// </summary>
    public static string DeviceId
    {
        get
        {
            try
            {
                if (File.Exists(DevicePath))
                {
                    var text = File.ReadAllText(DevicePath).Trim();
                    if (text.Length > 0) return text;
                }
            }
            catch { }

            var id = Guid.NewGuid().ToString("N");
            try { File.WriteAllText(DevicePath, id); } catch { }
            return id;
        }
    }

    /// <summary>本机名称（写进"登录设备"列表，方便用户认出是哪台机器）。</summary>
    public static string DeviceName
    {
        get
        {
            try { return Environment.MachineName; } catch { return "Windows 电脑"; }
        }
    }

    public sealed class Session
    {
        public string Access { get; set; } = "";
        public string Refresh { get; set; } = "";
        public long AccessExpiresAt { get; set; }   // unix 秒

        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Email { get; set; } = "";
        // ★ 身份只作为服务端内部的字段跟着会话走，界面上不显示任何身份文案
        //   （这个账号就是"一个人的账号"，不是"某个角色"），所以默认值留空。
        public string Role { get; set; } = "user";
        public string RoleName { get; set; } = "";

        /// <summary>服务端签发的许可证（原样保存，供离线校验）。</summary>
        public JsonObject? License { get; set; }

        public bool AccessValid => Access.Length > 0
            && AccessExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30;

        public Session Clone() => new()
        {
            Access = Access,
            Refresh = Refresh,
            AccessExpiresAt = AccessExpiresAt,
            Username = Username,
            DisplayName = DisplayName,
            Email = Email,
            Role = Role,
            RoleName = RoleName,
            License = License?.DeepClone() as JsonObject,
        };
    }

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };

    /// <summary>读取会话。文件不存在、解密失败、格式坏掉一律返回 null（当作未登录）。</summary>
    public static Session? Load()
    {
        try
        {
            if (!File.Exists(SessionPath)) return null;

            var packed = File.ReadAllBytes(SessionPath);
            var raw = ProtectedData.Unprotect(packed, Entropy, DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(raw);

            var session = JsonSerializer.Deserialize<Session>(json, Opts);
            if (session is null || session.Refresh.Length == 0) return null;
            return session;
        }
        catch
        {
            // ★ 解密失败常见于"换了 Windows 账户"或"文件被拷到别的电脑"——
            //   这时唯一正确的处理就是当作未登录，让用户重新登录。
            //   绝不要"读不出来就当明文试试"，那等于给了一个绕过加密的口子。
            return null;
        }
    }

    public static bool Save(Session? session)
    {
        try
        {
            if (session is null) return Clear();

            var json = JsonSerializer.Serialize(session, Opts);
            var raw = Encoding.UTF8.GetBytes(json);
            var packed = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);

            var tmp = SessionPath + ".tmp";
            File.WriteAllBytes(tmp, packed);
            File.Move(tmp, SessionPath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>退出登录 / 令牌失效时调用：把本地凭据彻底清掉。</summary>
    public static bool Clear()
    {
        try
        {
            if (File.Exists(SessionPath)) File.Delete(SessionPath);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
