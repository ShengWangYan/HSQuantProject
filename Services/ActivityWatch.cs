using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HensieyeQuant.Core;

namespace HensieyeQuant.Services;

/// <summary>
/// 老师端的"学生在干什么"轮询器（全局一个，见 AppState.ActivityWatch）。
///
/// ★ 为什么是轮询而不是长连接：服务端跑在 cPanel 的 Passenger 上，
///   长连接（SSE / WebSocket）在那种环境里很脆弱；几秒一次的轮询代价极小，
///   而且怎么都不会挂住。
///
/// ★ 游标（Cursor）用的是服务器写这条记录的时间（serverAt）：
///   每次只取"比上次那条更新"的，所以既不会重复，也不会因为断网把老消息再弹一遍。
///   用它而不是自增 id：文件只追加，"按时间过滤"天然单调，服务端不必维护额外计数。
///
/// ★ 第一次拉到的**不算新消息**（_priming）：老师刚打开软件就被一串旧操作刷屏
///   是打扰。第一次只把界面上的长条填上，之后新增的才提示。
/// ★ 只在**老师面板**轮询：这条链路本来就是给老师看的。
/// </summary>
public sealed class ActivityWatch
{
    /// <summary>多久轮询一次。</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    /// <summary>一次最多拿多少条（与服务器 activitylog.MAX_POLL 保持一致）。</summary>
    private const int MaxPoll = 50;

    private readonly AuthApi _api;

    private CancellationTokenSource? _loop;
    private bool _running;

    /// <summary>游标：上次收到的最后一条的 serverAt（空 = 还没拉过）。</summary>
    private string _cursor = "";

    /// <summary>是不是第一次拉（第一次的结果不触发"新通知"）。</summary>
    private bool _priming = true;

    public ActivityWatch(AuthApi api) => _api = api;

    /// <summary>
    /// 有**新**的学生端操作到了（一次一条，按时间先后）。
    /// ★ 第一次拉到的历史不会触发（见 _priming）。
    /// </summary>
    public event EventHandler<ActivityEntry>? Arrived;

    /// <summary>拉到任何一批（含第一次的历史）都会触发 —— 界面上的长条用它保持最新。</summary>
    public event EventHandler<ActivityEntry>? Refreshed;

    /// <summary>最近拉到的最后一条。</summary>
    public ActivityEntry? Latest { get; private set; }

    /// <summary>
    /// 最近收到的学生端操作（**最新在最前**，最多 <see cref="RecentCapacity"/> 条）。
    ///
    /// ★★ 为什么在这儿留一份（2026-10 按用户要求：「长条」点一下能看详细页）：
    ///   长条只显示**最新一条**（"刚才发生了什么"），而详细页要把**两个方向的消息**
    ///   按时间排在一起 —— "学生端那半边"就得有个列表可读。
    ///   服务器一次只回 50 条、游标又只管"比上次更新的"，所以就地攒一份：
    ///   轮询本来就在拉这些数据，攒它**不额外花一次请求**。
    /// ★ 第一次拉到的历史也收进来（那正是"刚打开软件时该看到的近况"），
    ///   它只是不触发长条之外的通知而已（见 _priming）。
    /// ★ 只在内存里：重启软件从服务器那 50 条起重新攒 —— 这条链路本来就是"近况"而非档案
    ///   （要长期流水请翻 storage/record 里的加减分档案，或「缘由记录」页）。
    /// ★ 只在 UI 线程上改（见 PollAsync 末尾那段 TryEnqueue），所以可以直接绑到界面。
    /// </summary>
    public ObservableCollection<ActivityEntry> Recent { get; } = new();

    /// <summary>Recent 最多留多少条（够详细页翻一阵；再多也没人看）。</summary>
    public const int RecentCapacity = 120;

    public void Start()
    {
        if (_running) return;
        _running = true;

        _loop = new CancellationTokenSource();
        var token = _loop.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await PollAsync().ConfigureAwait(false);
                    await Task.Delay(Interval, token).ConfigureAwait(false);
                }
                catch (TaskCanceledException)
                {
                    return;
                }
                catch
                {
                    // 轮询出任何问题都只是这一轮没拿到，歇一下继续
                    try { await Task.Delay(Interval, token).ConfigureAwait(false); } catch { return; }
                }
            }
        });
    }

    public void Stop()
    {
        try { _loop?.Cancel(); } catch { }

        _loop = null;
        _running = false;
    }

    /// <summary>换账号 / 退出登录时清掉游标，免得把上一个账号的记录当自己的。</summary>
    public void Reset()
    {
        _cursor = "";
        _priming = true;
        Latest = null;

        // ★ 那份历史也是上一个账号的，一起清掉（详细页读的就是它）
        try { Recent.Clear(); } catch { }
    }

    // ============================================================
    //  内部
    // ============================================================

    private async Task PollAsync()
    {
        // ★ 只在老师面板轮询：学生面板不需要知道"另一个学生端在干什么"
        if (AppState.Current.Panel != PanelMode.Head) return;

        ApiResult result;

        try
        {
            var payload = new JsonObject
            {
                ["since"] = _cursor,
                ["limit"] = MaxPoll,
            };

            result = await _api.PostAsync("/api/v2/activity/poll", payload).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (result.Offline || result.Status >= 400) return;
        if (result.Body?["records"] is not JsonArray records) return;

        var fresh = new List<ActivityEntry>();

        foreach (var item in records)
        {
            if (item is not JsonObject node) continue;

            var entry = ActivityEntry.FromJson(node);
            if (entry is null) continue;

            // ★ 只认学生端的操作：老师自己那边做的事不用通知自己。
            //   旧版本客户端不带 panel 字段，那种记录也收下（当学生端的）。
            if (entry.Panel.Length > 0 && entry.Panel != "student") continue;

            fresh.Add(entry);
        }

        // 游标要**先存下来**：哪怕这批一条都没通过筛选，也说明服务端已经把它发过来了，
        // 下次不该再拉一遍。
        if (result.Body?["cursor"] is { } cursorNode)
        {
            var next = cursorNode.ToString();
            if (next.Length > 0) _cursor = next;
        }

        if (fresh.Count == 0) return;

        var priming = _priming;
        _priming = false;

        // ★ 事件订阅方全是界面代码，所以统一回 UI 线程再抛。
        var dispatcher = App.Main?.DispatcherQueue;
        if (dispatcher is null) return;

        dispatcher.TryEnqueue(() =>
        {
            foreach (var entry in fresh)
            {
                Latest = entry;

                // ★ 攒进「消息详细页」要读的那份列表（最新在最前，超上限就丢最老的）
                Recent.Insert(0, entry);
                while (Recent.Count > RecentCapacity) Recent.RemoveAt(Recent.Count - 1);

                Refreshed?.Invoke(this, entry);

                if (!priming) Arrived?.Invoke(this, entry);
            }
        });
    }
}
