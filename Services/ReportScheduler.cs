using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// 班级周报的**应用级**定时生成。
///
/// ★ 为什么不能只靠表格页里的定时器：老师不会整天开着那个页面，
///   "每天 11:50 自动生成"就形同虚设。这个调度器由 App 持有，
///   到点自己去读本机数据、算好、调服务器生成、再存回去。
/// ★ 为什么不用 UI 定时器：整个过程是纯 IO + 网络，不该占着 UI 线程，
///   也不该因为界面卡住就错过时间点（与 AutoExporter 同一套取舍）。
/// ★ 到点后**只做一次**：靠"最近一份是否在 20 小时内"判断，
///   绝不重复消耗 AI 额度。
/// </summary>
internal sealed class ReportScheduler : IDisposable
{
    private readonly AppState _state;

    private Timer? _timer;
    private bool _busy;
    private bool _disposed;

    public ReportScheduler(AppState state) => _state = state;

    /// <summary>启动调度：先等 20 秒（让登录态就绪），之后每分钟看一次。</summary>
    public void Start()
    {
        if (_disposed) return;

        try
        {
            _timer?.Dispose();
            _timer = new Timer(
                _ => _ = TickAsync(),
                state: null,
                dueTime: TimeSpan.FromSeconds(20),
                period: TimeSpan.FromMinutes(1));
        }
        catch
        {
            // 起不来只是少了"到点自动生成"，打开表格页时照样会生成
        }
    }

    public void Dispose()
    {
        _disposed = true;

        try
        {
            _timer?.Dispose();
            _timer = null;
        }
        catch
        {
            // 释放失败不影响退出
        }
    }

    /// <summary>每分钟跑一次：到点、且最近还没生成过，就生成一份。</summary>
    private async Task TickAsync()
    {
        if (_disposed || _busy) return;

        try
        {
            var settings = _state.Settings;

            if (!settings.AutoReportEnabled) return;
            if (!TimeSpan.TryParse(settings.AutoReportTime, out var target)) return;
            if (DateTime.Now.TimeOfDay < target) return;

            _busy = true;

            try
            {
                if (await HasRecentReportAsync().ConfigureAwait(false)) return;
                await GenerateAsync().ConfigureAwait(false);
            }
            finally
            {
                _busy = false;
            }
        }
        catch
        {
            // 后台任务里出错绝不能把进程带崩
        }
    }

    /// <summary>
    /// 最近一份周报是不是刚刚生成的（20 小时内）。
    ///
    /// ★ 为什么不用"文件名是不是今天"：文件名的时间戳是**服务器时钟**写的，
    ///   而服务器跟我们不在一个时区 —— 差 12 小时的话，"今天有没有"会判错，
    ///   结果要么重复生成、要么整天不生成。按"距今 20 小时以内"判断，
    ///   跨时区也稳。
    /// </summary>
    private async Task<bool> HasRecentReportAsync()
    {
        var (className, sheet) = await ResolveAsync().ConfigureAwait(false);
        if (className.Length == 0 || sheet is null) return true;   // 没班级就别做

        var result = await _state.Auth
            .GetAsync("/api/v2/report/list?className=" + Uri.EscapeDataString(className))
            .ConfigureAwait(false);

        if (!result.Ok || result.Body?["reports"] is not JsonArray items) return false;

        var now = DateTime.Now;

        foreach (var item in items)
        {
            if (item is not JsonObject obj) continue;

            var stamp = ParseStamp(QuantSheet.AsString(obj["name"]));
            if (stamp is null) continue;

            if (Math.Abs((now - stamp.Value).TotalHours) < 20) return true;
        }

        return false;
    }

    /// <summary>读本机数据 → 算事实 → 交给服务器生成 → 存回去。</summary>
    private async Task GenerateAsync()
    {
        var (className, sheet) = await ResolveAsync().ConfigureAwait(false);
        if (className.Length == 0 || sheet is null || sheet.Students.Count == 0) return;

        var facts = ReportFacts.Build(sheet);

        var result = await _state.Auth.PostAsync("/api/v2/report/generate", new JsonObject
        {
            ["className"] = className,
            ["facts"] = facts,
        }).ConfigureAwait(false);

        var text = result.Body?["text"] is { } node ? QuantSheet.AsString(node) : "";

        // ★ AI 不可用就退回本地版：定时任务更要保证"一定有产出"
        if (!result.Ok || text.Length == 0) text = ReportFacts.Local(sheet);
        if (text.Length == 0) return;

        await _state.Auth.PostAsync("/api/v2/report/save", new JsonObject
        {
            ["className"] = className,
            ["text"] = text,
        }).ConfigureAwait(false);
    }

    /// <summary>取"当前班级"和它的表（与自动导出用的是同一套解析方式）。</summary>
    private async Task<(string ClassName, QuantSheet? Sheet)> ResolveAsync()
    {
        try
        {
            var store = new ClassSheetStore(_state.Auth);

            var prefs = await store.LoadPreferencesAsync().ConfigureAwait(false);
            var className = await store.ResolveClassNameAsync(prefs).ConfigureAwait(false);

            if (className.Length == 0) return ("", null);

            var loaded = await store.LoadSheetAsync(className).ConfigureAwait(false);
            return (className, loaded.Sheet);
        }
        catch
        {
            return ("", null);
        }
    }

    /// <summary>把 20261004-153012.txt 解析成时间；解析不出来返回 null。</summary>
    private static DateTime? ParseStamp(string fileName)
    {
        try
        {
            var core = fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^4]
                : fileName;

            if (core.Length == 15
                && DateTime.TryParseExact(core, "yyyyMMdd-HHmmss",
                       CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            {
                return time;
            }
        }
        catch
        {
            // 落到下面返回 null
        }

        return null;
    }
}
