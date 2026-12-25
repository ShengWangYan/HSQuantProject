using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;
using HensieyeQuant.Core;

namespace HensieyeQuant.Services;

/// <summary>
/// 一次"学生在表格上做了什么"。
///
/// ★ 字段和服务器 storage/activity/&lt;账号&gt;.txt 里的一行**一一对应**：
///   客户端只负责把内容填对，形状由服务端统一（见 app/activitylog.py 的 clean()）。
/// ★ 为什么要分 Kind：老师端拿到之后要**拼成人话**
///   （"张三 日常 +1（10 → 11）"）。加减分看 Delta / Before / After，
///   改缘由、就地编辑看 Text —— 一个字段包不了两种东西。
/// </summary>
public sealed class ActivityEntry
{
    /// <summary>操作发生的**客户端**时间（精确到秒）。</summary>
    public string At { get; set; } = "";

    /// <summary>服务器收到的时间 —— 老师端就是拿它当"读到哪儿了"的游标。</summary>
    public string ServerAt { get; set; } = "";

    /// <summary>在哪台机器上操作的（学生端那台，见 AppState.DeviceName）。</summary>
    public string Actor { get; set; } = "";

    /// <summary>来自哪个面板：student = 学生端（老师端只关心这个）。</summary>
    public string Panel { get; set; } = "student";

    /// <summary>哪个班。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>操作种类：score（加减分）/ reason（写缘由）/ edit（就地编辑）/ other。</summary>
    public string Kind { get; set; } = "other";

    /// <summary>被操作的学生。</summary>
    public string Student { get; set; } = "";
    public string StudentNo { get; set; } = "";
    public long StudentId { get; set; }

    /// <summary>被操作的"分数段落 / 考核项"：中文名给人看，key 给程序对。</summary>
    public string Item { get; set; } = "";
    public string ItemKey { get; set; } = "";

    /// <summary>这次加减了多少（Kind = score 才有意义）。</summary>
    public double Delta { get; set; }

    /// <summary>操作前 / 后的分数（Kind = score 才有意义）。</summary>
    public double? Before { get; set; }
    public double? After { get; set; }

    /// <summary>文本类操作的新内容（Kind = reason / edit）。</summary>
    public string Text { get; set; } = "";

    /// <summary>缘由（没有就是空串）。</summary>
    public string Note { get; set; } = "";

    /// <summary>写盘/上传时用的 JSON 选项：中文按原样写，不转义成 \uXXXX（要给人看）。</summary>
    private static readonly JsonSerializerOptions LineOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    public JsonObject ToJson()
    {
        // ★ 先算成 JsonNode? 再赋值：三元表达式里 null 和 JsonValue 没有共同类型，
        //   直接写在索引器里编译器推不出来。
        JsonNode? before = Before is null ? null : JsonValue.Create(Before.Value);
        JsonNode? after = After is null ? null : JsonValue.Create(After.Value);

        return new JsonObject
        {
            ["at"] = At,
            ["actor"] = Actor,
            ["panel"] = Panel,
            ["className"] = ClassName,
            ["kind"] = Kind,
            ["student"] = Student,
            ["studentNo"] = StudentNo,
            ["studentId"] = StudentId,
            ["item"] = Item,
            ["itemKey"] = ItemKey,
            ["delta"] = Delta,
            ["before"] = before,
            ["after"] = after,
            ["text"] = Text,
            ["note"] = Note,
        };
    }

    /// <summary>存本地待传文件用的一行（与服务器上那一行的写法一致）。</summary>
    public string ToLine() => ToJson().ToJsonString(LineOptions);

    /// <summary>把本机待传文件里的一行读回来；解析不出来返回 null（坏行跳过即可）。</summary>
    public static ActivityEntry? FromLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        try
        {
            return JsonNode.Parse(line) is JsonObject node ? FromJson(node) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把服务器发回来的一条记录读成对象（老师端轮询时用）。</summary>
    public static ActivityEntry? FromJson(JsonObject node)
    {
        try
        {
            static string Text(JsonObject obj, string key)
                => obj[key] is { } value ? NodeText(value) : "";

            static double? Number(JsonObject obj, string key)
            {
                if (obj[key] is not { } value) return null;
                if (value is JsonValue json && json.TryGetValue<double>(out var number)) return number;

                return double.TryParse(value.ToString(), out var parsed) ? parsed : null;
            }

            return new ActivityEntry
            {
                At = Text(node, "at"),
                ServerAt = Text(node, "serverAt"),
                Actor = Text(node, "actor"),
                Panel = Text(node, "panel"),
                ClassName = Text(node, "className"),
                Kind = Text(node, "kind"),
                Student = Text(node, "student"),
                StudentNo = Text(node, "studentNo"),
                StudentId = node["studentId"] is { } id ? (long)(Number(node, "studentId") ?? 0) : 0,
                Item = Text(node, "item"),
                ItemKey = Text(node, "itemKey"),
                Delta = Number(node, "delta") ?? 0,
                Before = Number(node, "before"),
                After = Number(node, "after"),
                Text = Text(node, "text"),
                Note = Text(node, "note"),
            };
        }
        catch
        {
            return null;
        }
    }

    private static string NodeText(JsonNode node)
    {
        try
        {
            return node.GetValue<string>();
        }
        catch
        {
            return node.ToString();
        }
    }

    // ============================================================
    //  说人话
    // ============================================================

    /// <summary>
    /// 这次操作"做了什么"（不含人名）—— 弹窗的标题已经有人名了。
    ///
    /// ★ 文案固定中文，不走 Loc：内容本身就是中文数据（学生名、列名都是中文），
    ///   而且这条链路只服务老师端，做成四语言没有意义。
    /// </summary>
    public string Action()
    {
        switch (Kind)
        {
            case "score":
            {
                var what = Item.Length > 0 ? Item : "分数";
                var amount = Math.Abs(Delta).ToString("0.##");
                var sign = Delta >= 0 ? "+" : "-";

                // 有"操作前 / 后"才写这一段 —— 老师最关心的就是这个
                var range = Before is not null && After is not null
                    ? "（" + Number(Before.Value) + " → " + Number(After.Value) + "）"
                    : "";

                return what + " " + sign + amount + range;
            }

            case "reason":
                return "写了缘由：" + (Text.Length > 0 ? Text : "（空）");

            case "edit":
                return "改了 " + (Item.Length > 0 ? Item : "一格") + "：" + Text;

            default:
                return "操作了表格";
        }
    }

    /// <summary>完整一句话：谁 + 做了什么（界面上的长条用它）。</summary>
    public string Describe() => (Student.Length > 0 ? Student : "学生") + " " + Action();

    private static string Number(double value) => value.ToString("0.##");
}

/// <summary>
/// 学生端操作的上报器（全局一个，见 AppState.Activity）。
///
/// ★ 只在**学生面板**里记：老师自己改表格不需要通知自己。
/// ★ 为什么不是"点一下发一个请求"：连点几下就是几个请求，既慢又容易被限流。
///   这里把 300 毫秒内产生的操作合并成一批发出去。
/// ★ 发不出去怎么办：留在队列里，并**先落到本机文件**（断网时做的操作不会丢），
///   每 30 秒自动重试一次，联网后成批补传；全部传完就把本地文件删掉。
/// ★ 这份数据和 storage/record/（加减分流水）是两条线：
///   那边是长期档案，这边只是"让老师马上知道"的提示，所以各写各的。
/// </summary>
public sealed class ActivityRecorder
{
    /// <summary>一批最多发多少条（与服务器 activitylog.MAX_BATCH 保持一致）。</summary>
    private const int MaxBatch = 100;

    /// <summary>合并窗口：这段时间内连续产生的操作合成一次请求。</summary>
    private static readonly TimeSpan MergeWindow = TimeSpan.FromMilliseconds(300);

    /// <summary>没发出去时，每隔多久自动重试一轮。</summary>
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);

    private readonly AuthApi _api;
    private readonly List<ActivityEntry> _queue = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    private CancellationTokenSource? _merge;
    private bool _retrying;

    public ActivityRecorder(AuthApi api) => _api = api;

    /// <summary>还没传上去的条数。</summary>
    public int PendingCount
    {
        get
        {
            lock (_queue) return _queue.Count;
        }
    }

    // ============================================================
    //  写入侧
    // ============================================================

    /// <summary>
    /// 记一次学生端的操作。极快，可以直接在按钮回调 / 文本框事件里调。
    /// ★ 不是学生面板就什么都不做 —— 老师端自己操作不需要走这条通知。
    /// </summary>
    public void Log(ActivityEntry entry)
    {
        if (entry is null) return;

        try
        {
            if (AppState.Current.Panel != PanelMode.Student) return;
        }
        catch
        {
            return;
        }

        lock (_queue)
        {
            _queue.Add(entry);

            // 队列兜底上限：疯狂操作 + 长期断网时不能让它无限长下去。
            // 丢的是最早的（新的更有用）。
            while (_queue.Count > 2000) _queue.RemoveAt(0);
        }

        // ★ 先落盘：追加一行，代价极小 —— "刚点完就拔电源"这条也不会丢。
        AppendPending(entry);

        ScheduleFlush();
    }

    /// <summary>启动后台循环：每 30 秒看一次队列，有就补传。</summary>
    public void Start()
    {
        if (_retrying) return;
        _retrying = true;

        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await Task.Delay(RetryInterval).ConfigureAwait(false);

                    lock (_queue)
                    {
                        if (_queue.Count == 0) continue;
                    }

                    await PumpAsync().ConfigureAwait(false);
                }
                catch
                {
                    // 后台循环绝不能因为一次异常就退出
                }
            }
        });
    }

    /// <summary>
    /// 把上次退出前没传上去的操作读回队列（**登录之后**调用，因为要按账号分文件）。
    /// </summary>
    public void ResumePending()
    {
        try
        {
            // ★ 先清内存里的残留：换了账号之后，上一个账号没传完的记录
            //   绝不能发到新账号名下（本机缓存也是按账号分目录的）。
            lock (_queue) _queue.Clear();

            var path = LocalData.ActivityFile;
            if (!File.Exists(path)) return;

            foreach (var line in File.ReadAllLines(path))
            {
                var entry = ActivityEntry.FromLine(line);
                if (entry is not null)
                {
                    lock (_queue) _queue.Add(entry);
                }
            }

            if (PendingCount > 0) _ = PumpAsync();
        }
        catch
        {
            // 补传失败不该影响任何界面
        }
    }

    // ============================================================
    //  发送侧
    // ============================================================

    private void ScheduleFlush()
    {
        try
        {
            _merge?.Cancel();
            var source = new CancellationTokenSource();
            _merge = source;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(MergeWindow, source.Token).ConfigureAwait(false);
                }
                catch (TaskCanceledException)
                {
                    return;   // 还在连点：等下一次窗口
                }

                await PumpAsync().ConfigureAwait(false);
            });
        }
        catch
        {
            // 安排不上也没关系：30 秒的重试循环会兜住
        }
    }

    /// <summary>把队列里的操作成批发出去。单飞：同一时刻只有一个在跑。</summary>
    private async Task PumpAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            while (true)
            {
                List<ActivityEntry> batch;

                lock (_queue)
                {
                    if (_queue.Count == 0) break;
                    batch = _queue.Take(MaxBatch).ToList();
                }

                if (!await SendAsync(batch).ConfigureAwait(false)) break;
            }

            // 全传完了：本机那份待传文件就没用了
            lock (_queue)
            {
                if (_queue.Count == 0) ClearPending();
            }
        }
        catch
        {
            // 发不出去就留着，等下一轮
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>发一批。返回 true = 这批可以出队（发出去了，或服务端明确拒收）。</summary>
    private async Task<bool> SendAsync(List<ActivityEntry> batch)
    {
        JsonArray records;

        try
        {
            records = new JsonArray();

            foreach (var entry in batch)
            {
                records.Add(entry.ToJson());
            }
        }
        catch
        {
            // 序列化都失败：这批没法发，直接丢掉（留在队列里会一直卡住后面的）
            lock (_queue) _queue.RemoveAll(item => batch.Contains(item));
            return true;
        }

        var payload = new JsonObject { ["records"] = records };

        ApiResult result;

        try
        {
            result = await _api.PostAsync("/api/v2/activity/append", payload).ConfigureAwait(false);
        }
        catch
        {
            return false;   // 网络问题：留着
        }

        if (result.Offline) return false;

        if (result.Status < 400)
        {
            lock (_queue) _queue.RemoveAll(item => batch.Contains(item));
            return true;
        }

        // ★ 4xx = 这批数据服务端不收（字段不合格之类）。
        //   留着只会把后面所有操作堵死，所以按"已处理"丢掉。
        // ★ 5xx 相反：是服务端临时出问题，留着重试。
        if (result.Status < 500)
        {
            lock (_queue) _queue.RemoveAll(item => batch.Contains(item));
            return true;
        }

        return false;
    }

    // ============================================================
    //  本机暂存
    // ============================================================

    private static void AppendPending(ActivityEntry entry)
    {
        try
        {
            var path = LocalData.ActivityFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, entry.ToLine() + Environment.NewLine);
        }
        catch
        {
            // 落盘失败不影响在内存里排队（只是重启后会丢这一条）
        }
    }

    private static void ClearPending()
    {
        try
        {
            var path = LocalData.ActivityFile;
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 删不掉也无所谓：下次启动会把它读回来，但那时队列是空的，不会再发错
        }
    }
}
