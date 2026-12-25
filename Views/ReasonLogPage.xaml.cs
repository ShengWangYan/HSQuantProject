using System;
using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HensieyeQuant.Views;

/// <summary>
/// 缘由记录页（整页界面，不是弹窗）。
///
/// 一条记录 = 一次"加减分 + 缘由"：
///     时间 / 班级 / 学生 / 加减分 / 缘由 / 操作者（老师端还是学生端）/ 记录文件
///
/// ★ 界面全部交给 XAML 里的原生控件与系统主题资源（ListView + DataTemplate），
///   这里只做三件事：取数、填集合、切换空状态 —— 不再逐个拼单元格、不再写颜色。
///
/// ★ 数据来自服务器（/api/v2/reason/list）。服务端同时还把它写成了
///     Data/excuse/&lt;昵称&gt;/&lt;年月日-时分秒&gt;_&lt;姓名&gt;_&lt;学号&gt;.txt
///   最后一列"记录文件"就是那个文件名，方便在文件管理器里对着找。
/// </summary>
public sealed partial class ReasonLogPage : Page, IReloadable
{
    /// <summary>一次取多少条；"加载更早的"再取这么多。</summary>
    private const int PageSize = 200;

    private readonly AppState _state = AppState.Current;

    /// <summary>最新的一定在最前面（服务端已按时间倒序返回）。</summary>
    private readonly ObservableCollection<MessageItem> _records = new();

    private bool _busy;
    private bool _reachedEnd;

    public ReasonLogPage()
    {
        InitializeComponent();

        // 原生 ListView 直接绑到集合：新增/清空都不用自己动界面
        LogList.ItemsSource = _records;

        // ★ 手指按住列表拖就能滚（不用去够右侧那条细滚动条）。
        //   列表项本身没有任何点击行为（SelectionMode=None / IsItemClickEnabled=False），
        //   所以这里不存在"滑动误触"的问题，纯粹是让滚动跟手。详见 Services/DragScroll.cs。
        Services.DragScroll.AttachToList(LogList);

        // ★ 实时刷新：有人加减分，这里就跟着冒出新记录（学生端与老师端都要）。
        //   定时器只在页面显示期间跑（Loaded 开、Unloaded 停）——
        //   悬浮窗一收起，这一页就被卸下树，定时器跟着停，不会在后台空转。
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    // ============================================================
    //  实时刷新（学生端 / 老师端都要）
    // ------------------------------------------------------------
    //  用户的要求：这一页要"实时"—— 只要有人加减分，新记录自己就出现在最上面。
    //
    //  ★ 关键取舍：**不能重载整页**。
    //    这一页是分页的（顶部有「加载更早的」，每按一次多 200 条），
    //    重载会把已经翻出来的那几页全丢掉、滚动位置也被拽回顶部 ——
    //    正在看记录的人最烦这个。所以每 3 秒只问"最新的一小批"，
    //    发现比现在最新的那条还新，就**插到列表最前面**，其余原样不动。
    //  ★ 认新旧靠 Id（服务器给的自增号），不靠时间字符串：同一秒里两条也不会认错。
    //  ★ 请求量很小：一次只取 30 条（服务端一条 SELECT），比"每 3 秒拉 200 条"省得多；
    //    真正的大请求只在用户自己点「加载更早的」时才发生。
    // ============================================================

    /// <summary>自动刷新间隔（与「每日整理」同一个节奏）。</summary>
    private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromSeconds(3);

    /// <summary>实时刷新时每次问多少条：只用来发现"有没有新的"，不是拿来重画整页。</summary>
    private const int LiveCheckCount = 30;

    private DispatcherQueueTimer? _timer;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadAsync(reset: true);      // 先立刻读一次，别让用户等 3 秒

            _timer ??= DispatcherQueue.CreateTimer();
            _timer.Interval = AutoRefreshInterval;
            _timer.IsRepeating = true;

            // 重进本页时 Loaded 会再触发一次：先摘再挂，免得一次 tick 跑两遍
            _timer.Tick -= OnTick;
            _timer.Tick += OnTick;
            _timer.Start();
        }
        catch (Exception ex)
        {
            // 自动刷新起不来只是少了"自动冒新记录"，手动「刷新」按钮照旧可用
            StartupLog.WriteException("缘由记录自动刷新启动失败（不影响使用）", ex);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // ★ 一定要停：页面被卸下树后定时器还在跑，就是白白每 3 秒发一次请求
        try { _timer?.Stop(); } catch { }
    }

    private async void OnTick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            await PollNewAsync();
        }
        catch
        {
            // 实时刷新出问题绝不能影响正在看的记录：这一拍算了，下一拍再来
        }
    }

    /// <summary>
    /// 问一次"有没有新记录"，有就插到最前面。
    /// 返回真表示确实插了新的（调用方目前不用，留着方便以后加提示音之类）。
    /// </summary>
    private async Task<bool> PollNewAsync()
    {
        if (_busy) return false;        // 首次读取 / 加载更早 正在进行：这一拍跳过，别抢

        var newest = _records.Count > 0 ? _records[0].Id : 0;

        // beforeId=0 + 少量条数 = "给我最新的这几条"
        var result = await _state.Auth.ListReasonsAsync("", LiveCheckCount, 0);
        if (!result.Ok) return false;   // 网络抖动：界面保持原样，下一拍再试

        var list = JsonHelp.GetArray(result.Body, "records");
        if (list is null) return false;

        // 服务端给的是"最新在最前"，所以先收集比自己新的那些（此时是 新→老）
        var fresh = new List<MessageItem>();
        foreach (var node in list)
        {
            if (node is not JsonObject item) continue;

            var entry = MessageItem.FromJson(item);
            if (entry.Id > newest) fresh.Add(entry);
        }

        var total = JsonHelp.GetLong(result.Body, "total");

        if (fresh.Count == 0)
        {
            // 没有新记录，但"共 N 条"这个数字可能被别的端改过（比如删了记录），顺手对齐
            UpdateSubtitle(total);
            return false;
        }

        // ★ 翻过来（老→新）再从 0 号位往下插，插完正好是"最新在最上面"
        fresh.Reverse();
        for (var i = 0; i < fresh.Count; i++) _records.Insert(i, fresh[i]);

        UpdateSubtitle(total);
        UpdateEmptyState();
        return true;
    }

    /// <summary>这一页没有需要"退出前落盘"的内容。</summary>
    public Task FlushPendingAsync() => Task.CompletedTask;

    // ============================================================
    //  读取
    // ============================================================
    private async Task LoadAsync(bool reset)
    {
        if (_busy) return;
        _busy = true;

        OlderButton.IsEnabled = false;

        // ★ 原生转圈：显隐管布局、IsActive 管"要不要真的转"（见 ReasonLogPage.xaml 的说明）
        BusyIcon.Visibility = Visibility.Visible;
        BusyIcon.IsActive = true;

        try
        {
            // 这个账号只维护一张表，所以不按班级筛 —— 记录本来就都属于它
            var beforeId = reset || _records.Count == 0 ? 0 : _records[^1].Id;

            var result = await _state.Auth.ListReasonsAsync("", PageSize, beforeId);
            if (!result.Ok)
            {
                Show(result.Offline ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                     result.Message.Length > 0 ? result.Message : "读取缘由记录失败。");
                return;
            }

            if (reset) _records.Clear();

            var list = JsonHelp.GetArray(result.Body, "records");
            if (list is not null)
            {
                foreach (var node in list)
                {
                    if (node is JsonObject item) _records.Add(MessageItem.FromJson(item));
                }
            }

            _reachedEnd = list is null || list.Count < PageSize;
            OlderButton.IsEnabled = !_reachedEnd && _records.Count > 0;

            UpdateSubtitle(JsonHelp.GetLong(result.Body, "total"));

            UpdateEmptyState();
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "读取出错：" + ex.Message);
        }
        finally
        {
            _busy = false;

            // ★ 藏起来时把动画也停掉（见上面那两行）
            BusyIcon.Visibility = Visibility.Collapsed;
            BusyIcon.IsActive = false;
        }
    }

    private void UpdateEmptyState()
    {
        EmptyHint.Visibility = _records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 标题右边那行统计："共 N 条（已显示最新 M 条）"。
    /// ★ 抽出来是为了实时刷新时也能顺手对齐这个数字（见 PollNewAsync）。
    /// </summary>
    private void UpdateSubtitle(long total)
    {
        try
        {
            SubtitleText.Text = "共 " + total + " 条"
                + (_records.Count < total ? "（已显示最新 " + _records.Count + " 条）" : "");
        }
        catch
        {
            // 文案出问题不影响记录本身
        }
    }

    private void Show(InfoBarSeverity severity, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Notice.Severity = severity;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    // ============================================================
    //  按钮
    // ============================================================
    /// <summary>
    /// 放进「高定操作」右侧那个浮动窗口里用时调用（见 ClassQuantPage.BuildReasonPanel）。
    ///
    /// ★ 左上角那个按钮要换一层意思：整页里的"返回表格"在浮动窗口里没有意义 ——
    ///   窗口本来就浮在表格上方。所以改成"详细"，点它进这个功能的整页界面。
    /// </summary>
    public void UseAsPanel()
    {
        _asPanel = true;

        try
        {
            BackIcon.Symbol = Symbol.Forward;
            BackText.Text = Loc.T("sheet.detail");
        }
        catch
        {
            // 换不了就保持原样，不影响使用
        }
    }

    /// <summary>本页是不是装在浮动窗口里（决定左上角按钮是"返回表格"还是"详细"）。</summary>
    private bool _asPanel;

    /// <summary>装进学生端首页内嵌区时的"返回"动作（见 StudentHubPage.ShowPage）。</summary>
    private Action? _embeddedBack;

    /// <summary>
    /// 装进学生端首页的内嵌区（HostFrame）时调用。
    ///
    /// ★ 为什么需要它：本页原来有两种用法 —— 班主任端整页（返回 = App.Main.ShowSheets()）、
    ///   高定操作右侧浮动窗口（按钮变"详细"）。学生端是第三种：整页塞在**学生端自己的
    ///   壳**里，若还走 ShowSheets 会把整个学生端换成老师端表格页（底栏一起没了）。
    ///   这里把返回换成调用方给的"回到学生端原来那一屏"。
    /// </summary>
    public void UseAsEmbedded(Action onBack)
    {
        _embeddedBack = onBack;

        try
        {
            // ★ 2026-12-04 按用户要求：学生端这两个界面（缘由记录 / 每日整理）
            //   都从底栏进出，左上角那个「返回」按钮不再需要 —— 直接收起，
            //   列宽是 Auto，收起后标题自然左移，不留空档。
            BackButton.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // 藏不掉也不影响使用
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        // 学生端内嵌区：回到进来之前的那一屏
        if (_embeddedBack is not null)
        {
            _embeddedBack();
            return;
        }

        // 浮动窗口模式：这个按钮是"详细"，点它进整页
        if (_asPanel)
        {
            App.Main?.ShowReasonLog();
            return;
        }

        App.Main?.ShowSheets();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync(reset: true);

    private async void Older_Click(object sender, RoutedEventArgs e) => await LoadAsync(reset: false);
}
