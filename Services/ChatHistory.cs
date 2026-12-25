using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// DeepSeekAI 的**对话记录**（周报对话 + 聊天）。
///
/// ★★ 2026-10 改造：从"本机存档"改成**服务器存档**（按账号）。
///   以前存在 %LOCALAPPDATA%\...\chats\&lt;班级&gt;.json —— 换一台电脑就看不到自己的
///   周报对话，教室一体机上聊过的内容也永远只在那一台上。
///   现在统一由服务器保管（storage/chats/&lt;账号&gt;.json，见服务器 app/chats.py），
///   任何一台设备打开都是同一份。
///
/// ★ **没有本机回退**（用户明确要求"所有数据都在服务器、实时使用服务器"）：
///   服务器读不到就是"还没有历史"，绝不拿本机旧文件充数 ——
///   否则会出现"这台机器显示的和服务器上的不是同一份"这种最难解释的情况。
///
/// ★ 只发这一段、由服务器合并：
///   老师和学生可能同时开着软件（教室机 + 办公机）。写入时只提交**自己正在用的那一段**
///   （带 id），服务器按 (班级, id) 覆盖那一段、其它段落原样保留 ——
///   两台设备各写各的，不会互相把历史冲掉。
///
/// ★ 上限是刻意的：每个班最多 30 段对话、每段最多 <see cref="MaxMessages"/> 条消息。
///   第一道在服务器上（见 app/chats.py 的 MAX_*），这里再挡一道，少发无用数据。
/// </summary>
internal static class ChatHistory
{
    /// <summary>每段对话最多留多少条消息（超了从最早的丢）。</summary>
    public const int MaxMessages = 40;

    /// <summary>一段对话。</summary>
    public sealed class Session
    {
        /// <summary>对话的标识（换一段就是新 id）。</summary>
        public string Id { get; set; } = "";

        /// <summary>开始时间（unix 秒）。</summary>
        public long At { get; set; }

        /// <summary>最后一条消息的时间（unix 秒）—— 列表按它倒序。</summary>
        public long Updated { get; set; }

        /// <summary>这段对话里的消息。</summary>
        public List<Message> Messages { get; } = new();

        /// <summary>列表里显示的一行摘要：拿第一句"人说的话"，没有就拿第一条内容。</summary>
        public string Title()
        {
            foreach (var message in Messages)
            {
                if (message.FromUser && message.Text.Trim().Length > 0) return Short(message.Text);
            }

            foreach (var message in Messages)
            {
                if (!message.IsReport && message.Text.Trim().Length > 0) return Short(message.Text);
            }

            return Messages.Count > 0 ? Short(Messages[0].Text) : "";
        }

        private static string Short(string text)
        {
            var line = (text ?? "").Replace("\r", "").Replace("\n", " ").Trim();
            return line.Length > 28 ? line[..28] + "…" : line;
        }
    }

    /// <summary>一条消息。</summary>
    public sealed class Message
    {
        /// <summary>true = 老师说的；false = DeepSeek 说的。</summary>
        public bool FromUser { get; set; }

        /// <summary>消息正文。</summary>
        public string Text { get; set; } = "";

        /// <summary>是不是那份"整篇周报"（用来还原成报表样式而不是普通气泡）。</summary>
        public bool IsReport { get; set; }
    }

    /// <summary>
    /// 读某个班级的全部对话（新的在前）。
    ///
    /// ★ 返回值刻意分两种：
    ///   · **空表** = 服务器好好回了，只是这个班还没有对话 → 界面显示"还没有对话历史"；
    ///   · **null** = 没读到（断网 / 服务器报错）→ 界面必须说"暂时读不到"，
    ///     绝不能显示成"没有历史" —— 那会让老师以为自己的记录被删了。
    /// </summary>
    public static async Task<List<Session>?> LoadAsync(AuthApi? api, string className)
    {
        var sessions = new List<Session>();

        try
        {
            if (api is null || string.IsNullOrWhiteSpace(className)) return null;

            var result = await api.GetAsync(
                "/api/v2/chat/list?className=" + Uri.EscapeDataString(className));

            if (!result.Ok || result.Body is null) return null;
            if (result.Body["sessions"] is not JsonArray array) return sessions;

            foreach (var node in array)
            {
                if (node is not JsonObject item) continue;

                var session = new Session
                {
                    Id = JsonHelp.GetString(item, "id"),
                    At = JsonHelp.GetLong(item, "at"),
                    Updated = JsonHelp.GetLong(item, "updated"),
                };

                if (item["messages"] is JsonArray messages)
                {
                    foreach (var entry in messages)
                    {
                        if (entry is not JsonObject one) continue;

                        var text = JsonHelp.GetString(one, "text");
                        if (text.Length == 0) continue;

                        session.Messages.Add(new Message
                        {
                            FromUser = JsonHelp.GetBool(one, "fromUser"),
                            IsReport = JsonHelp.GetBool(one, "isReport"),
                            Text = text,
                        });
                    }
                }

                // 没有内容的对话不留（例如刚建就退出）
                if (session.Messages.Count == 0) continue;

                if (session.Id.Length == 0) session.Id = Guid.NewGuid().ToString("N");
                if (session.Updated <= 0) session.Updated = session.At;

                sessions.Add(session);
            }
        }
        catch
        {
            // 读不出来 = 没读到（返回 null，让界面说"暂时读不到"，而不是"没有历史"）
            return null;
        }

        return sessions.OrderByDescending(s => s.Updated).ToList();
    }

    /// <summary>
    /// 把**当前这段对话**写到服务器（按 班级 + id 覆盖或新增，其它段落不动）。
    ///
    /// ★ 每来一条消息就写一次：一次只有几 KB，且服务器是"写 .tmp 再原子替换"，
    ///   所以不会留下半个 JSON。失败只返回 false，不抛、也不阻塞界面
    ///   （调用方是 fire-and-forget，见 ClassQuantPage.SaveChatSession）。
    /// </summary>
    public static async Task<bool> SaveAsync(AuthApi? api, string className, string id,
                                            long startedAt, IEnumerable<Message> messages)
    {
        try
        {
            if (api is null || string.IsNullOrWhiteSpace(className) || string.IsNullOrEmpty(id))
            {
                return false;
            }

            var list = messages.Where(m => m.Text.Length > 0).ToList();
            if (list.Count == 0) return false;

            // 只留最近 MaxMessages 条（服务器那边还有一道上限）
            if (list.Count > MaxMessages) list = list.Skip(list.Count - MaxMessages).ToList();

            var current = new Session { Id = id, At = startedAt, Updated = UnixNow() };
            current.Messages.AddRange(list);

            var payload = new JsonObject
            {
                ["className"] = className,
                ["session"] = ToJson(current),
            };

            var result = await api.PostAsync("/api/v2/chat/save", payload);
            return result.Ok;
        }
        catch
        {
            return false;
        }
    }

    private static JsonObject ToJson(Session session)
    {
        var messages = new JsonArray();

        foreach (var message in session.Messages)
        {
            messages.Add(new JsonObject
            {
                ["fromUser"] = message.FromUser,
                ["isReport"] = message.IsReport,
                ["text"] = message.Text,
            });
        }

        return new JsonObject
        {
            ["id"] = session.Id,
            ["at"] = session.At,
            ["updated"] = session.Updated,
            ["messages"] = messages,
        };
    }

    private static long UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}
