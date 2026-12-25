using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace HensieyeQuant.Services;

/// <summary>
/// 桌面端的本地数据缓存层 —— 账号与班级数据都在服务器上，
/// 这里只留一份断网时用的缓存，联网后以服务器上的为准。
///
/// 存放位置（与 settings.json 同一个应用目录下）：
///   %LOCALAPPDATA%\HensieyeQuant\data\
///     classes\&lt;班级&gt;.json        班级量化表
///     prefs\&lt;使用者&gt;.json        偏好：列序 / 行序 / 当前班级
///     reasons.json                量化变动缘由记录
///
/// 为什么放 %LOCALAPPDATA% 而不是程序目录：安装包解压到 Program Files 之类的
/// 位置时程序目录不可写，写入会静默失败 —— 那等于"每次打开都是空表"。
/// 这个目录始终可写，且和 settings.json 同处一处，备份时一个文件夹全带走。
///
/// 写盘一律"先写临时文件再换名覆盖"：中途断电或崩溃也不会留下半个 JSON，
/// 下次打开读到的要么是旧版本、要么是新版本，不会是坏文件。
/// </summary>
public static class LocalData
{
    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = true,
        // 中文按原样写盘：数据文件是给用户自己看的，转义成 \uXXXX 没法读
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    private static string? _root;

    /// <summary>数据根目录（首次访问时创建）。</summary>
    public static string Root
    {
        get
        {
            if (_root is not null) return _root;

            var baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppPaths.FolderName);
            _root = Path.Combine(baseDir, "data");
            EnsureDir(_root);
            return _root;
        }
    }

    // ★ 本机缓存按账号分目录存放。
    //   为什么必须分：同一台电脑可能先后登录不同账号。缓存不隔离的话，
    //   换账号后离线看到的是上一个人的表 —— 更糟的是，新账号第一次保存时
    //   会把这张表当成"本机已有的表"上传到自己的账号里（等于串号）。
    private static string _account = "local";

    /// <summary>当前登录的账号名，用于隔离本机缓存。未登录时是 "local"。</summary>
    public static string Account
    {
        get => _account;
        set
        {
            var safe = Safe(value);
            _account = safe.Length == 0 ? "local" : safe;
        }
    }

    private static string AccountDir => EnsureDir(Path.Combine(Root, "accounts", _account));

    public static string ClassesDir => EnsureDir(Path.Combine(AccountDir, "classes"));

    public static string PrefsDir => EnsureDir(Path.Combine(AccountDir, "prefs"));

    public static string ReasonsFile => Path.Combine(AccountDir, "reasons.json");

    // ★ DeepSeekAI 的对话记录（原 `chats\<班级>.json`）**已搬到服务器**：
    //   存在 storage/chats/<账号>.json，客户端只走 /api/v2/chat/list|save，
    //   本机不再留副本（见 Services/ChatHistory 与服务器 app/chats.py）。
    //   所以这里不再有 ChatsDir / ChatPath —— 老机器上的 chats\ 目录成了历史残留，
    //   软件既不会读也不会写它（想清理可以直接删掉那个目录）。

    /// <summary>
    /// 已经看过的**服务器公告** id 列表（避免同一条公告反复弹）。
    /// ★ 刻意放在 Root 下、**不分账号**：公告是发给"这台机器上的人"看的，
    ///   换个账号登录不该把看过的东西再弹一遍。
    /// </summary>
    public static string AnnouncementFile => Path.Combine(Root, "announcement.json");

    /// <summary>
    /// 还没成功上传的**加减分流水**（一行一条 JSON，与服务器上的格式一致）。
    /// ★ 为什么要有这个文件：教室里网络时好时坏，
    ///   断网期间老师加的每一分都还留在队列里，存成文件后连"关掉软件再打开"也不丢，
    ///   联网时由 ScoreRecorder 自动补传上去。全部传完就把文件删掉。
    /// </summary>
    public static string ScoreLogFile => Path.Combine(AccountDir, "scorelog-pending.txt");

    /// <summary>
    /// 还没成功上传的**学生端操作通知**（一行一条 JSON，与服务器上的格式一致）。
    /// ★ 和 ScoreLogFile 一样的道理：学生那头的网络不一定好，
    ///   断网时做的操作先落在本机，联网后自动补传，老师才不会漏掉那几下。
    /// ★ 和上面那份的区别：这份是"给老师看的提示"，传完就删；
    ///   上面那份是流水档案，两边各自独立。
    /// </summary>
    public static string ActivityFile => Path.Combine(AccountDir, "activity-pending.txt");

    /// <summary>老版本的存放位置（不分账号）。升级时会把里面的文件搬进账号目录。</summary>
    private static string LegacyClassesDir => Path.Combine(Root, "classes");

    private static string LegacyPrefsDir => Path.Combine(Root, "prefs");

    private static string EnsureDir(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
        }
        catch
        {
            // 创建失败也让调用方继续走：真正写文件时会再失败一次，
        }
        return path;
    }

    // ============================================================
    //  文件名
    // ============================================================
    /// <summary>
    /// 班级名 → 文件名。只保留字母数字与 _ -，与网页端同源（"101 班" 与 "101班"
    /// 会落到同一个文件），避免同班名两种写法各存一份。
    /// </summary>
    public static string Safe(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var safe = new string(name!.Where(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-').ToArray());
        return safe.Length > 64 ? safe[..64] : safe;
    }

    public static string ClassPath(string className)
    {
        var safe = Safe(className);
        if (safe.Length == 0) return "";

        var scoped = Path.Combine(ClassesDir, safe + ".json");
        if (File.Exists(scoped)) return scoped;

        // ★ 一次性搬迁：老版本把表放在 data\classes\ 下（不分账号），
        //   现在按账号分目录。第一次用到时把老文件搬进来 ——
        //   不搬的话，用户升级后会以为自己的表不见了。
        var legacy = Path.Combine(LegacyClassesDir, safe + ".json");
        if (File.Exists(legacy))
        {
            try
            {
                File.Move(legacy, scoped, overwrite: false);
                return scoped;
            }
            catch
            {
                return legacy;      // 搬不动就先用老文件，至少数据不丢
            }
        }

        return scoped;
    }

    /// <summary>
    /// 偏好文件路径。以前按"角色_使用者"命名（只有 head 一种），
    /// 现在没有角色了，用"使用者.json"；老文件还在就继续用它，免得列顺序丢掉。
    /// </summary>
    public static string PrefsPath(string username)
    {
        var safeUser = Safe(username);
        if (safeUser.Length == 0) safeUser = "local";

        var main = Path.Combine(PrefsDir, safeUser + ".json");
        if (File.Exists(main)) return main;

        // 老版本：data\prefs\<使用者>.json（以及更早的 head_<使用者>.json），
        // 都是不分账号的，同样搬一次。
        foreach (var name in new[] { safeUser + ".json", "head_" + safeUser + ".json" })
        {
            var legacy = Path.Combine(LegacyPrefsDir, name);
            if (!File.Exists(legacy)) continue;
            try
            {
                File.Move(legacy, main, overwrite: false);
                return main;
            }
            catch
            {
                return legacy;
            }
        }

        return main;
    }

    /// <summary>本机已经建过表的班级名（从文件名反推，用于选班界面标注）。</summary>
    public static string[] ExistingClasses()
    {
        // ★ 老表放在 data\classes\（不分账号），新表按账号分目录，这里两处都要算上。
        //   否则"升级上来、偏好里又没记着当前班级"的用户会看到一张空表 ——
        //   而他那张表其实还躺在老目录里没被认领（也就永远不会传到服务器上）。
        //   真正的搬迁由 ClassPath 在读到这张表时完成。
        var names = new List<string>();
        foreach (var dir in new[] { ClassesDir, LegacyClassesDir })
        {
            try
            {
                names.AddRange(Directory.GetFiles(dir, "*.json")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Where(n => !string.IsNullOrEmpty(n))!);
            }
            catch
            {
                // 目录不存在等：忽略，继续看另一处
            }
        }

        return names.Distinct(StringComparer.Ordinal)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToArray()!;
    }

    // ============================================================
    //  读 / 写
    // ============================================================
    public static JsonObject? ReadObject(string? path)
    {
        var node = ReadNode(path);
        return node as JsonObject;
    }

    public static JsonArray? ReadArray(string? path)
    {
        var node = ReadNode(path);
        return node as JsonArray;
    }

    public static JsonNode? ReadNode(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var text = File.ReadAllText(path!);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonNode.Parse(text);
        }
        catch
        {
            // 文件坏了不能让程序起不来：当作"没有数据"，用户可以重新导入
            return null;
        }
    }

    /// <summary>写 JSON（原子替换）。返回是否成功。</summary>
    public static bool Write(string? path, JsonNode? node)
    {
        if (string.IsNullOrWhiteSpace(path) || node is null) return false;

        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            var folder = Path.GetDirectoryName(path!);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

            File.WriteAllText(tmp, node.ToJsonString(WriteOpts));
            // 覆盖式移动：读的人要么看到旧文件、要么看到新文件，不会看到半个
            File.Move(tmp, path!, overwrite: true);
            return true;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    /// <summary>在资源管理器中打开数据目录（设置页的"打开数据目录"用）。</summary>
    public static bool OpenInExplorer(string? path = null)
    {
        try
        {
            var target = path ?? Root;
            if (!Directory.Exists(target)) Directory.CreateDirectory(target);
            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
