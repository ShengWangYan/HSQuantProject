using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace HensieyeQuant.Services;

/// <summary>公告里的一段内容（文字 / 列表 / 图片 / 分隔线 / 按钮组）。</summary>
public sealed class NoticeBlock
{
    /// <summary>text | list | image | divider | buttons</summary>
    public string Type { get; set; } = "";

    /// <summary>text / image / divider 用的一段文字（图片这里是网址）。</summary>
    public string Value { get; set; } = "";

    /// <summary>list 的条目；buttons 的按钮也放在这里（见 Actions）。</summary>
    public List<string> Items { get; } = new();

    /// <summary>buttons 用。</summary>
    public List<NoticeAction> Actions { get; } = new();
}

/// <summary>公告里的一个按钮。</summary>
public sealed class NoticeAction
{
    public string Label { get; set; } = "";

    /// <summary>
    /// ★ 只认下面这几个 —— 服务器**不能**凭空指定一个动作。
    ///   这是"服务器可以配内容、但不能指挥软件"的那条边界（见 NoticePanel.RunAction）。
    ///   openUrl：打开网址（交给系统浏览器，不在软件里内嵌）
    ///   dismiss：什么都不做，关掉窗口
    /// </summary>
    public string Action { get; set; } = "dismiss";

    public string Target { get; set; } = "";
}

/// <summary>一条公告。</summary>
public sealed class Notice
{
    public string Id { get; set; } = "";

    /// <summary>info | warn | urgent</summary>
    public string Level { get; set; } = "info";

    public string Title { get; set; } = "";

    public List<NoticeBlock> Blocks { get; } = new();

    /// <summary>生效 / 失效时间（"2026-10-04 21:30"）。留空表示不限制。</summary>
    public string StartsAt { get; set; } = "";
    public string ExpiresAt { get; set; } = "";

    /// <summary>只给某个版本区间的用户看。留空表示所有版本。</summary>
    public string MinVersion { get; set; } = "";
    public string MaxVersion { get; set; } = "";
}

/// <summary>
/// 服务器公告：开源演示版不拉取线上公告。
///
/// ★ 为什么走**静态文件**而不是加一个接口：
///   公告是"随改随生效"的内容 —— 放在 public/ 下，运营的人直接改那个文件就生效，
///   既不用重启 Python 应用，也不占用 Flask 的工作进程。
/// ★ 为什么是 JSON 而不是 HTML：
///   软件里的"公告"只有固定几种内容（文字 / 列表 / 图片 / 按钮）。
///   用 JSON 描述这些内容，服务器就永远只能**配内容**，不能指挥软件做什么 ——
///   没有脚本执行面，也就没有"服务器被入侵 = 所有客户端被入侵"这种事。
///   （真要复杂排版时，下一步是把某个字段换成受限 HTML 片段，外壳仍然是原生的。）
/// ★ 拉不到（断网 / 文件不存在 / 内容坏了）一律当成"没有公告"，
///   安静跳过，绝不打扰用户 —— 公告本身不该成为负担。
/// </summary>
public static class NoticeService
{
    /// <summary>公告文件相对站点根的位置。</summary>
    private const string FileName = "/notice.json";

    /// <summary>最多记多少条"已看过"的 id，免得那个文件无限长。</summary>
    private const int MaxSeen = 200;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    // ============================================================
    //  拉取
    // ============================================================

    /// <summary>
    /// 拉一次，返回 (现在该弹给用户看的公告, 这次拉取有没有成功)。
    ///
    /// ★ 为什么要带"成功与否"：调用方（App 里的轮询循环）靠它决定多久后再来一次 ——
    ///   通了就按正常节奏（十来秒，用户感觉就是"实时"，因为改完文件马上就弹）；
    ///   断网就退到一分钟，别在没网的时候白戳。
    /// </summary>
    public static async Task<(List<Notice> Notices, bool Ok)> FetchPendingAsync()
    {
        var (all, ok) = await FetchAsync().ConfigureAwait(false);
        if (all.Count == 0) return (new List<Notice>(), ok);

        var seen = SeenSnapshot();
        var now = DateTime.Now;

        var pending = all
            .Where(notice => IsActive(notice, now) && !seen.Contains(notice.Id))
            .ToList();

        return (pending, ok);
    }

    /// <summary>
    /// 把这几条记为"看过了"（弹过窗口就调一次）。返回是否新增了记录。
    ///
    /// ★★ 2026-12-05 修"点知道了 / 关闭后还反复弹"：
    ///   以前这里每次都先读一遍 announcement.json 再写回 —— 只要那一次写盘没成功
    ///   （并发读写、文件被占用、权限问题……），下一轮 10 秒后又会把它当"没看过"弹一遍，
    ///   表现就是"怎么关都关不掉"。现在**先记在内存里**：本次运行绝不会重复弹；
    ///   落盘只是顺手做，失败了也不影响"这一次已经关掉"。
    /// </summary>
    public static bool MarkSeen(IEnumerable<string> ids)
    {
        lock (SeenLock)
        {
            EnsureSeenLoaded();

            var changed = false;

            foreach (var id in ids)
            {
                if (string.IsNullOrWhiteSpace(id) || SeenCache.Contains(id)) continue;
                SeenCache.Add(id);
                changed = true;
            }

            if (!changed) return false;

            while (SeenCache.Count > MaxSeen) SeenCache.RemoveAt(0);

            // 落盘失败不影响"本次运行不再弹"：内存里已经记住了
            try
            {
                var array = new JsonArray();
                foreach (var id in SeenCache) array.Add(id);

                LocalData.Write(LocalData.AnnouncementFile, new JsonObject { ["seen"] = array });
            }
            catch
            {
            }

            return true;
        }
    }

    // ============================================================
    //  解析与判断
    // ============================================================

    private static async Task<(List<Notice> All, bool Ok)> FetchAsync()
    {
        try
        {
            // ★ 带一个一直在变的时间戳：任何一层缓存（CDN / 浏览器 / 代理）都会被绕过，
            //   保证"服务器上一改，下一次拉取就是新内容"。
            if (LocalDemoBackend.Enabled || string.IsNullOrWhiteSpace(AuthApi.BaseUrl))
            {
                return (new List<Notice>(), true);
            }

            var url = AuthApi.BaseUrl + FileName + "?t=" + DateTime.Now.Ticks;
            var text = await Http.GetStringAsync(url).ConfigureAwait(false);

            // ★ 拿到了内容就算"通了"：哪怕 JSON 写坏了（解析出 0 条），
            //   也说明网络与路由都正常，按正常节奏继续轮询即可 ——
            //   运营那边把文件改对，下一秒客户端就能收到。
            return (Parse(text), true);
        }
        catch
        {
            // 断网 / 404 / 超时：都当作"这次没拉到"
            return (new List<Notice>(), false);
        }
    }

    /// <summary>解析公告文件。顶层可以是 {"notices":[...]}，也可以直接是 [...]。</summary>
    private static List<Notice> Parse(string json)
    {
        var list = new List<Notice>();

        try
        {
            if (string.IsNullOrWhiteSpace(json)) return list;

            JsonNode? root;
            try
            {
                root = JsonNode.Parse(json);
            }
            catch
            {
                // JSON 写坏了（少个逗号之类）：当作没有公告，不让它影响软件
                return list;
            }

            var array = root switch
            {
                JsonObject obj => obj["notices"] as JsonArray,
                JsonArray items => items,
                _ => null,
            };

            if (array is null) return list;

            foreach (var item in array)
            {
                var notice = ReadNotice(item as JsonObject);
                if (notice is not null) list.Add(notice);
            }
        }
        catch
        {
            // 解析出问题就当没有公告
        }

        return list;
    }

    private static Notice? ReadNotice(JsonObject? node)
    {
        if (node is null) return null;

        var title = Text(node, "title");

        // ★ id 是"提示过没有"的依据：没写就用标题兜底，
        //   两个都没写这条公告就无法判重，直接不要（否则每次拉取都会弹一遍）。
        var id = Text(node, "id");
        if (id.Length == 0) id = title;
        if (id.Length == 0) return null;

        var notice = new Notice
        {
            Id = id,
            Level = Text(node, "level").ToLowerInvariant(),
            Title = title,
            StartsAt = Text(node, "startsAt"),
            ExpiresAt = Text(node, "expiresAt"),
            MinVersion = Text(node, "minVersion"),
            MaxVersion = Text(node, "maxVersion"),
        };

        if (notice.Level.Length == 0) notice.Level = "info";

        if (node["blocks"] is JsonArray blocks)
        {
            foreach (var block in blocks)
            {
                var parsed = ReadBlock(block as JsonObject);
                if (parsed is not null) notice.Blocks.Add(parsed);
            }
        }

        return notice;
    }

    private static NoticeBlock? ReadBlock(JsonObject? node)
    {
        if (node is null) return null;

        var type = Text(node, "type").ToLowerInvariant();
        if (type.Length == 0) return null;

        var block = new NoticeBlock { Type = type };

        // 按钮组：value 是一组 {label, action, target}
        if (type == "buttons")
        {
            if (node["value"] is JsonArray actions)
            {
                foreach (var action in actions)
                {
                    if (action is not JsonObject obj) continue;

                    block.Actions.Add(new NoticeAction
                    {
                        Label = Text(obj, "label"),
                        Action = Text(obj, "action").Length > 0
                            ? Text(obj, "action").ToLowerInvariant()
                            : "dismiss",
                        Target = Text(obj, "target"),
                    });
                }
            }

            return block;
        }

        // 其余几种：value 正常是字符串；万一写成了数组，也照样读出来（当多行用）
        if (node["value"] is JsonArray values)
        {
            foreach (var value in values)
            {
                var text = value?.ToString() ?? "";
                if (text.Length > 0) block.Items.Add(text);
            }
        }
        else
        {
            block.Value = Text(node, "value");
        }

        return block;
    }

    /// <summary>这条公告现在该不该显示。</summary>
    private static bool IsActive(Notice notice, DateTime now)
    {
        if (ParseTime(notice.ExpiresAt) is { } expires && expires < now) return false;
        if (ParseTime(notice.StartsAt) is { } starts && starts > now) return false;

        if (AppVersion.Parse(notice.MinVersion) is { } min && AppVersion.Current < min) return false;
        if (AppVersion.Parse(notice.MaxVersion) is { } max && AppVersion.Current > max) return false;

        return true;
    }

    /// <summary>"2026-10-04 21:30" → DateTime；写得不认识就返回 null（当作没限制）。</summary>
    private static DateTime? ParseTime(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        return DateTime.TryParse(text.Trim(), out var value) ? value : null;
    }

    private static string Text(JsonObject node, string key)
        => node[key] is { } value ? (value.ToString() ?? "").Trim() : "";

    // ============================================================
    //  "看过没有"的本机记录
    // ============================================================

    private static readonly object SeenLock = new();
    private static readonly List<string> SeenCache = new();
    private static bool _seenLoaded;

    /// <summary>已读集合的快照（给后台轮询线程用，避免和写盘互相踩）。</summary>
    private static List<string> SeenSnapshot()
    {
        lock (SeenLock)
        {
            EnsureSeenLoaded();
            return new List<string>(SeenCache);
        }
    }

    /// <summary>首次访问时把 announcement.json 读进内存（调用方必须已拿到 SeenLock）。</summary>
    private static void EnsureSeenLoaded()
    {
        if (_seenLoaded) return;
        _seenLoaded = true;

        try
        {
            var node = LocalData.ReadObject(LocalData.AnnouncementFile);

            if (node?["seen"] is JsonArray array)
            {
                foreach (var item in array)
                {
                    var id = item?.ToString() ?? "";
                    if (id.Length > 0 && !SeenCache.Contains(id)) SeenCache.Add(id);
                }
            }
        }
        catch
        {
            // 读不出来就当没看过（本进程里仍会记住这次弹过的）
        }
    }
}
