using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace HensieyeQuant.Views;

/// <summary>
/// 气泡卡片的一整套颜色（浅色 / 深色各一套，一次算好、整页共用）。
///
/// ★★ 为什么**不用主题资源**（既不用 XAML 的 {ThemeResource}，更不用
///   <c>Application.Current.Resources["..."]</c>）：
///   这一页的行是**代码**造出来的一堆 Brush。而 Application.Current.Resources 里的那些键
///   （CardBackgroundFillColorDefaultBrush、TextFillColorPrimaryBrush …）是按
///   **应用 / 系统那一层**的主题解析的，**不是**按本页元素实际生效的主题 ——
///   两者不一致时（用户把软件外观选成浅色、Windows 却是深色，反过来也一样）
///   就会取到对面那一套：浅色界面上配了深色主题的近白色画刷。
///   表现就是"文字和背景重合"、整条消息看起来是空的（用户报的就是这个）。
///   软件里踩过同一个坑的几处（ClassQuantPage 的 TrimInk / MarkSurfaceBrush /
///   ReportAiBubbleFill）一律按**本页实际生效的主题**（ActualTheme）自己算颜色，
///   不依赖任何资源字典 —— 这里沿用同一口径。
/// ★ 一律不透明色（或白字）：半透明会把底下的东西透出来，字和底糊在一起。
///
/// ★ 必须是 public：<see cref="MessageTimelineRow"/> 是 public，而它有一个
///   public 的 Palette 属性 —— 属性类型不能比属性本身更难看见（CS0053）。
/// </summary>
public sealed class BubblePalette
{
    /// <summary>DeepSeek 的品牌蓝：老师端那条气泡用它，与 AI 面板里"老师说的话"同一个色。</summary>
    private static readonly Color BrandBlue = Color.FromArgb(0xFF, 0x4D, 0x6B, 0xFE);

    /// <summary>全透明画刷（品牌蓝那条气泡不描边时用它）。</summary>
    public static readonly Brush None = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    // ---- "我这边"（老师端做的）那条气泡：品牌蓝底 + 白字，深浅主题都一样 ----

    public Brush MeFill { get; init; } = None;
    public Brush MeText { get; init; } = None;
    public Brush MeSubText { get; init; } = None;

    // ---- "对面"（学生端做的）那条气泡：卡片底 + 一圈细描边 + 正文色 ----

    public Brush OtherFill { get; init; } = None;
    public Brush OtherStroke { get; init; } = None;
    public Brush OtherText { get; init; } = None;
    public Brush OtherSubText { get; init; } = None;

    /// <summary>浅色主题那一套。</summary>
    public static BubblePalette Light { get; } = For(dark: false);

    /// <summary>深色主题那一套。</summary>
    public static BubblePalette Dark { get; } = For(dark: true);

    /// <summary>
    /// 按"本页是不是深色"给出一整套颜色。
    /// ★ 色值与 ClassQuantPage 里那几支（TrimInk / ReportAiBubbleFill / MarkSurfaceBrush）
    ///   保持同一个口径，两处看着才像同一个软件。
    /// </summary>
    public static BubblePalette For(bool dark) => new()
    {
        MeFill = Solid(BrandBlue),
        MeText = Solid(Microsoft.UI.Colors.White),
        MeSubText = Solid(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF)),

        OtherFill = Solid(dark
            ? Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B)      // 深色：比页面底略亮一档的深灰
            : Color.FromArgb(0xFF, 0xF2, 0xF3, 0xF5)),    // 浅色：比页面底略灰一档

        OtherStroke = Solid(dark
            ? Color.FromArgb(0xFF, 0x3D, 0x3D, 0x3D)
            : Color.FromArgb(0xFF, 0xDE, 0xDE, 0xDE)),

        OtherText = Solid(dark
            ? Color.FromArgb(0xFF, 0xE8, 0xE8, 0xE8)
            : Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B)),

        OtherSubText = Solid(dark
            ? Color.FromArgb(0xFF, 0xA8, 0xA8, 0xA8)
            : Color.FromArgb(0xFF, 0x5D, 0x5D, 0x5D)),
    };

    private static SolidColorBrush Solid(Color color) => new(color);
}

/// <summary>
/// 合并时间线上的**一行**（老师端做的 / 学生端做的，两边共用这一种行）。
///
/// ★ 为什么要有这么一层：两份数据的模型完全不同（<see cref="MessageItem"/> 是
///   "加减分 + 缘由"，<see cref="ActivityEntry"/> 是"学生操作了表格"），
///   而界面只有一种行 —— 中间转一道，DataTemplate 就只管画这一种，
///   不必在 XAML 里写两套模板再想办法混排。
/// ★ 只放**已经算好的东西**：显示文本（时间 / 哪一端 / 主体 / 详情）、两个 Visibility，
///   以及气泡卡片的外观（贴哪边 / 底色 / 描边 / 圆角 / 字色，见下面的 Bubble*）。
///   DataTemplate 里绑普通属性最稳，不在 XAML 里调函数（见 MessageItem 里那一段说明）。
/// </summary>
public sealed class MessageTimelineRow
{
    /// <summary>排序用（解析失败是 <see cref="DateTime.MinValue"/>，会沉到最底下）。</summary>
    public DateTime At { get; init; }

    /// <summary>显示用的短时间：今天的 "14:30"，更早的 "10-02 14:30"。</summary>
    public string TimeText { get; init; } = "";

    /// <summary>哪一端做的："老师端" / "学生端"；认不出来是空串（整枚标签收起）。</summary>
    public string Side { get; init; } = "";

    /// <summary>主体那一句。</summary>
    public string Title { get; init; } = "";

    /// <summary>详情那一句（可以为空）。</summary>
    public string Detail { get; init; } = "";

    /// <summary>
    /// 这一条是不是"我们这边（老师端）"做的。
    ///
    /// ★★ 2026-10 按用户要求把每条消息做成**独立气泡卡片**之后，它是气泡的"朝向"：
    ///   老师端做的贴右（自己说的话在自己这边）、学生端做的贴左 —— 也就是 Apple
    ///   信息那种一眼分得清"谁说的"的排法。
    /// </summary>
    public bool FromMe { get; init; }

    /// <summary>
    /// 这一行的**身份**（刷新时用来认出"还是同一行"，见 SyncRows）。
    ///
    /// ★ 老师端那半边是消息 id（服务器给的，唯一）；学生端那半边没有 id，
    ///   就用"时间 + 种类 + 学号 + 项 + 内容"拼一个 —— 同一条记录拼出来一定一样。
    /// ★ 真的撞了（同一秒里两条一模一样的操作）由 <c>Collect</c> 补个尾号区分。
    /// ★ 可写：撞钥匙时要在原地改这一行（所以不能是 init）。
    /// </summary>
    public string Key { get; set; } = "";

    public Visibility SideVisibility =>
        Side.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility DetailVisibility =>
        Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    // ============================================================
    //  气泡卡片的外观（2026-10 按用户要求加）
    // ------------------------------------------------------------
    //  ★ 为什么这些"画法"要放在**行模型**里而不是 XAML 里：
    //    DataTemplate 里绑普通属性最稳（见上面那一段说明），而且"老师端 / 学生端"
    //    要变成两组完全不同的颜色与圆角 —— 写成两套模板再想办法混排，比这麻烦得多。
    //
    //  ★★ 颜色由 <see cref="BubblePalette"/> 给出，而那一套颜色是**按本页实际生效的
    //     主题现算的**（见那个类的说明）—— 这里只负责"哪一条用哪一组"。
    //     曾经写成"从 Application.Current.Resources 取主题资源"，那正是
    //     "字和底重合、消息看不见"的根因，别再走回头路。
    //
    //  ★ 圆角 16：一条消息通常只有一两行，16 刚好是"圆角卡片"而不是"胶囊"；
    //    再让**贴着说话人那一侧的下角**收小到 6 —— 这就是 Apple 那种
    //    "气泡有个朝向"的手感（靠右的气泡是右下角小，靠左的是左下角小）。
    // ============================================================

    /// <summary>这一页当前这一套气泡颜色（由 Collect 按实际主题算好，整页共用同一份）。</summary>
    public BubblePalette Palette { get; init; } = BubblePalette.Light;

    /// <summary>气泡贴左还是贴右（老师端做的 = 靠右）。</summary>
    public HorizontalAlignment BubbleAlign =>
        FromMe ? HorizontalAlignment.Right : HorizontalAlignment.Left;

    /// <summary>气泡圆角：贴说话人那一侧的下角收小，看起来"有个朝向"。</summary>
    public CornerRadius BubbleCorner =>
        FromMe ? new CornerRadius(16, 16, 6, 16) : new CornerRadius(16, 16, 16, 6);

    /// <summary>气泡底色。</summary>
    public Brush BubbleFill => FromMe ? Palette.MeFill : Palette.OtherFill;

    /// <summary>气泡描边色（品牌蓝那条不描边，给的是全透明）。</summary>
    public Brush BubbleStroke => FromMe ? BubblePalette.None : Palette.OtherStroke;

    /// <summary>气泡描边粗细（品牌蓝那条不描边）。</summary>
    public Thickness BubbleStrokeThickness => FromMe ? new Thickness(0) : new Thickness(1);

    /// <summary>气泡里正文的颜色。</summary>
    public Brush BubbleTextFill => FromMe ? Palette.MeText : Palette.OtherText;

    /// <summary>气泡里详情那一行的颜色。</summary>
    public Brush BubbleDetailFill => FromMe ? Palette.MeSubText : Palette.OtherSubText;

    /// <summary>
    /// 内容是不是一点没变。
    /// ★ 没变就**不换对象**（见 SyncRows）：不换，ListView 就一个通知都不发，
    ///   连重画都不发生 —— 这是"刷新时列表不跳"的关键。
    /// ★ 气泡颜色也算"内容"：用户改软件外观之后，光靠文字没变是不该把旧颜色的行
    ///   留在屏幕上的（Light / Dark 是同一份单例，比引用即可）。
    /// </summary>
    public bool SameAs(MessageTimelineRow other)
        => At == other.At
           && ReferenceEquals(Palette, other.Palette)
           && string.Equals(TimeText, other.TimeText, StringComparison.Ordinal)
           && string.Equals(Side, other.Side, StringComparison.Ordinal)
           && string.Equals(Title, other.Title, StringComparison.Ordinal)
           && string.Equals(Detail, other.Detail, StringComparison.Ordinal);
}

/// <summary>
/// 「消息」详细页（整页界面，见 MessageDetailPage.xaml）。
///
/// ★★ 2026-10 按用户要求：老师端表格上方那条「学生端动态」长条（ClassQuantPage.ActivityBar）
///   点一下就进这里 —— 长条只显示最新一条，完整时间线在这一页。
///
/// ★★ 数据是**两个方向合成的**（按时间倒序、最新的在最上面）：
///     ① 老师端的操作 =「缘由记录」那批 → <see cref="MessageCenter.Items"/>
///        （与学生端首页那个消息中心、以及表格里的「缘由记录」页**同一份数据源**，
///          所以两端看到的永远是同一批消息，不存在"各显示一半"）；
///     ② 学生端的操作 = 学生在表格上做了什么 → <see cref="ActivityWatch.Recent"/>
///        （轮询时顺手攒的，见那个属性的说明）。
///
/// ★ 为什么进这一页时自己拉一次消息中心：老师端平时**不**轮询它
///   （轮询在 MainWindow.StartMessageWatch 里，只对学生端启动），
///   所以不主动拉的话，老师端这边的 Items 可能是空的 —— 那样"老师端那半边"就白摆了。
///   拉它只多一个请求，而且顺手把列表激活了（学生端那份是同一个集合，两边一起变）。
///
/// ★ 实时：集合一变就重排（订阅两个来源），另外每 10 秒自己也拉一次 ——
///   老师端不轮询消息，不主动拉的话这一页开着也不会冒出老师刚做的事。
///   定时器只在页面显示期间跑（Loaded 开、Unloaded 停），离开这一页立刻停。
/// </summary>
public sealed partial class MessageDetailPage : Page, IReloadable
{
    /// <summary>自动刷新间隔（与学生端消息中心的节奏一致）。</summary>
    private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromSeconds(10);

    private readonly AppState _state = AppState.Current;

    /// <summary>界面直接绑这个集合（重排就是把它整个重填一遍）。</summary>
    private readonly ObservableCollection<MessageTimelineRow> _rows = new();

    private DispatcherQueueTimer? _timer;

    /// <summary>正在重填列表 —— 用来掐掉"自己改集合触发自己"的递归（见 Rebuild）。</summary>
    private bool _building;

    public MessageDetailPage()
    {
        InitializeComponent();

        Timeline.ItemsSource = _rows;

        // ★ 手指按住列表拖就能滚（教室里的一体机没有鼠标）。
        //   条目本身没有任何点击行为（SelectionMode=None），所以不存在滑动误触。
        Services.DragScroll.AttachToList(Timeline);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>XAML 里 {x:Bind L('key')} 的入口（与其它页面同一套）。</summary>
    public string L(string key) => Loc.T(key);

    // ============================================================
    //  生命周期
    // ============================================================

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            // ★ 两个来源都盯着：任何一个变了（老师刚加减分 / 学生刚操作表格）就地重排
            _state.Messages.Items.CollectionChanged -= OnSourceChanged;
            _state.Messages.Items.CollectionChanged += OnSourceChanged;
            _state.ActivityWatch.Refreshed -= OnActivityRefreshed;
            _state.ActivityWatch.Refreshed += OnActivityRefreshed;

            await RefreshAsync();     // 先立刻拉一次，别让用户等 10 秒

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
            StartupLog.WriteException("消息详细页：加载失败（不影响别的功能）", ex);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // ★ 全都要摘：AppState 是单例，页面被丢掉之后这些订阅还挂着，
        //   等于攥着一个废页面（而且它会继续重排这份列表）。
        try { _timer?.Stop(); } catch { }
        try { _state.Messages.Items.CollectionChanged -= OnSourceChanged; } catch { }
        try { _state.ActivityWatch.Refreshed -= OnActivityRefreshed; } catch { }
    }

    private async void OnTick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            await RefreshAsync();
        }
        catch
        {
            // 这一拍没刷成不影响已经显示的内容，下一拍再来
        }
    }

    private void OnSourceChanged(object? sender, EventArgs e) => Rebuild();

    private void OnActivityRefreshed(object? sender, ActivityEntry entry) => Rebuild();

    // ★ 本页没有需要"退出前落盘"的内容：IReloadable 的 FlushPendingAsync
    //   接口里已经给了默认实现（返回一个已完成的任务），所以这里不用再写一遍。

    // ============================================================
    //  取数 / 重排
    // ============================================================

    private async Task RefreshAsync()
    {
        try
        {
            // 老师端平时不轮询消息中心（见类注释），所以这里主动拉一次
            await _state.Messages.RefreshAsync();
        }
        catch
        {
            // 拉不到就用手里现有的那份（学生端操作那边照旧能显示）
        }

        Rebuild();
    }

    /// <summary>
    /// 把两个来源合成一份行列表（按时间倒序），再**增量**贴到界面那份集合上。
    ///
    /// ★★ 为什么不是"清空重填"（2026-10 修用户报的"滑下去一刷新又跳回上面"）：
    ///   绑定的集合一旦被 Clear，ListView 就会把"当前滚动位置"当成失效，
    ///   等你重新填完，它已经站在顶部了 —— 用户正看的那几条就此消失。
    ///   现在改成 SyncRows：**只动该动的行**，一条不多余的通知都不发。
    /// ★ <c>_building</c> 是必须的：改集合会触发 CollectionChanged，
    ///   而 CollectionChanged 又调回这里 —— 不掐就自己转自己。
    /// </summary>
    private void Rebuild()
    {
        if (_building) return;
        _building = true;

        try
        {
            SyncRows(Collect());
            EmptyHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch
        {
            // 重排失败就保持上一次的样子，不影响别的功能
        }
        finally
        {
            _building = false;
        }
    }

    /// <summary>
    /// 把两个来源拼成"应该显示的那份列表"（时间倒序，最新的在最上面）。
    /// ★ 只生成、不碰界面 —— 谁该删谁该插由 <see cref="SyncRows"/> 决定。
    /// </summary>
    private List<MessageTimelineRow> Collect()
    {
        var rows = new List<MessageTimelineRow>();

        // ★★ 气泡卡片那一整套颜色：按**本页实际生效的主题**现算一次，整批行共用。
        //   为什么不能用主题资源：见 BubblePalette 的说明（那正是"字和底重合"的根因）。
        var palette = ActualTheme == ElementTheme.Dark ? BubblePalette.Dark : BubblePalette.Light;

        foreach (var message in _state.Messages.Items) rows.Add(FromMessage(message, palette));
        foreach (var activity in _state.ActivityWatch.Recent) rows.Add(FromActivity(activity, palette));

        // 最新的在最上面（同一时刻的两条谁先谁后无所谓）
        rows.Sort((x, y) => y.At.CompareTo(x.At));

        // 身份撞车（同一秒里两条一模一样的操作）→ 补个尾号，别把两条并成一条
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!seen.TryGetValue(row.Key, out var count))
            {
                seen[row.Key] = 1;
                continue;
            }

            seen[row.Key] = count + 1;
            row.Key = row.Key + "#" + (count + 1);
        }

        return rows;
    }

    /// <summary>
    /// 把界面那份集合**就地**改成 <paramref name="want"/> 的样子（增量的核心）。
    ///
    /// ★ 三种动作，都是最小化的：
    ///     · 位置对得上、内容也没变 → **什么都不做**（一个通知都不发）；
    ///     · 位置对得上、内容变了（比如消息对象被服务器的新数据换了一茬）→
    ///       把那一行**替换**掉（ListView 只重画这一行，滚动位置不动）；
    ///     · 新的 / 顺序变了的 → 摘出来插到该在的位置（只在顶部插的时候会在视觉上
    ///       把内容往下推，所以下面还要把视野拉回来，见 RestoreAnchor）。
    /// ★ 全量重排只在"顺序真的变了"时发生，而实际上新消息一律在顶部 —— 所以
    ///   平时刷新（没有新消息）连一次集合改动都没有。
    /// </summary>
    private void SyncRows(List<MessageTimelineRow> want)
    {
        // ① 锚点：刷新前屏幕最上面那一条（没滚动过 / 拿不到就是 null）
        var anchor = CaptureAnchor();
        var anchorAt = anchor is null ? -1 : IndexOfKey(anchor.Key);

        // ② 删掉"已经不该有了"的行（从后往前删，索引不会乱）
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in want) keep.Add(row.Key);

        for (var i = _rows.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(_rows[i].Key)) _rows.RemoveAt(i);
        }

        // ③ 按目标顺序走一遍：该更新的更新、该插的插
        for (var i = 0; i < want.Count; i++)
        {
            var target = want[i];
            var at = IndexOfKey(target.Key);

            if (at == i)
            {
                if (!_rows[i].SameAs(target)) _rows[i] = target;   // 内容变了：就地换，不重排
                continue;
            }

            if (at >= 0) _rows.RemoveAt(at);                       // 顺序变了：先摘出来
            _rows.Insert(i, target);                               // 再插到该在的位置
        }

        // ④ 有东西插到了锚点**上面** → 内容被整体往下推了，把视野拉回锚点
        RestoreAnchor(anchor, anchorAt);
    }

    /// <summary>行在界面集合里的位置（找不到返回 -1）。行数就几十条，线性扫足够。</summary>
    private int IndexOfKey(string key)
    {
        for (var i = 0; i < _rows.Count; i++)
        {
            if (string.Equals(_rows[i].Key, key, StringComparison.Ordinal)) return i;
        }

        return -1;
    }

    /// <summary>
    /// 记下"屏幕上第一条"是谁 —— 刷新完就用它把视野钉回去。
    ///
    /// ★ 只有**已经滚动过**才需要锚（<c>FirstVisibleIndex &gt; 0</c>）：
    ///   停在顶部时新消息插进来本来就该露在最上面，硬拉反而多此一举。
    /// ★ 拿不到面板（还没布局 / 不是 ItemsStackPanel）就返回 null，
    ///   那种情况下最多是"回到原来那种会跳一点"的表现，不会出错。
    /// </summary>
    private MessageTimelineRow? CaptureAnchor()
    {
        try
        {
            if (Timeline.ItemsPanelRoot is not ItemsStackPanel panel) return null;

            var index = panel.FirstVisibleIndex;
            if (index <= 0 || index >= _rows.Count) return null;

            return _rows[index];
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 把视野拉回锚点那一行（<c>Leading</c> = 贴到列表顶部，也就是它刷新前所在的位置）。
    /// ★ <paramref name="beforeAt"/> 是它刷新前的位置：只有它**往下挪了**
    ///   （说明上面插进了新条目）才拉 —— 否则会无端把正在看的人拽一下。
    /// </summary>
    private void RestoreAnchor(MessageTimelineRow? anchor, int beforeAt)
    {
        if (anchor is null || beforeAt < 0) return;

        try
        {
            var nowAt = IndexOfKey(anchor.Key);
            if (nowAt <= beforeAt) return;      // 没被顶下去 / 已经不在了 → 别动

            Timeline.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
        }
        catch
        {
            // 拉不回来就是位置差一点，不影响内容
        }
    }

    /// <summary>
    /// 「缘由记录」那一条 → 时间线的一行。
    /// ★ 主体 = 学生 + 加减分合计（与消息中心那份列表同一套写法），详情 = 缘由。
    /// </summary>
    private static MessageTimelineRow FromMessage(MessageItem message, BubblePalette palette) => new()
    {
        // ★ 身份用消息 id：服务器给的，唯一（MessageCenter 只收下 Id > 0 的）
        Key = "m" + message.Id.ToString(CultureInfo.InvariantCulture),
        Palette = palette,                              // 气泡颜色（由 Collect 按实际主题算好）
        At = ParseTime(message.TimeText),
        TimeText = message.ShortTime,
        Side = message.ActorSide,                       // 老师端 / 学生端（认不出为空串）
        FromMe = message.FromTeacher,                   // head = 老师端 → 气泡靠右（见 BubbleAlign）
        Title = message.Student + "　" + message.DeltaSummary,
        Detail = message.Line,                          // 没写缘由时是"（未写缘由）"
    };

    /// <summary>
    /// 学生端在表格上的一次操作 → 时间线的一行。
    /// ★ 主体 = <see cref="ActivityEntry.Describe"/>（"张三 日常 +1（10 → 11）"）——
    ///   它本来就是"谁 + 做了什么"一整句，不再拆。
    /// ★ 详情 = 哪台机器上做的（学生端那台，见 <see cref="ActivityEntry.Actor"/>）。
    ///   ★ 这一句是**中文写死**的，不走词条表：与 ActivityEntry.Action() 同一个取舍 ——
    ///     这条链路的内容本身就是中文数据（学生名、列名），只服务老师端。
    /// </summary>
    private static MessageTimelineRow FromActivity(ActivityEntry activity, BubblePalette palette)
    {
        var stamp = activity.At.Length > 0 ? activity.At : activity.ServerAt;

        return new MessageTimelineRow
        {
            Palette = palette,                          // 气泡颜色（由 Collect 按实际主题算好）
            // ★ 学生端这边没有 id，就用"时间 + 种类 + 学号 + 项 + 增减 + 内容"拼一个身份：
            //   同一条记录每次拼出来都一样（刷新时才认得出"还是这一行"）。
            //   真的两模一样的两条由 Collect 补尾号区分。
            Key = "a|" + stamp + "|" + activity.Kind + "|" + activity.StudentNo + "|"
                  + activity.ItemKey + "|"
                  + activity.Delta.ToString("0.##", CultureInfo.InvariantCulture) + "|"
                  + activity.Text,
            At = ParseTime(stamp),
            TimeText = ShortenTime(stamp),
            Side = Loc.T("side.student"),               // 这条链路上全是学生端的操作
            // ★ 学生端的操作 = "别人说的" → 气泡靠左；老师自己做的才靠右（见 FromMessage）
            FromMe = false,
            Title = activity.Describe(),
            Detail = activity.Actor.Length > 0 ? "来自 " + activity.Actor : "",
        };
    }

    /// <summary>"2026-10-05 14:03:21" → DateTime；认不出来给 MinValue（排到最后、时间照原样显示）。</summary>
    private static DateTime ParseTime(string text)
    {
        if (DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                                   DateTimeStyles.None, out var exact))
        {
            return exact;
        }

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var loose)
            ? loose
            : DateTime.MinValue;
    }

    /// <summary>"2026-10-05 14:03:21" → 今天的 "14:03"、更早的 "10-05 14:03"；认不出来原样返回。</summary>
    private static string ShortenTime(string text)
    {
        if (!DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                                    DateTimeStyles.None, out var value))
        {
            return text;
        }

        return value.Date == DateTime.Today
            ? value.ToString("HH:mm", CultureInfo.InvariantCulture)
            : value.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    // ============================================================
    //  按钮
    // ============================================================

    /// <summary>返回：回表格（这一页是从表格上方那条长条进来的）。</summary>
    private void Back_Click(object sender, RoutedEventArgs e) => App.Main?.ShowSheets();

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
}
