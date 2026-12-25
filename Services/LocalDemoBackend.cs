using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// 开源演示版的本机接口。不连接任何线上服务器。
/// 登录只认公开演示账号，班级表 / 设置 / 记录都写在本机。
/// </summary>
internal static class LocalDemoBackend
{
    public static readonly bool Enabled = true;

    /// <summary>公开演示账号。所有协作者用同一组即可登录查看。</summary>
    public const string DemoUser = "demo";

    /// <summary>公开演示口令，与账号相同，方便记忆。</summary>
    public const string DemoPassword = "demo";

    private const string DemoEmail = "demo@example.com";
    private const string DemoDisplayName = "演示账号";

    private static readonly object Gate = new();

    public static ApiResult Handle(HttpMethod method, string path, JsonObject? body, string? access)
    {
        try
        {
            var (route, query) = Split(path);
            var verb = method.Method.ToUpperInvariant();

            if (route == "/api/v2/auth/login" && verb == "POST")
                return Login(body);

            if (route == "/api/v2/auth/refresh" && verb == "POST")
                return SessionBody();

            if (route is "/api/v2/auth/register" or "/api/v2/auth/verify-email"
                or "/api/v2/auth/resend-code" or "/api/v2/auth/password/forgot"
                or "/api/v2/auth/password/reset")
            {
                return Fail("开源演示版请使用公开账号 demo / demo 登录。");
            }

            if (route == "/api/v2/auth/qr/create" && verb == "POST")
                return Fail("开源演示版不提供扫码登录，请使用账号 demo / demo。");

            if (route.StartsWith("/api/v2/auth/qr/poll", StringComparison.Ordinal))
                return Ok(new JsonObject { ["status"] = "expired" });

            if (route is "/api/v2/auth/logout" or "/api/v2/auth/logout-all")
                return Ok();

            if (!HasToken(access) && NeedsAuth(route))
                return new ApiResult { Ok = false, Status = 401, Relogin = true, Message = "尚未登录" };

            return verb switch
            {
                "GET" => HandleGet(route, query),
                "POST" => HandlePost(route, body),
                "DELETE" => Ok(),
                _ => Fail("不支持的请求"),
            };
        }
        catch (Exception ex)
        {
            return Fail("本机演示数据读写失败：" + ex.Message);
        }
    }

    private static bool NeedsAuth(string route) =>
        route.StartsWith("/api/v2/", StringComparison.Ordinal)
        && !route.StartsWith("/api/v2/auth/login", StringComparison.Ordinal)
        && !route.StartsWith("/api/v2/auth/refresh", StringComparison.Ordinal);

    private static bool HasToken(string? access) =>
        !string.IsNullOrEmpty(access) && access.StartsWith("oss-", StringComparison.Ordinal);

    private static ApiResult Login(JsonObject? body)
    {
        var identifier = JsonHelp.GetString(body, "identifier").Trim();
        var password = JsonHelp.GetString(body, "password");

        var userOk = identifier.Equals(DemoUser, StringComparison.OrdinalIgnoreCase)
                     || identifier.Equals(DemoEmail, StringComparison.OrdinalIgnoreCase);

        if (!userOk || password != DemoPassword)
            return Fail("账号或口令不正确。开源演示版请使用 demo / demo。");

        LocalData.Account = DemoUser;
        return SessionBody();
    }

    private static ApiResult SessionBody()
    {
        var token = "oss-" + Guid.NewGuid().ToString("N");
        return Ok(new JsonObject
        {
            ["access"] = token,
            ["refresh"] = token + "-r",
            ["accessExpiresIn"] = 86400 * 30,
            ["user"] = UserObject(),
            ["activation"] = ActivationObject(),
        });
    }

    private static JsonObject UserObject() => new()
    {
        ["username"] = DemoUser,
        ["displayName"] = DemoDisplayName,
        ["email"] = DemoEmail,
        ["emailVerified"] = true,
        ["role"] = "head",
        ["roleName"] = "班主任",
        ["avatar"] = ReadProfile()["avatar"]?.DeepClone(),
    };

    private static JsonObject ActivationObject() => new()
    {
        ["activated"] = true,
        ["unknown"] = true,
        ["plan"] = "open-source",
        ["keyMasked"] = "",
        ["activatedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
    };

    private static ApiResult HandleGet(string route, Dictionary<string, string> query)
    {
        if (route == "/api/v2/auth/me")
        {
            return Ok(new JsonObject
            {
                ["user"] = UserObject(),
                ["activation"] = ActivationObject(),
            });
        }

        if (route == "/api/v2/auth/devices")
        {
            return Ok(new JsonObject
            {
                ["devices"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = 1,
                        ["deviceName"] = SessionStore.DeviceName,
                        ["lastSeenAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    },
                },
                ["currentDevice"] = 1,
            });
        }

        if (route == "/api/v2/profile")
        {
            var profile = ReadProfile();
            var user = UserObject();
            user["displayName"] = JsonHelp.GetString(profile, "displayName", DemoDisplayName);
            user["avatar"] = JsonHelp.GetString(profile, "avatar");
            return Ok(new JsonObject
            {
                ["user"] = user,
                ["devices"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = 1,
                        ["deviceName"] = SessionStore.DeviceName,
                        ["lastSeenAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    },
                },
                ["currentDevice"] = 1,
            });
        }

        if (route == "/api/v2/class/list")
        {
            var classes = new JsonArray();
            foreach (var name in LocalData.ExistingClasses())
            {
                classes.Add(new JsonObject { ["className"] = DisplayClassName(name) });
            }
            return Ok(new JsonObject { ["classes"] = classes });
        }

        if (route == "/api/v2/class/sheet")
        {
            var className = Query(query, "className");
            var data = LocalData.ReadObject(LocalData.ClassPath(className));
            if (data is null)
            {
                return Ok(new JsonObject
                {
                    ["empty"] = true,
                    ["data"] = null,
                    ["rev"] = "",
                });
            }

            return Ok(new JsonObject
            {
                ["data"] = data.DeepClone(),
                ["rev"] = RevOf(data),
            });
        }

        if (route == "/api/v2/class/rev")
        {
            var className = Query(query, "className");
            var data = LocalData.ReadObject(LocalData.ClassPath(className));
            return Ok(new JsonObject { ["rev"] = data is null ? "" : RevOf(data) });
        }

        if (route == "/api/v2/prefs")
        {
            var prefs = LocalData.ReadObject(PrefsFile()) ?? new JsonObject();
            return Ok(new JsonObject { ["prefs"] = prefs.DeepClone() });
        }

        if (route == "/api/v2/setting/get")
        {
            var settings = LocalData.ReadObject(SettingsFile()) ?? new JsonObject();
            return Ok(new JsonObject { ["settings"] = settings.DeepClone() });
        }

        if (route == "/api/v2/punish/list")
        {
            var items = LocalData.ReadArray(PunishFile()) ?? new JsonArray();
            return Ok(new JsonObject { ["items"] = items.DeepClone() });
        }

        if (route == "/api/v2/reason/list")
        {
            var records = LoadReasons();
            var beforeId = long.TryParse(Query(query, "beforeId"), out var bid) ? bid : 0;
            var limit = int.TryParse(Query(query, "limit"), out var lim) ? Math.Max(1, lim) : 200;

            IEnumerable<JsonNode?> filtered = records;
            if (beforeId > 0)
                filtered = records.Where(n => n is JsonObject o && JsonHelp.GetLong(o, "id") < beforeId);

            var page = new JsonArray();
            foreach (var node in filtered.Take(limit))
            {
                if (node is not null) page.Add(node.DeepClone());
            }

            return Ok(new JsonObject
            {
                ["records"] = page,
                ["total"] = records.Count,
            });
        }

        if (route == "/api/v2/daily/summary")
            return Ok(BuildDaily(Query(query, "className")));

        if (route == "/api/v2/chat/list")
        {
            var className = Query(query, "className");
            var all = LocalData.ReadObject(ChatFile()) ?? new JsonObject();
            var sessions = all[className] as JsonArray ?? new JsonArray();
            return Ok(new JsonObject { ["sessions"] = sessions.DeepClone() });
        }

        if (route == "/api/v2/report/list")
        {
            var className = Query(query, "className");
            var reports = new JsonArray();
            var dir = ReportDir(className);
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.GetFiles(dir, "*.txt").OrderByDescending(f => f))
                {
                    reports.Add(new JsonObject { ["name"] = Path.GetFileName(file) });
                }
            }
            return Ok(new JsonObject { ["reports"] = reports });
        }

        if (route == "/api/v2/report/read")
        {
            var className = Query(query, "className");
            var name = Query(query, "name");
            var file = Path.Combine(ReportDir(className), Path.GetFileName(name));
            var text = File.Exists(file) ? File.ReadAllText(file) : "";
            return Ok(new JsonObject { ["text"] = text });
        }

        return Ok();
    }

    private static ApiResult HandlePost(string route, JsonObject? body)
    {
        body ??= new JsonObject();

        if (route == "/api/v2/class/sheet")
        {
            var className = JsonHelp.GetString(body, "className");
            var data = JsonHelp.GetObject(body, "data") ?? new JsonObject();
            LocalData.Write(LocalData.ClassPath(className), data.DeepClone() as JsonObject);
            return Ok(new JsonObject { ["rev"] = RevOf(data) });
        }

        if (route == "/api/v2/prefs")
        {
            var prefs = LocalData.ReadObject(PrefsFile()) ?? new JsonObject();
            var key = JsonHelp.GetString(body, "key");
            if (key.Length > 0) prefs[key] = body["value"]?.DeepClone();
            LocalData.Write(PrefsFile(), prefs);
            return Ok(new JsonObject { ["prefs"] = prefs.DeepClone() });
        }

        if (route == "/api/v2/setting/save")
        {
            var settings = LocalData.ReadObject(SettingsFile()) ?? new JsonObject();
            if (body["settings"] is JsonObject incoming)
            {
                foreach (var pair in incoming)
                    settings[pair.Key] = pair.Value?.DeepClone();
            }
            LocalData.Write(SettingsFile(), settings);
            return Ok(new JsonObject { ["settings"] = settings.DeepClone() });
        }

        if (route == "/api/v2/punish/save")
        {
            var items = LocalData.ReadArray(PunishFile()) ?? new JsonArray();
            var item = JsonHelp.GetObject(body, "item");
            if (item is not null)
            {
                var id = JsonHelp.GetString(item, "id");
                var replaced = false;
                for (var i = 0; i < items.Count; i++)
                {
                    if (items[i] is JsonObject existing && JsonHelp.GetString(existing, "id") == id)
                    {
                        items[i] = item.DeepClone();
                        replaced = true;
                        break;
                    }
                }
                if (!replaced) items.Add(item.DeepClone());
                LocalData.Write(PunishFile(), items);
            }
            return Ok(new JsonObject { ["items"] = items.DeepClone() });
        }

        if (route == "/api/v2/punish/delete")
        {
            var id = JsonHelp.GetString(body, "id");
            var items = LocalData.ReadArray(PunishFile()) ?? new JsonArray();
            var kept = new JsonArray();
            foreach (var node in items)
            {
                if (node is JsonObject existing && JsonHelp.GetString(existing, "id") == id) continue;
                if (node is not null) kept.Add(node.DeepClone());
            }
            LocalData.Write(PunishFile(), kept);
            return Ok();
        }

        if (route == "/api/v2/reason/log")
        {
            var records = LoadReasons();
            var nextId = 1L;
            foreach (var node in records)
            {
                if (node is JsonObject o) nextId = Math.Max(nextId, JsonHelp.GetLong(o, "id") + 1);
            }

            var record = body.DeepClone() as JsonObject ?? new JsonObject();
            record["id"] = nextId;
            if (JsonHelp.GetString(record, "createdAt").Length == 0)
                record["createdAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            records.Insert(0, record);
            SaveReasons(records);
            return Ok(new JsonObject { ["id"] = nextId });
        }

        if (route is "/api/v2/feedback/soft" or "/api/v2/activity/append"
            or "/api/v2/record/append" or "/api/v2/auth/password/change"
            or "/api/v2/auth/email/change" or "/api/v2/auth/email/confirm"
            or "/api/v2/license/unbind")
        {
            return Ok();
        }

        if (route == "/api/v2/activity/poll")
        {
            return Ok(new JsonObject
            {
                ["records"] = new JsonArray(),
                ["cursor"] = JsonHelp.GetLong(body, "since"),
            });
        }

        if (route == "/api/v2/profile")
        {
            var profile = ReadProfile();
            if (body.ContainsKey("nickname"))
                profile["displayName"] = JsonHelp.GetString(body, "nickname");
            if (body.ContainsKey("avatar"))
                profile["avatar"] = JsonHelp.GetString(body, "avatar");
            LocalData.Write(ProfileFile(), profile);
            return Ok(new JsonObject { ["user"] = UserObject() });
        }

        if (route == "/api/v2/license/activate" || route == "/api/v2/license/verify")
        {
            return Ok(new JsonObject
            {
                ["activation"] = ActivationObject(),
                ["activated"] = true,
            });
        }

        if (route == "/api/v2/chat/save")
        {
            var className = JsonHelp.GetString(body, "className");
            var session = JsonHelp.GetObject(body, "session");
            var all = LocalData.ReadObject(ChatFile()) ?? new JsonObject();
            var sessions = all[className] as JsonArray ?? new JsonArray();
            if (session is not null)
            {
                var id = JsonHelp.GetString(session, "id");
                var replaced = false;
                for (var i = 0; i < sessions.Count; i++)
                {
                    if (sessions[i] is JsonObject existing && JsonHelp.GetString(existing, "id") == id)
                    {
                        sessions[i] = session.DeepClone();
                        replaced = true;
                        break;
                    }
                }
                if (!replaced) sessions.Insert(0, session.DeepClone());
            }
            all[className] = sessions;
            LocalData.Write(ChatFile(), all);
            return Ok();
        }

        if (route == "/api/v2/report/generate")
        {
            return Ok(new JsonObject
            {
                ["text"] = "",
                ["message"] = "开源演示版未接入云端 AI，将使用本机汇总。",
            });
        }

        if (route == "/api/v2/report/chat")
        {
            return Ok(new JsonObject
            {
                ["text"] = "这是开源演示版。云端 AI 已关闭，你可以继续查看班级表、座位表和本地功能。",
            });
        }

        if (route == "/api/v2/report/save")
        {
            var className = JsonHelp.GetString(body, "className");
            var text = JsonHelp.GetString(body, "text");
            var dir = ReportDir(className);
            Directory.CreateDirectory(dir);
            var name = DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt";
            File.WriteAllText(Path.Combine(dir, name), text);
            return Ok(new JsonObject { ["name"] = name });
        }

        if (route == "/api/v2/auth/account/delete")
            return Fail("开源演示账号不能注销。");

        return Ok();
    }

    private static JsonObject BuildDaily(string className)
    {
        var positive = new JsonArray();
        var negative = new JsonArray();
        var data = LocalData.ReadObject(LocalData.ClassPath(className));
        var sheet = QuantSheet.From(className, data);
        var hasActivity = false;

        foreach (var student in sheet.Students)
        {
            var total = QuantSheet.CellNumber(student, "daily");
            foreach (var col in sheet.Columns)
            {
                var key = QuantSheet.AsString(col["key"]);
                if (key.Length > 0) total += QuantSheet.CellNumber(student, key);
            }

            var row = new JsonObject
            {
                ["no"] = QuantSheet.Cell(student, "no"),
                ["name"] = QuantSheet.Cell(student, "name"),
                ["total"] = total,
                ["dayDelta"] = 0,
            };

            if (total != 0) hasActivity = true;
            if (total >= 0) positive.Add(row);
            else negative.Add(row);
        }

        return new JsonObject
        {
            ["date"] = DateTime.Now.ToString("yyyy-MM-dd"),
            ["saved"] = false,
            ["fileName"] = "",
            ["hasActivity"] = hasActivity,
            ["positive"] = positive,
            ["negative"] = negative,
        };
    }

    private static JsonArray LoadReasons()
    {
        lock (Gate)
        {
            return LocalData.ReadArray(LocalData.ReasonsFile) ?? new JsonArray();
        }
    }

    private static void SaveReasons(JsonArray records)
    {
        lock (Gate)
        {
            LocalData.Write(LocalData.ReasonsFile, records);
        }
    }

    private static JsonObject ReadProfile() =>
        LocalData.ReadObject(ProfileFile()) ?? new JsonObject
        {
            ["displayName"] = DemoDisplayName,
            ["avatar"] = "",
        };

    private static string PrefsFile() =>
        LocalData.PrefsPath(DemoUser);

    private static string SettingsFile() =>
        Path.Combine(AccountRoot(), "remote-settings.json");

    private static string PunishFile() =>
        Path.Combine(AccountRoot(), "punish.json");

    private static string ChatFile() =>
        Path.Combine(AccountRoot(), "chats.json");

    private static string ProfileFile() =>
        Path.Combine(AccountRoot(), "profile.json");

    private static string ReportDir(string className)
    {
        var safe = string.Join("_", (className ?? "").Split(Path.GetInvalidFileNameChars()));
        if (string.IsNullOrWhiteSpace(safe)) safe = "class";
        return Path.Combine(AccountRoot(), "reports", safe);
    }

    private static string AccountRoot()
    {
        var dir = Path.Combine(LocalData.Root, "accounts", DemoUser);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string DisplayClassName(string fileName)
    {
        var digits = new string(fileName.Where(char.IsAsciiDigit).ToArray());
        return digits.Length > 0 ? digits + " 班" : fileName;
    }

    private static string RevOf(JsonObject data)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(data.ToJsonString()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private static (string Route, Dictionary<string, string> Query) Split(string path)
    {
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var raw = path ?? "";
        var q = raw.IndexOf('?');
        var route = q >= 0 ? raw[..q] : raw;
        if (q >= 0)
        {
            foreach (var part in raw[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq < 0) query[Uri.UnescapeDataString(part)] = "";
                else query[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
            }
        }
        return (route, query);
    }

    private static string Query(Dictionary<string, string> query, string key) =>
        query.TryGetValue(key, out var value) ? value : "";

    private static ApiResult Ok(JsonObject? body = null)
    {
        body ??= new JsonObject();
        body["ok"] = true;
        return new ApiResult { Ok = true, Status = 200, Body = body, Message = JsonHelp.GetString(body, "message") };
    }

    private static ApiResult Fail(string message) =>
        new()
        {
            Ok = false,
            Status = 400,
            Message = message,
            Body = new JsonObject { ["ok"] = false, ["message"] = message },
        };
}
