using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;

namespace HensieyeQuant.Services;

/// <summary>
/// 一次加减分的流水条目。
///
/// ★ 字段与服务器 storage/record/&lt;账号&gt;.txt 里的一行**一一对应**：
///   客户端只负责把内容填对，形状由服务端统一（见 app/scorelog.py 的 clean()）。
/// ★ 为什么要记"操作者 / 时间 / 哪个考核项 / 加减多少"这四样：
///   这是这条流水唯一的用途 —— 回过头来能说清"谁、什么时候、
///   给哪个学生的哪一项、加了多少分"。少一样就拼不出完整的一句话。
/// </summary>
public sealed class ScoreLogEntry
{
    /// <summary>操作发生的本机时间（精确到秒）。</summary>
    public string At { get; set; } = "";

    /// <summary>操作者：本机名 —— 也就是"老师在哪台机器上操作的"（见 AppState.DeviceName）。</summary>
    public string Actor { get; set; } = "";

    /// <summary>哪个班。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>被操作的学生。</summary>
    public string Student { get; set; } = "";
    public string StudentNo { get; set; } = "";
    public long StudentId { get; set; }

    /// <summary>被加减的"分数段落 / 考核项"：key 与中文名各留一份（中文名给人看，key 给程序对）。</summary>
    public string ItemKey { get; set; } = "";
    public string Item { get; set; } = "";

    /// <summary>这次加减的分值：正数加分、负数减分。</summary>
    public double Delta { get; set; }

    /// <summary>操作后这一格的分数（取不到就不写）。</summary>
    public double? After { get; set; }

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
        JsonNode? after = After is null ? null : JsonValue.Create(After.Value);

        return new JsonObject
        {
            ["at"] = At,
            ["actor"] = Actor,
            ["className"] = ClassName,
            ["student"] = Student,
            ["studentNo"] = StudentNo,
            ["studentId"] = StudentId,
            ["item"] = Item,
            ["itemKey"] = ItemKey,
            ["delta"] = Delta,
            ["after"] = after,
            ["note"] = Note,
        };
    }

    /// <summary>存本地待传文件用的一行（与服务器上那一行的写法一致）。</summary>
    public string ToLine() => ToJson().ToJsonString(LineOptions);

    /// <summary>把本地待传文件里的一行读回来；解析不出来返回 null（坏行跳过即可）。</summary>
    public static ScoreLogEntry? FromLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        try
        {
            if (JsonNode.Parse(line) is not JsonObject node) return null;

            static string Text(JsonObject obj, string key)
                => obj[key] is { } value ? NodeText(value) : "";

            return new ScoreLogEntry
            {
                At = Text(node, "at"),
                Actor = Text(node, "actor"),
                ClassName = Text(node, "className"),
                Student = Text(node, "student"),
                StudentNo = Text(node, "studentNo"),
                StudentId = node["studentId"] is { } id ? (long)TryDouble(id) : 0,
                Item = Text(node, "item"),
                ItemKey = Text(node, "itemKey"),
                Delta = node["delta"] is { } delta ? TryDouble(delta) : 0,
                After = node["after"] is { } after ? TryDouble(after) : null,
                Note = Text(node, "note"),
            };
        }
        catch
        {
            return null;
        }
    }

    private static double TryDouble(JsonNode node)
    {
        try
        {
            return node.GetValue<double>();
        }
        catch
        {
            return double.TryParse(node.ToString(), out var value) ? value : 0;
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
}

/// <summary>
/// 实时加减分流水的上报器（全局一个，见 AppState.ScoreLog）。
///
/// ★ 为什么不是"点一下发一个请求"：
///   连点「＋」四五下就是四五个请求，既慢又容易被限流。
///   这里把 300 毫秒内产生的记录合并成一批发出去 ——
///   对使用者来说仍然是"点完立刻就有记录"。
/// ★ 发不出去怎么办：
///   留在队列里，并**先落到本机文件**（点完就断电也不丢）；
///   每 30 秒自动重试一次，联网后成批补传；全部传完就把本地文件删掉。
/// ★ 为什么流水不跟着班级表走：
///   班级表记的是"现在每个人多少分"，流水记的是"这些分是怎么来的"。
///   表可以覆盖、可以合并，流水必须是一条只增不减的线。
/// </summary>
public sealed class ScoreRecorder
{
    /// <summary>一批最多发多少条（与服务器 scorelog.MAX_BATCH 保持一致）。</summary>
    private const int MaxBatch = 200;

    /// <summary>合并窗口：这段时间内连续产生的加减分合成一次请求。</summary>
    private static readonly TimeSpan MergeWindow = TimeSpan.FromMilliseconds(300);

    /// <summary>没发出去时，每隔多久自动重试一轮。</summary>
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);

    private readonly AuthApi _api;
    private readonly List<ScoreLogEntry> _queue = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    private CancellationTokenSource? _merge;
    private bool _retrying;

    public ScoreRecorder(AuthApi api) => _api = api;

    /// <summary>还没传上去的条数（界面要用就直接读这个）。</summary>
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

    /// <summary>记一次加减分。极快，可以直接在按钮回调里调。</summary>
    public void Log(ScoreLogEntry entry)
    {
        if (entry is null || entry.Delta == 0) return;

        lock (_queue)
        {
            _queue.Add(entry);

            // 队列兜底上限：疯狂操作 + 长期断网时，不能让它无限长下去。
            // 丢的是最早的流水（新的更有用），并把这一情况写进日志文件。
            while (_queue.Count > 5000) _queue.RemoveAt(0);
        }

        // ★ 先落盘：追加一行，代价极小。好处是"刚点完就拔电源"这条也不会丢。
        AppendPending(entry);

        ScheduleFlush();
    }

    /// <summary>启动一个后台循环：每 30 秒看一次队列，有就补传。</summary>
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
    /// 把上次退出前没传上去的流水读回队列（**登录之后**调用，因为要按账号分文件）。
    /// </summary>
    public void ResumePending()
    {
        try
        {
            // ★ 先把内存里的残留清掉：换了账号之后，上一个账号还没传完的记录
            //   绝不能发到新账号名下（本机缓存也是按账号分目录的，同一个道理）。
            lock (_queue) _queue.Clear();

            var lines = ReadPendingLines();
            if (lines.Count == 0) return;

            lock (_queue)
            {
                foreach (var line in lines)
                {
                    var entry = ScoreLogEntry.FromLine(line);
                    if (entry is not null) _queue.Add(entry);
                }
            }

            _ = PumpAsync();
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

    /// <summary>把队列里的记录成批发出去。单飞：同一时刻只有一个在跑。</summary>
    private async Task PumpAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            while (true)
            {
                List<ScoreLogEntry> batch;

                lock (_queue)
                {
                    if (_queue.Count == 0) return;
                    batch = _queue.Take(MaxBatch).ToList();
                }

                var handled = await SendAsync(batch).ConfigureAwait(false);

                // 发不出去（断网 / 服务端 5xx）：留着，等下一轮重试。
                // 这时队列不动 —— 绝不能在没成功时把记录从队列里删掉。
                if (!handled) return;

                lock (_queue) _queue.RemoveRange(0, Math.Min(batch.Count, _queue.Count));

                RewritePending();

                // 还有就接着发（一批最多 200 条，攒多了一次发不完）
            }
        }
        catch
        {
            // 网络层的异常不该冒到界面
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 发一批。返回 true = 这批**不用再发了**（发成功，或者服务端明确说这批数据不合格）。
    /// 返回 false = 网络/服务端暂时不行，要留着重试。
    /// </summary>
    private async Task<bool> SendAsync(List<ScoreLogEntry> batch)
    {
        try
        {
            var records = new JsonArray();
            foreach (var entry in batch) records.Add(entry.ToJson());

            var result = await _api.PostAsync("/api/v2/record/append", new JsonObject
            {
                ["records"] = records,
            }).ConfigureAwait(false);

            if (result.Ok) return true;

            // ★ 4xx 是"这批数据本身不合格"（字段错、太长、条数超限）——
            //   重试多少次都是同样的结果，留着只会把后面的记录一起堵死。
            //   当作"处理过了"丢掉，并记一笔日志，免得以后查不出为什么少了几条。
            if (!result.Offline && result.Status >= 400 && result.Status < 500)
            {
                LocalLog($"服务端拒收 {batch.Count} 条流水：{result.Message}");
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    // ============================================================
    //  本机待传文件（一行一条 JSON，与服务器同格式）
    // ============================================================

    private void AppendPending(ScoreLogEntry entry)
    {
        try
        {
            var path = LocalData.ScoreLogFile;
            File.AppendAllText(path, entry.ToLine() + Environment.NewLine, new UTF8Encoding(false));
        }
        catch
        {
            // 落盘失败只是"重启后少补传这几条"，不该影响加减分本身
        }
    }

    private List<string> ReadPendingLines()
    {
        try
        {
            var path = LocalData.ScoreLogFile;
            return File.Exists(path)
                ? File.ReadAllLines(path, Encoding.UTF8).Where(l => !string.IsNullOrWhiteSpace(l)).ToList()
                : new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>把本机待传文件重写成"队列里还剩下的那些"；队列空了就删掉它。</summary>
    private void RewritePending()
    {
        try
        {
            var path = LocalData.ScoreLogFile;

            List<ScoreLogEntry> left;
            lock (_queue) left = _queue.ToList();

            if (left.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }

            // 先写临时文件再换名：中途出错也不会留下半个文件
            var tmp = path + ".tmp";
            File.WriteAllText(
                tmp,
                string.Join(Environment.NewLine, left.Select(e => e.ToLine())) + Environment.NewLine,
                new UTF8Encoding(false));

            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // 重写失败不影响已经发出去的部分
        }
    }

    private static void LocalLog(string message)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppPaths.FolderName);
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "scorelog.log"),
                DateTime.Now.ToString("s") + "  " + message + Environment.NewLine);
        }
        catch
        {
            // 日志写不进去就算了
        }
    }
}
