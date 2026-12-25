using System;
using System.Text;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace HensieyeQuant.Views;

/// <summary>
/// 每日整理详情页（整页界面）。
///
/// ★ 两列：左边是总分为正的学生，右边是总分为负的学生；
///   每个名字后面带 当前总分（今日 +N / -N）。
/// ★ 数据来自服务器（/api/v2/daily/summary），老师端与学生端看到的是同一份；
///   服务器每次生成还会把它存成 Data/userdaily/&lt;昵称&gt;/&lt;日期&gt;.txt。
/// </summary>
public sealed partial class DailyViewPage : Page, IReloadable
{
    private static readonly SolidColorBrush SuccessBrush = new(Color.FromArgb(0xFF, 0x10, 0x7C, 0x41));
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C));

    private readonly AppState _state = AppState.Current;

    public DailyViewPage()
    {
        InitializeComponent();

        // ★ 手指按住名单拖就能滚（不用去够右侧那条细滚动条）。详见 Services/DragScroll.cs。
        Services.DragScroll.Attach(BodyScroll);

        // ★ 实时刷新：打开这一页就每 3 秒问一次服务器，**内容真变了才重画**。
        //   定时器只在页面显示期间跑（Loaded 开、Unloaded 停）——
        //   窗口里那个"悬浮窗"一收起，这一页就被卸下树，定时器也就跟着停，不会空转。
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    // ============================================================
    //  实时刷新（学生端 / 教室端都要）
    // ------------------------------------------------------------
    //  用户的要求：这一页要"实时"—— 只要有人加减分，这里就跟着变，不用手点刷新。
    //
    //  ★ 做法：定时问服务器（3 秒一次，与老师端"学生在干什么"那个轮询同一个节奏），
    //    但**只有内容真的变了才重画**。理由很实在：
    //    每 3 秒把两列名单重建一遍，正在看的人眼前会跳一下，
    //    滚动位置也会被拽回顶部 —— 没变化时重画纯属白干。
    //  ★ 为什么不自建推送：加减分要经过"本机 → 服务器 → 服务器重写 Excel"这条链路，
    //    真正的变化点只有服务器知道；短间隔轮询是这个工程既有的、最稳的做法
    //    （老师端的活动提醒、学生端的消息都是这么做的）。
    // ============================================================

    /// <summary>自动刷新间隔。</summary>
    private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromSeconds(3);

    private DispatcherQueueTimer? _timer;

    /// <summary>上一次画出来的内容指纹：一模一样就不重画（见 Signature）。</summary>
    private string _signature = "";

    /// <summary>上一次提示过的错误：同样的错误每 3 秒弹一次就成了骚扰，只说一次。</summary>
    private string _lastError = "";

    /// <summary>正在读（慢网络下一步没回来时，下一次 tick 不叠着发）。</summary>
    private bool _refreshing;

    /// <summary>当前班级名：第一次问出来后就记住，省掉每 3 秒一次的偏好请求。</summary>
    private string _className = "";

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadAsync();      // 先立刻读一次，别让用户等 3 秒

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
            // 自动刷新起不来只是少了"自动更新"，手动「刷新」按钮照旧可用
            StartupLog.WriteException("每日整理自动刷新启动失败（不影响使用）", ex);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // ★ 一定要停：页面被卸下树后定时器还跑着，就是白白每 3 秒发一次请求
        try { _timer?.Stop(); } catch { }
    }

    private async void OnTick(DispatcherQueueTimer sender, object args)
    {
        if (_refreshing) return;    // 上一趟还没回来（网络慢）：跳过这一拍
        await LoadAsync();
    }

    public Task FlushPendingAsync() => Task.CompletedTask;

    private async Task LoadAsync()
    {
        if (_refreshing) return;        // 慢网络下不叠着发（定时器那一拍的调用已经挡过，这里再兜一层）
        _refreshing = true;

        try
        {
            // 班级名第一次问出来就记住：否则每 3 秒要多发一次"读偏好"的请求
            if (string.IsNullOrEmpty(_className)) _className = await ResolveClassNameAsync();

            var store = new DailyStore(_state.Auth);
            var summary = await store.LoadAsync(_className);

            // 读到了：把之前那条错误提示收掉（网络恢复了它不该还挂在那儿）
            _lastError = "";
            if (Notice.IsOpen && Notice.Severity == InfoBarSeverity.Error) Notice.IsOpen = false;

            // 副标题只留日期，不再提示"已存档到服务器"
            // ★ 习惯回路（Astra）：日期后附上连续打卡天数，老师每天都能看到自己的连胜
            var dateText = summary.Date.Length > 0 ? summary.Date : "—";
            var streakText = Streak.Current >= 1 ? " · " + Loc.T("daily.streak", Streak.Current) : "";
            SubtitleText.Text = "日期 " + dateText + streakText;

            // ★ 只有内容真的变了才重画（没变还重建列表，正在看的人眼前会跳一下）
            var signature = Signature(summary);
            if (signature != _signature)
            {
                _signature = signature;

                var keepScroll = BodyScroll.VerticalOffset;     // 变了也尽量停在原处
                Render(summary.Positive, summary.Negative);
                try { BodyScroll.ChangeView(null, keepScroll, null, true); } catch { }
            }

            UpdateEmptyNotice(summary.HasActivity);
        }
        catch (Exception ex)
        {
            // 同样的错误只说一次：不然断网时每 3 秒弹一条一模一样的话
            var message = "读取出错：" + ex.Message;
            if (message != _lastError)
            {
                _lastError = message;
                Show(InfoBarSeverity.Error, message);
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>
    /// 内容的"指纹"：日期 + 有没有加减分 + 两列名单（学号 / 姓名 / 总分 / 今日增减）。
    /// ★ 用它判断要不要重画。服务器上没变化时，这个串每 3 秒算出来的结果都一样，
    ///   于是列表一动不动 —— 这正是"实时更新"该有的样子。
    /// </summary>
    private static string Signature(DailySummary summary)
    {
        var text = new StringBuilder();
        text.Append(summary.Date).Append('|').Append(summary.HasActivity ? '1' : '0').Append('|');

        foreach (var s in summary.Positive) AppendItem(text, s);
        text.Append("||");
        foreach (var s in summary.Negative) AppendItem(text, s);

        return text.ToString();

        static void AppendItem(StringBuilder text, DailyStudent s)
            => text.Append(s.No).Append('\u0001')
                   .Append(s.Name).Append('\u0001')
                   .Append(s.TotalText).Append('\u0001')
                   .Append(s.DayDeltaText).Append('\u0002');
    }

    /// <summary>
    /// 今天还没有记录时给一句说明；一旦有记录了，就把那句说明收掉
    /// （实时刷新下它会自己出现、自己消失，不用用户去关）。
    /// ★ 只动"提示性质"那条，错误条不碰：错误得让用户看见。
    /// </summary>
    private void UpdateEmptyNotice(bool hasActivity)
    {
        if (hasActivity)
        {
            if (Notice.IsOpen && Notice.Severity == InfoBarSeverity.Informational) Notice.IsOpen = false;
            return;
        }

        if (!Notice.IsOpen || Notice.Severity != InfoBarSeverity.Informational)
        {
            Show(InfoBarSeverity.Informational, "今天还没有加减分记录。");
        }
    }

    private async Task<string> ResolveClassNameAsync()
    {
        // 与表格页共用同一套"当前班级"判定：偏好里的 current_class，否则取第一张表
        var store = new ClassSheetStore(_state.Auth);
        var prefs = await store.LoadPreferencesAsync();
        return await store.ResolveClassNameAsync(prefs);
    }

    private void Render(System.Collections.Generic.IReadOnlyList<DailyStudent> positive,
                        System.Collections.Generic.IReadOnlyList<DailyStudent> negative)
    {
        PositiveHost.Children.Clear();
        NegativeHost.Children.Clear();

        // ★ 正向激励（Astra）：正分列叫「进步之星」、前 3 名带 ★ 高亮；
        //   负分列叫「需要关注」，弱化"扣分/排名"的观感。
        if (positive.Count == 0)
            PositiveHost.Children.Add(MakeEmpty("还没有同学加分"));
        else
            for (var i = 0; i < positive.Count; i++)
                PositiveHost.Children.Add(MakeRow(positive[i], positive: true, star: i < 3));

        if (negative.Count == 0)
            NegativeHost.Children.Add(MakeEmpty("没有同学需要关注"));
        else
            foreach (var s in negative) NegativeHost.Children.Add(MakeRow(s, positive: false, star: false));
    }

    private static TextBlock MakeEmpty(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Opacity = 0.6,
        Margin = new Thickness(0, 2, 0, 2),
    };

    private static FrameworkElement MakeRow(DailyStudent s, bool positive, bool star)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var name = new TextBlock
        {
            Text = (star ? "★ " : "") + (s.No.Length > 0 ? s.No + " " : "") + s.Name,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
        Grid.SetColumn(name, 0);

        var total = new TextBlock
        {
            Text = s.TotalText,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = positive ? SuccessBrush : ErrorBrush,
        };
        Grid.SetColumn(total, 1);

        var day = new TextBlock
        {
            Text = s.DayDeltaText,
            FontSize = 11,
            Opacity = 0.75,
            Margin = new Thickness(0, 1, 0, 0),
        };

        var left = new StackPanel { Spacing = 1 };
        left.Children.Add(name);
        left.Children.Add(day);

        Grid.SetColumn(left, 0);
        grid.Children.Add(left);
        grid.Children.Add(total);
        return grid;
    }

    private void Show(InfoBarSeverity severity, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Notice.Severity = severity;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    /// <summary>
    /// 放进「高定操作」右侧那个浮动窗口里用时调用（见 ClassQuantPage.BuildDailyPanel）。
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
    /// ★ 本页原来整页用法的返回是 App.Main.ShowSheets()（班主任端表格页）——
    ///   在学生端会把整个壳换掉，所以这里换成"回到学生端原来那一屏"。
    /// </summary>
    public void UseAsEmbedded(Action onBack)
    {
        _embeddedBack = onBack;

        try
        {
            // ★ 2026-12-04 按用户要求：学生端这两个界面（缘由记录 / 每日整理）
            //   都从底栏进出，左上角那个「返回」按钮不再需要 —— 直接收起。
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
            App.Main?.ShowDaily();
            return;
        }

        App.Main?.ShowSheets();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();
}
