using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Storage.Pickers;
using Windows.UI;

namespace HensieyeQuant.Views;

/// <summary>
/// 量化表页面 —— 整个软件的核心，也是唯一的功能：一张可以随便改的表。
///
/// 能做的事：增删学生、增删改自定义列、拖动表头调整列顺序、单元格行内编辑、
///           导入名单（Excel / 文本）、导出 Excel、清空。
///
/// ★ 账号在服务器上（登录后才能用），表格数据目前仍保存在本机；
///   没有"选班 / 占用 / 班级锁 / 缘由 / 表扬"这些早期在线协作的机制。
/// </summary>
public sealed partial class ClassQuantPage : Page, IReloadable, ISheetHost, INavRefreshable, IShellCachedPage
{
    private readonly AppState _state = AppState.Current;

    /// <summary>
    /// 读写通道。★ 转发给 <see cref="SheetSession"/>：这张表只有**一个写入者**
    ///   （见 SheetSession 的说明），通道自然也只有一份。
    /// </summary>
    private ClassSheetStore? _store
    {
        get => SheetSession.Store;
        set => SheetSession.Store = value;
    }

    /// <summary>
    /// 当前这张表。★ 它只是 <see cref="SheetSession.Sheet"/> 的**转发**（不是本页私有的一份）：
    ///   这张表是**共享的一份** —— 首页右侧那块、桌面悬浮栏那块读的都是同一份
    ///   （见 Services/SheetSession 的说明）。本页是它现在的**写入者**，
    ///   但"这一份是谁"必须由 SheetSession 说了算，这里只读它，绝不自己记在字段里。
    /// </summary>
    private QuantSheet? _sheet
    {
        get => SheetSession.Sheet;
        set => SheetSession.Sheet = value;
    }

    /// <summary>当前班级名。同样转发给 SheetSession（换班时各处一起变）。</summary>
    private string _className
    {
        get => SheetSession.ClassName;
        set => SheetSession.ClassName = value;
    }

    /// <summary>
    /// _className 是不是**真实的班级名**（构造时那个只是默认名，见 LoadAsync）。
    /// ★ 对话记录的存取要等它变 true：否则刚打开软件那一小会儿会把聊天
    ///   存到"默认班级"的文件里、也会从错误的文件里读历史。
    /// </summary>
    private bool _classNameReady;

    /// <summary>已完成首次 <see cref="LoadAsync"/>（侧栏复用本页实例时不再重载整张表）。</summary>
    private bool _initialLoadDone;

    private bool _shellCacheSuspendUnload;

    private List<string> _colOrder = new();
    private List<long> _rowOrder = new();

    /// <summary>整张表的列顺序（用户拖出来的那一个，含固定列与总分/排名）</summary>
    private List<string> _viewOrder = new();

    /// <summary>被删掉的列（不显示，数据还在，可恢复）</summary>
    private List<string> _hiddenCols = new();

    /// <summary>
    /// 列名覆盖：给固定列（学号/姓名/宿舍/日常）改名用。
    /// ★ 只改显示名，数据键（no/name/dorm/daily）一律不动，
    ///   所以改完名历史数据、服务器上的 Excel 全都照旧。
    /// </summary>
    private Dictionary<string, string> _colLabels = new();

    /// <summary>
    /// 上一次**真正推上服务器**的那一组"列/行顺序 + 隐藏列 + 改名"的签名
    /// （见 <see cref="PersistOrderAsync"/>）。
    /// ★ 只为"值没变就别发请求"这一个判断存在：它不参与任何保存逻辑，
    ///   为 null 表示"还没推过"。
    /// </summary>
    private string? _orderSignature;

    private bool _loading;

    /// <summary>有没有还没落盘的改动。★ 转发给 <see cref="SheetSession"/>（状态只有那一份）。</summary>
    private bool _dirty
    {
        get => SheetSession.Dirty;
        set => SheetSession.Dirty = value;
    }

    private bool _saveTimerHooked;
    private double _appliedViewport = -1;

    /// <summary>表体最近一次滚动时间（UTC）：滚动中 / 刚停手 300ms 内不做整表重建。</summary>
    private DateTime _lastBodyScrollAt = DateTime.MinValue;

    /// <summary>上一次 OnResizeSettled 时的表体视口宽 / 高，用于识别滚动条显隐造成的小幅宽度变化。</summary>
    private double _lastSettledViewportWidth = double.NaN;
    private double _lastSettledBodyHeight = double.NaN;

    /// <summary>
    /// 窗口尺寸变化的**合帧器**（见 Services/ResizeSettle）。
    ///
    /// ★★ 2026-10-15 修"拖动窗口卡顿"的关键一条：
    ///   按住窗口边缘拖大拖小时，<c>SizeChanged</c> 是**每一帧一次**的（60fps 就是每秒 60 次），
    ///   而挂在它上面的两件事都不轻：
    ///     · <see cref="RefitTable"/>：重算列宽 = 改几百个格子的列定义，
    ///       进而让几百个格子重新量一遍字（还要算省略号），一次就是一整轮布局；
    ///     · <see cref="RelayoutFloatingPanels"/>：量实际尺寸、算几何、摆浮动窗口
    ///       （展开着的时候还要多跑一轮"量完再夹"的布局）。
    ///   照单全收的结果就是 UI 线程被打满 —— 表现是"拖一下卡一下"，
    ///   而且**整台机器都发涩**（UI 线程忙不过来，窗口重绘就排不上队）。
    ///
    ///   现在交给合帧器：拖动过程中最多每 80ms 干一次（看上去仍然是连续跟着长），
    ///   停手后再补算一次，保证最终严丝合缝。
    /// </summary>
    private Services.ResizeSettle? _resizeSettle;

    /// <summary>后台轻量比对用的定时器：只取指纹，变了才整表刷新。</summary>
    private DispatcherQueueTimer? _revTimer;

    /// <summary>
    /// 行顺序"**停手后再排一次**"的定时器（见 <see cref="ScheduleReorder"/>）。
    /// </summary>
    private DispatcherQueueTimer? _orderSettleTimer;

    /// <summary>
    /// 给"刚加了 / 减了分"留一个**停手后重排行顺序**的机会。
    ///
    /// ★★ 为什么不当场重排（2026-10 按用户要求"所有数据实时同步、操作即变、不会有延迟"）：
    ///   表格是按名次排的，名次一变就要整表重绘 —— 那要重建所有行的元素、
    ///   再播一大排"行位移动画"；连点几下「＋」时每一下都来一遍，
    ///   积压起来就是用户感觉到的"点了半天才动一下"。
    ///   现在：那一格的数字**按下就变**（见 StepCellValue），行顺序等停手 500ms 后排一次。
    /// ★ 500ms 是"还在连着点"与"已经停手"之间的经验值：
    ///   太快会在连点时反复重排，太慢又显得名次一直不对 —— 要调只改这一个数。
    /// ★ 两次点之间超过 500ms（不慌不忙地点）时，效果与改造前一样：每一下之后都会重排。
    /// </summary>
    private void ScheduleReorder()
    {
        try
        {
            if (_orderSettleTimer is null)
            {
                _orderSettleTimer = DispatcherQueue.CreateTimer();
                _orderSettleTimer.Interval = TimeSpan.FromMilliseconds(500);
                _orderSettleTimer.IsRepeating = false;
                _orderSettleTimer.Tick += (_, _) =>
                {
                    _orderSettleTimer?.Stop();

                    if (_sheet is null) return;

                    // 滚动中 / 刚停手 300ms 内不整表重建：500ms 后再试一次
                    if ((DateTime.UtcNow - _lastBodyScrollAt).TotalMilliseconds < 300)
                    {
                        _orderSettleTimer?.Start();
                        return;
                    }

                    RenderTable();
                    UpdateSummary();
                };
            }

            _orderSettleTimer.Stop();     // 重新计时：手不停就一直不重排
            _orderSettleTimer.Start();
        }
        catch
        {
            // 起不来就退回"当场重排"（与改造前一样，只是连点时会慢）
            RenderTable();
        }
    }

    /// <summary>上一次真正写进账号的那份内容的签名。★ 转发给 <see cref="SheetSession"/>。</summary>
    private string _lastSavedSignature
    {
        get => SheetSession.LastSavedSignature;
        set => SheetSession.LastSavedSignature = value;
    }

    /// <summary>
    /// 账号里那张表的指纹（上次读到的版本），保存时带上它做冲突判断。
    /// ★ 同样转发给 <see cref="SheetSession"/>：指纹是"这一份表"的属性，不能各记各的。
    /// </summary>
    private string _rev
    {
        get => SheetSession.Rev;
        set => SheetSession.Rev = value;
    }

    /// <summary>
    /// 学生面板里"还没落到服务器上"的每一次加减分（学生 id / 列 / 增减量）。
    ///
    /// ★ 为什么要记：一表两用之后，学生点「＋」的同时班主任可能也在改这张表。
    ///   提交时若撞上服务端的新版本，就把这些加减分重新叠到服务端那一版上再存一次，
    ///   双方的改动都不丢 —— 冲突时自动合并，不再弹"保留哪一份"。
    /// ★ 转发给 <see cref="SheetSession"/>：重放记录属于"这一份表"，不属于某个页面。
    /// </summary>
    private List<(long StudentId, string Key, double Delta)> _pendingSteps => SheetSession.PendingSteps;

    /// <summary>
    /// 学生 id → 这一行的 Grid。
    ///
    /// ★ 行对象必须**复用**（不能每次重绘都新建）：系统的重排过渡
    ///   （RepositionThemeTransition）比较的是同一个元素前后两次的位置，
    ///   全新元素没有"旧位置"，只会被当作入场 —— 那样"名次一变、
    ///   行上下移动"就永远播不出动画。
    /// </summary>
    private readonly Dictionary<long, Grid> _rowViews = new();

    /// <summary>教师端视图：表格 / 宿舍列表 / 某间宿舍详情。</summary>
    private enum SheetViewKind { Table, DormList, DormDetail }

    private SheetViewKind _sheetView = SheetViewKind.Table;

    /// <summary>宿舍详情当前打开的宿舍名（空字符串 = 未分宿舍）。</summary>
    private string _openDormKey = "";

    /// <summary>
    /// 空表时显示在表体里的那句占位文字（"暂无学生…"）。
    /// ★ 必须留着引用：一旦有学生了要把它从 BodyHost 里摘掉，
    ///   否则导入名单后它不会消失，会和表格行叠在一起。
    /// </summary>
    private TextBlock? _emptyHint;

    private static readonly SolidColorBrush GridLine = ThemeBrush("HyTableGridLine", 0x26, 0x80, 0x80, 0x80);
    private static readonly SolidColorBrush HeaderBg = ThemeBrush("HyTableHeaderBg", 0x1F, 0x80, 0x80, 0x80);

    /// <summary>单元格方框的线（表格的格子边框、行分割线都用它）</summary>
    private static readonly SolidColorBrush TableLine = ThemeBrush("HyTableLine", 0x80, 0x80, 0x80, 0x80);

    /// <summary>
    /// 数据格子的"透明底"。
    /// ★ 必须有：WinUI 里 Background 为 null 的 Border 在空白处**不参与命中测试**，
    ///   于是只有点到文字上才会冒泡出 Tapped —— 表现就是"点格子里的空白没反应"。
    ///   给一个几乎全透明的画刷（alpha=1/255，肉眼看不出来）就能让整个方框都可点。
    /// </summary>
    private static readonly SolidColorBrush CellFill = new(Color.FromArgb(0x01, 0, 0, 0));

    /// <summary>完全透明的画刷（行内输入框去掉自己的底色用）</summary>
    private static readonly SolidColorBrush Clear = new(Color.FromArgb(0x00, 0x00, 0x00, 0x00));

    /// <summary>
    /// 行与行之间的细线（只建一次，所有行共用同一个画刷）。
    /// ★ 临时改为单色：先排除 50 条全宽七色渐变线的累积开销；恢复时改回 BuildRainbowLine()。
    /// </summary>
    private static readonly SolidColorBrush RainbowRowLine = new(Color.FromArgb(0x40, 0x80, 0x80, 0x80));

    private static LinearGradientBrush BuildRainbowLine()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0.5),
            EndPoint = new Windows.Foundation.Point(1, 0.5),
        };

        var stops = new (double Offset, byte R, byte G, byte B)[]
        {
            (0.00, 0xE5, 0x39, 0x35),   // 红
            (0.17, 0xFB, 0x8C, 0x00),   // 橙
            (0.33, 0xFD, 0xD8, 0x35),   // 黄
            (0.50, 0x43, 0xA0, 0x47),   // 绿
            (0.67, 0x00, 0xAC, 0xC1),   // 青
            (0.83, 0x1E, 0x88, 0xE5),   // 蓝
            (1.00, 0x8E, 0x24, 0xAA),   // 紫
        };

        foreach (var stop in stops)
        {
            brush.GradientStops.Add(new GradientStop
            {
                Offset = stop.Offset,
                Color = Color.FromArgb(0xFF, stop.R, stop.G, stop.B),
            });
        }
        return brush;
    }

    /// <summary>
    /// 当前那一格的"收尾"动作。点别的格子时先调用它提交上一格 ——
    /// 不依赖 LostFocus：点 Border 这种不可聚焦元素时焦点未必移走。
    /// </summary>
    private Action? _commitInlineEdit;

    private static SolidColorBrush ThemeBrush(string key, byte a, byte r, byte g, byte b)
    {
        try
        {
            if (Application.Current.Resources[key] is SolidColorBrush brush) return brush;
        }
        catch
        {
        }
        return new SolidColorBrush(Color.FromArgb(a, r, g, b));
    }

    /// <summary>
    /// 学生面板：界面只有表格与加减分。
    ///
    /// ★ 班主任的那些管理控件在这一模式下**不生成**（而不是生成后再隐藏），
    ///   免得漏改一处还能点到：整条工具条不显示、列头没有改名/删除菜单、
    ///   列不能拖、「缘由」列只读、文字格点不开编辑、没有删除行。
    ///   分数照旧只走「−／＋」两个按钮 —— 与班主任面板完全一致，
    ///   保存走的也是同一条链路，所以服务器上那个 Excel 一直是同一份。
    /// </summary>
    private static bool StudentMode => AppState.Current.Panel == PanelMode.Student;

    /// <summary>
    /// XAML 里 {x:Bind L('key')} 的入口：取当前语言的文案。
    /// ★ 只用于**工具栏、统计栏、缩放按钮**这些界面文字 —— 表格内容（学生姓名、
    ///   分数、自定义列名）是用户数据，一律不翻译。
    /// </summary>
    public string L(string key) => Loc.T(key);

    public ClassQuantPage()
    {
        InitializeComponent();

        // ★ 学生面板：**没有**「高定操作」这个入口 —— 常用的两件事（缘由记录 / 每日整理）
        //   直接平铺在表格上方（StudentToolbarGroup），点一下就开。
        //   其余管理入口（添加学生 / 加自定义列 / 导入名单 / 导出 Excel / 清空 / 标记）
        //   与搜索框、以及「高定操作」按钮本身，整组不显示。
        // ★ 两处「DeepSeekAI」按钮左边的图标：换成真的 DeepSeek 图标（见 InitAiIcons）。
        //   放在这里是因为它两端都要用：老师端那个在侧栏里，学生端那个在工具条上。
        InitAiIcons();

        // 宿舍卡片配色跟本页实际主题走；切浅/深色时重画宿舍视图
        ActualThemeChanged += (_, _) =>
        {
            if (_sheetView != SheetViewKind.Table && !StudentMode) RenderDormView();
        };

        if (StudentMode)
        {
            // ★ 2026-10：那 8 个管理入口（连同它们的容器 HeadToolbarGroup）已经搬进
            //   「高定操作」的原生菜单里（见 ClassQuantPage.xaml 的 AdvancedMenu）——
            //   整组不再是一个控件、也没有"隐藏整组"这回事了：
            //   **藏住「高定操作」按钮**（见下面那行）就等于把它们全藏住。
            HeadSearchGroup.Visibility = Visibility.Collapsed;

            AdvancedButton.Visibility = Visibility.Collapsed;
            ViewSwitchGroup.Visibility = Visibility.Collapsed;
            CalcRankButton.Visibility = Visibility.Collapsed;
            StudentToolbarGroup.Visibility = Visibility.Visible;

            // ★ 2026-11-27（按用户要求）：学生端的「反馈」**不在这一页上** ——
            //   入口在学生首页右侧功能栏的下方（见 StudentHubPage 的 HubFeedbackButton），
            //   那里还有一个小气泡做引导。表格页工具条上这个只留给老师端。
            FeedbackButton.Visibility = Visibility.Collapsed;

            // ★ 2026-12-05：「支持开发」入口已挪到「设置 → 软件信息」，本页不再有这颗按钮。

            // ★★ 学生端**不给缩放入口**，改成"按这块屏自动选一档"（2026-10）：
            //   理由：滑杆只有 108 宽、两侧按钮 32×32，在一体机上根本按不准；
            //   而且缩放是"排版"级别的东西，该由老师（在班主任端）决定，
            //   学生把表格改小了，现场没人说得清是怎么回事。
            //   ★ 自动档见 TableZoomForScreen：4K@100% 的一体机上屏幕"有效像素"很宽，
            //     字号按设计值算就偏小，所以给它一档更大的默认缩放。
            ZoomGroup.Visibility = Visibility.Collapsed;
            _zoom = TableZoomForScreen();
            if (ZoomText is not null) ZoomText.Text = Math.Round(_zoom * 100) + "%";
        }

        // ★ 「高定操作」面板：鼠标移到这些按钮上，就在面板**右侧紧贴**再展开一个窗口，
        //   显示它原本的完整界面（原来是居中弹窗 / 跳整页）。
        //   · 添加学生也在这里了：右侧展开一张"填一行"的表单（见 BuildAddStudentPanel），
        //     填完点「添加」才真正进表格 —— 省得加出一行空白的再回头补。
        // ★ DeepSeekAI（原来是表格右边那一列）：先摆好外观与设置项，
        //   再在后台"取今天那份 / 没有就自动生成"。整个链路都要联网，不能卡住页面构造。
        //   ★ 它现在停在本页可视树里（XAML 里 Visibility=Collapsed），点表格上方那个
        //     按钮才交给悬浮窗显示（见 BuildReportPanel）—— 这里先摆成"收起"。
        CollapseReportPanel();
        UpdateReportStamp();

        // 标题栏那个「生成周报」按钮：首屏先按"正在生成"禁用 —— 因为紧接着就会自动生成一份，
        // 这个窗口里不该让老师点第二次（会白烧一次 AI 额度）。
        // LoadOrGenerateReportAsync 渲染完正文后，按钮会自己切回可用。
        SetReportGenerating(true);

        // 本次运行里聊过的内容先摆回来（切到设置又切回来时不会丢）——
        // 没有的话它什么都不做，下面的自动加载照常进行。
        RebuildReportChat();

        LoadReportSettings();

        // ★★ 2026-10-15：**没激活就不起 AI 那套后台活**
        //   （每分钟的定时器 + "取今天那份 / 没有就自动生成"）。
        //   不拦的话，未激活的用户一打开软件就在白烧 DeepSeek 额度，
        //   而他根本看不到那块界面（被锁着，见 BuildReportPanel）。
        //   ★ 已激活的正常起；没激活的等激活之后第一次打开那个面板时补起（见 StartReportIfActivated）。
        StartReportIfActivated();

        // ★ 「对话历史」每次弹出来之前先刷一遍列表（读服务器，见 Services/ChatHistory）：
        //   这样刚聊完的一段（以及别的机器上刚聊的）立刻就在里面。
        ChatHistoryFlyout.Opening += (_, _) => RefreshChatHistoryList();

        // ★★ 老师端的「高定操作」：那 9 项现在是**自绘列表**里的 9 个普通 Button
        //    （见 ClassQuantPage.xaml 的 AdvancedListPopup）——
        //      · 点它（触摸屏走这条）与鼠标划到它上面（见 AdvancedItem_PointerEntered）
        //        两个事件都写在 XAML 里，所以这里不用逐个装触发器；
        //      · 按钮只负责**开关那块列表**，它自己**不挂 Flyout**（XAML 里本来就没有）。
        //
        // ★★ 这里原先有一大段"抢救列表"的判定（是不是用户关的 / 要不要重开 / 重开
        //    几次 / 量菜单右边缘…），2026-10 按用户要求**整段删掉**了。
        //    理由：那些代码都是在跟系统菜单自己的"寿命"较劲 —— 换成自绘的 Popup 之后，
        //    它**关不关只取决于我们**（见 ShowAdvancedList / HideAdvancedList），
        //    没有系统机制能把它收掉，于是判定代码全部不需要。
        AdvancedButton.Click += (_, _) => ToggleAdvancedList();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        // ★★ 窗口（这一页）大小一变，把开着的浮动窗口就地重摆一遍（2026-10 修）：
        //    几何原来只在"打开那一刻"算一次，窗口随后被改小的话，右侧窗口就顶出去了
        //    （见 OnHostSizeChanged）。
        // ★★ 2026-10-15：这两处订阅不再直接干重活，统一交给合帧器（见 _resizeSettle）——
        //    拖动窗口边缘时它们是每帧都来的，直接干就是"拖一下卡一下"。
        _resizeSettle = new Services.ResizeSettle(DispatcherQueue, 80, OnResizeSettled);

        SizeChanged += OnHostSizeChanged;
        BodyScroll.ViewChanged += (_, _) =>
        {
            _lastBodyScrollAt = DateTime.UtcNow;
            Mirror();
        };
        BodyScroll.SizeChanged += (_, _) =>
        {
            // Mirror 要**立刻**做：它只是把表头横向对齐表体（两次比较 + 一次 ChangeView），
            // 便宜得很；而且拖动过程中不对齐的话，表头会明显"跟不上"表体。
            Mirror();
            _resizeSettle?.Bump();
        };

        // ★ 手指按住表体拖就能滚（不用去够那条细滚动条），并且自动区分"点击 / 滑动"：
        //   移动没超过阈值 = 点这一格（照旧），超过了 = 滑动（并且不会顺手改掉一格分数）。
        //   详见 Services/DragScroll.cs 的说明。
        // ★ 表头那条（HeaderScroll）不挂：它在老师端是"拖列宽"的把手，
        //   挂上会和拖列抢手势。表体会自动把横向位置同步给表头（见 Mirror）。
        Services.DragScroll.Attach(BodyScroll);

        // 表头浮在表体之上，所以它多高，表体顶部就要让出多少
        HeaderSurface.SizeChanged += (_, _) => ApplyHeaderInset();
    }

    /// <summary>
    /// 窗口宽度变化时重算列宽，让表格横向占满屏幕。
    ///
    /// 阈值取 20px 而不是很小：纵向滚动条出现/消失会造成约 14px 的
    /// ViewportWidth 变化，阈值太小会陷入"重排 → 滚动条变化 → 再重排"的循环。
    ///
    /// ★★ 2026-10 改：**不再整表重建** —— 这是"拖动窗口边缘卡顿"的根因。
    ///
    ///   原来的实现是"宽度每变化超过 20px 就 RenderTable()"，而 RenderTable 会把
    ///   每一名学生的每一格元素全部删掉重建（Border + 格子内容 + 重新挂 Tapped），
    ///   一个 50 人 × 12 列的班就是六百多格、上千个元素对象。拖动窗口边缘时，
    ///   这个阈值每隔约 20px 就被跨过一次 —— 一次拖拽要整表重建几十遍，
    ///   于是"拖一下卡一下"；重建出来的垃圾又喂给 GC，整机都跟着顿。
    ///
    ///   现在：**只改列宽**。表格里每一格的实际宽度是由它所在 Grid 的
    ///   ColumnDefinition 决定的（单元格自己不写 Width），所以只要把这些
    ///   ColumnDefinition 改掉，外加行末那条显式宽度的七彩分割线、以及
    ///   拖列顺序用的列槽偏移，表格就会跟着窗口重新铺满 ——
    ///   元素、文字、事件**全部复用**，一次布局就完事。
    ///   只有"列的构成"真的变了（列数对不上）时才退回整表重建。
    ///
    /// ★★ 2026-10-15 再改：**连"只改列宽"也不许每帧都来**。
    ///   一次列宽重算虽然不建元素，但要让几百个格子重新量一遍字（还有省略号），
    ///   一秒 60 次照样能把 UI 线程打满。所以这个方法现在**只由合帧器调**
    ///   （见 <see cref="_resizeSettle"/> / <see cref="OnResizeSettled"/>）：
    ///   拖动过程中最多每 80ms 一次，停手后再补一次 —— 看着仍然是连续跟着长，
    ///   但工作量降到五分之一以下。下面这个 20px 阈值继续留着（挡住滚动条造成的抖动）。
    /// </summary>
    private void RefitTable()
    {
        var viewport = BodyScroll.ViewportWidth;
        if (viewport <= 0) return;
        if (Math.Abs(viewport - _appliedViewport) < 20) return;

        if (!TryRefitWidths(viewport)) RenderTable();
    }

    /// <summary>
    /// 只改列宽、一个元素都不重建（见 <see cref="RefitTable"/> 的说明）。
    /// 成功返回 true；当前界面与"现在的列"对不上时返回 false，交给调用方整表重建。
    /// </summary>
    private bool TryRefitWidths(double viewport)
    {
        if (_sheet is null) return false;

        var cols = VisibleColumns();
        if (cols.Count == 0) return false;

        // 表头、每一行、以及列槽都必须是"同一套列"。任何一处对不上就说明列构成变了，
        // 这种时候"只改宽度"会把表画歪 —— 老老实实整表重建。
        if (HeaderGrid.ColumnDefinitions.Count != cols.Count) return false;
        if (_columnSlots.Count != cols.Count) return false;
        foreach (var row in _rowViews.Values)
        {
            if (row.ColumnDefinitions.Count != cols.Count) return false;
        }

        var widths = TableLayout.FitToWidth(cols.Select(c => c.Width).ToList(), viewport);

        for (var i = 0; i < widths.Count; i++)
        {
            // ★ 只在真的变了时才赋值：拖动过程中会有很多次算出来是同一个宽度，
            //   不判断就白触发一遍布局（这正是"每帧都重排"的来源之一）。
            if (HeaderGrid.ColumnDefinitions[i].Width.Value != widths[i])
            {
                HeaderGrid.ColumnDefinitions[i].Width = new GridLength(widths[i]);
            }

            foreach (var row in _rowViews.Values)
            {
                if (row.ColumnDefinitions[i].Width.Value != widths[i])
                {
                    row.ColumnDefinitions[i].Width = new GridLength(widths[i]);
                }
            }
        }

        // 行与行之间那条分割线是**显式宽度**（不跟列走），要单独补
        var total = 0d;
        foreach (var width in widths) total += width;
        foreach (var row in _rowViews.Values)
        {
            foreach (var child in row.Children)
            {
                if (child is Border line && Grid.GetRow(line) == 1 && line.Width != total)
                {
                    line.Width = total;
                }
            }
        }

        // ★ 列槽里记的 Left / Width 是"拖动表头换列顺序"时判断指针落在哪一列用的
        //   （见 ColumnSlot.Center）：宽度变了必须一起更新，否则缩放窗口之后再拖列
        //   会认错列。槽对象本身很轻（没有可视元素），重建它们的代价可以忽略。
        var slotLeft = 0d;
        for (var i = 0; i < _columnSlots.Count; i++)
        {
            var old = _columnSlots[i];
            var width = i < widths.Count ? widths[i] : old.Width;
            _columnSlots[i] = new ColumnSlot
            {
                Index = old.Index,
                Key = old.Key,
                Type = old.Type,
                Header = old.Header,
                Left = slotLeft,
                Width = width,
                Draggable = old.Draggable,
            };
            slotLeft += width;
        }

        _appliedViewport = viewport;
        _dragWidths = widths.ToList();      // 与 RenderTable 保持一致（拖列宽要用）
        return true;
    }
    // ============================================================
    //  生命周期
    // ============================================================
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        SetupTimers();
        Mirror();

        // 平均分右边那条长条：学生端一操作，这里就更新。
        // ★ 事件由 Services/ActivityWatch 抛（源头是老师端每 3 秒问一次服务器）。
        _state.ActivityWatch.Refreshed -= OnActivityRefreshed;
        _state.ActivityWatch.Refreshed += OnActivityRefreshed;

        // 页面重建时把上一条摆回去：切到设置再切回来，不该是空的
        if (_state.ActivityWatch.Latest is { } latest) ShowActivityBar(latest);

        if (_initialLoadDone)
        {
            Mirror();
            return;
        }

        _initialLoadDone = true;
        await LoadAsync();
    }

    public void SuspendForShellCache() => _shellCacheSuspendUnload = true;

    public void OnNavigatedTo(bool firstTime)
    {
        if (firstTime) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            Mirror();
            if (_state.ActivityWatch.Latest is { } latest)
                ShowActivityBar(latest);
        });
    }

    private async void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_shellCacheSuspendUnload)
        {
            _shellCacheSuspendUnload = false;
            try { await FlushAsync(true); } catch { }
            try
            {
                AdvancedListPopup.IsOpen = false;
                DetailPopup.IsOpen = false;
            }
            catch { /* ignore */ }

            if (AnyMarkMode) ExitMarkModes();
            return;
        }

        // ★ 页面切走时本页实例会被丢弃（Frame 不缓存页面），所以卸载前必须先把
        //   防抖还没触发的改动写下去 —— 否则"改完最后一个数字就点个人中心"
        //   会丢掉那次改动。以前这里只停定时器，正好踩在这个坑上。
        try { await FlushAsync(true); } catch { }

        StopTimers();

        // 长条的事件要摘掉：页面实例马上就被丢了，留着等于攥着一个废页面
        try { _state.ActivityWatch.Refreshed -= OnActivityRefreshed; } catch { }

        // 周报那个分钟级定时器也要停：不然它会一直攥着这个已经废弃的页面
        StopReportTimer();

        // 逐字显示的定时器同理：页面都走了，没必要再往它里面塞字
        StopReportTyping();

        // ★ 标记模式的聚光灯也要收掉：盖住左侧导航栏的那一块是挂在**主窗口**上的
        //   （跨页面），页面走了不清理，切到别的页面会看到莫名其妙的一片暗。
        //   颜色标记 / 贴纸标记都要收（见 ExitMarkModes）。
        if (AnyMarkMode) ExitMarkModes();

        // ★ 浮着的两块（「高定操作」列表 / 右侧窗口）也要收掉：它们是 Popup，
        //   页面走了它们还开着的话，屏幕上会留下一块"点不动也关不掉"的浮层。
        try
        {
            AdvancedListPopup.IsOpen = false;
            DetailPopup.IsOpen = false;
        }
        catch
        {
            // 收不起来不影响页面卸载
        }

        // ★ 排着的"尺寸重算"也要丢掉：这一页马上就被丢了，
        //   不能再让它去改界面（列宽 / 浮动窗口都属于这一页）
        _resizeSettle?.Stop();
    }

    /// <summary>退出程序前调用：把防抖还没触发的改动立刻写回本机。</summary>
    public async Task FlushPendingAsync()
    {
        try { await FlushAsync(true); } catch { }
    }

    private void SetupTimers()
    {
        // ★ 防抖保存（400ms）与自动保存（30s）这两个定时器、以及那张表的读写通道，
        //   现在都由 SheetSession 持有（2026-10 第二阶段）：那张表**只有一个写入者**。
        //   这一页把"账号通道 + 界面线程的定时器队列"接过去，并把自己注册成宿主 ——
        //   行/列顺序、重画、提示这三件"视图上的事"仍由页面接（见 ISheetHost）。
        SheetSession.Attach(_state.Auth, DispatcherQueue);
        SheetSession.RegisterHost(this);

        if (_revTimer is null)
        {
            // 只取一次指纹（几字节），变了才把整张表拉回来。
            // 界面上不提示任何"同步"字样：用户看到的就是"表一直是最新的"。
            // ★ 两端都压到 5 秒以内：老师改分、学生加分，对面最迟 5 秒就看到，
            //   不再出现"盯着看半天不变、切一下页面才刷新"的观感。
            //   这个请求只回一个十几字节的指纹（服务端就一条 SELECT），
            //   几秒一次对 1 核服务器毫无压力；真正贵的"拉整张表"只发生在
            //   指纹确实变了的时候，所以调高频次并不等于调高流量。
            _revTimer = DispatcherQueue.CreateTimer();
            _revTimer.Interval = TimeSpan.FromSeconds(StudentMode ? 4 : 5);
            _revTimer.IsRepeating = true;
            _revTimer.Tick += (_, _) => _ = PollRemoteAsync();
            _revTimer.Start();
        }
        _saveTimerHooked = true;
    }

    private void StopTimers()
    {
        // ★ 页面切走前已经 FlushAsync(true) 补过一次保存（见 OnUnloaded），这里停掉保存定时器
        //   并**摘掉宿主**：本页马上就被丢弃了（Frame 不缓存页面），留着等于让 SheetSession
        //   攥着一个废页面 —— 它还要回调"重画 / 弹提示"。
        SheetSession.StopTimers();
        SheetSession.RegisterHost(null);

        _revTimer?.Stop();
        _orderSettleTimer?.Stop();      // 页面要走了，别再排行了（下一帧这页就不在了）
    }

    // ============================================================
    //  加载
    // ============================================================

    /// <summary>
    /// 让"正在加载表格"那个原生转圈转起来（读服务器期间盖住空表格）。
    ///
    /// ★ 用它而不是 LoadingIcon（那个是 GIF）：GIF 要先从服务器下载，
    ///   而"卡"的恰恰是网络 —— 需要它的时候它还没到，等于没有。
    ///   这一层是系统控件（ProgressRing），随程序启动就在，断网也转。
    /// </summary>
    private void ShowSheetLoading()
    {
        try
        {
            SheetLoadingRing.IsActive = true;
            SheetLoadingLayer.Visibility = Visibility.Visible;
        }
        catch
        {
            // 转圈显示不出来不影响数据本身：表格读到还是会画出来
        }
    }

    /// <summary>藏起加载层（读到数据 / 读失败 / 出错，三种结局都要收）。</summary>
    private void HideSheetLoading()
    {
        try
        {
            SheetLoadingLayer.Visibility = Visibility.Collapsed;
            SheetLoadingRing.IsActive = false;
        }
        catch
        {
        }
    }

    private async Task LoadAsync()
    {
        if (_loading || !_saveTimerHooked) return;

        _store = new ClassSheetStore(_state.Auth);
        _loading = true;

        // ★ 先把转圈亮出来：下面这几步都是网络往返（偏好 → 班级 → 整张表），
        //   不先亮就是"白屏等半天"。收拾它的地方只有一个：下面的 finally。
        ShowSheetLoading();

        try
        {
            var prefs = await _store.LoadPreferencesAsync();

            // 软件只维护一张表：优先用偏好里记着的"当前班级"，
            // 其次用账号里已有的第一张表，最后退回默认名字，没有"选班"这一步
            _className = await _store.ResolveClassNameAsync(prefs);
            _classNameReady = true;      // 从这一刻起才是真班级名（对话记录按它存取）

            _colOrder = ReadStringList(prefs?[ClassSheetStore.KeyColOrder]);
            _rowOrder = ReadLongList(prefs?[ClassSheetStore.KeyRowOrder]);
            _viewOrder = ReadStringList(prefs?[ClassSheetStore.KeyViewOrder]);
            _hiddenCols = ReadStringList(prefs?[ClassSheetStore.KeyHiddenCols]);
            _colLabels = ReadLabelMap(prefs?[ClassSheetStore.KeyColLabels]);

            // ★★ 刚读下来的这一组就是**服务器上现有的那一份**，记成"已推过"
            //    （2026-10-15）：否则页面一打开，第一次保存会把这五个值原样再推一遍
            //    （五个白跑的 POST，见 PersistOrderAsync 的说明）。
            _orderSignature = OrderSignature();

            await ReloadSheetAsync();
            UpdateSummary();

            // ★ 到这里 _className 才是**真实班级名**（构造时那个只是默认名），
            //   所以把对话按真实班级再摆一次：同班就显示、换班就清掉。
            //   顺带此时表格数据也齐了，周报里的"总分前五"表格能算出数。
            RebuildReportChat();

            // ★ 构造时表格数据还没到，那次"自动生成周报"会被 _sheet 为空挡回来 ——
            //   这里等数据齐了再补一次（LoadOrGenerateReportAsync 自带去重：
            //   **今天那份已经在对话里**、或已经在跑，都不会重复消耗 AI 额度）。
            //   ★ 判据从"有没有对话"改成"今天那份有没有"：本机存的对话一打开就在，
            //     不然这里会以为自己已经拿到了今天的周报、就不去拉了。
            if (_state.ReportChatDay != DayStamp()) _ = LoadOrGenerateReportAsync();
        }
        catch (Exception ex)
        {
            Warn("加载表格数据失败：" + ex.Message);
        }
        finally
        {
            _loading = false;
            HideSheetLoading();
        }
    }

    private async Task ReloadSheetAsync()
    {
        if (_store is null) return;

        var loaded = await _store.LoadSheetAsync(_className);
        _sheet = loaded.Sheet ?? QuantSheet.From(_className, new JsonObject());
        _rev = loaded.Rev;

        if (loaded.UploadedLocal)
        {
            // 升级上来的老表：账号里原本没有，这次把它传上去了
            ShowInfo(InfoBarSeverity.Success, "这张表已经存进你的账号，换台电脑登录也能看到。");
            _lastSavedSignature = _sheet.ToPayload().ToJsonString();
        }
        else if (loaded.Offline)
        {
            ShowInfo(InfoBarSeverity.Warning, "网络暂时不可用，当前显示的是本机缓存。");
        }
        else if (loaded.Error.Length > 0)
        {
            // 服务端明确报错（例如接口 404）——原样说出来，别含糊成"网络不可用"
            ShowInfo(InfoBarSeverity.Error, "读取失败：" + loaded.Error + "　当前显示的是本机缓存。");
        }

        // 应用保存的列顺序与行顺序
        _sheet.ApplyColumnOrder(_colOrder);
        _sheet.ApplyRowOrder(_rowOrder);

        ClassQuant.RecalcAll(_sheet.Students, _sheet.Columns);

        RenderTable();

        // ★★ 换版广播：这一页刚（重新）读到一份表 —— 首页那块、悬浮栏那块读的是
        //    **同一份**（见 Services/SheetSession），得让它们跟着重画，
        //    否则会出现"页面里已经是最新的、旁边那两块还是旧的"。
        SheetSession.NotifyChanged();
    }

    private static List<string> ReadStringList(JsonNode? node)
    {
        var list = new List<string>();
        if (node is not JsonArray arr) return list;
        foreach (var item in arr)
        {
            var s = QuantSheet.AsString(item);
            if (s.Length > 0) list.Add(s);
        }
        return list;
    }

    private static List<long> ReadLongList(JsonNode? node)
    {
        var list = new List<long>();
        if (node is not JsonArray arr) return list;
        foreach (var item in arr) list.Add(QuantSheet.AsLong(item));
        return list;
    }

    // ============================================================
    //  表格渲染
    // ============================================================
    private static List<Border> BuildRow(Grid grid, IReadOnlyList<int> widths, bool isHeader)
    {
        grid.Children.Clear();
        grid.ColumnDefinitions.Clear();

        var cells = new List<Border>(widths.Count);
        for (var i = 0; i < widths.Count; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(widths[i]) });
            var cell = new Border
            {
                // 每一格都是一个方框：格内画右、下两条边，最左列补左边、表头行补上边，
                // 于是相邻两格之间只有一条线，不会叠成 2px 的粗线。
                BorderThickness = new Thickness(i == 0 ? 1 : 0, isHeader ? 1 : 0, 1, 1),
                BorderBrush = TableLine,
                // 行内格子也要有底色，否则方框里的空白点不动（见 CellFill 的说明）
                Background = isHeader ? HeaderBg : CellFill,
                Padding = new Thickness(4, isHeader ? 8 : 3, 4, isHeader ? 8 : 3),
            };
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
            cells.Add(cell);
        }
        return cells;
    }

    /// <summary>
    /// 表格里数值/文字的字号。
    /// ★ 刻意比表头大一档：老师要长时间盯着这张表，字大一点是实打实地省眼。
    /// </summary>
    private const double CellFontSize = 17;

    /// <summary>表头那一行的字号（跟着缩放走，见 MakeText）。</summary>
    private const double HeaderFontSize = 14;

    /// <summary>没显式指定字号时的标记值 → 走"表格缩放倍率"。</summary>
    private const double AutoFontSize = -1;

    /// <summary>
    /// 跟着表格缩放走的那些文字（表头 / 每个格子 / 总分 / 排名）：
    /// 「那个 TextBlock → 它的设计字号」，拖动缩放滑块时按这份名单逐个改字号。
    ///
    /// ★★ 要这份名单是因为"缩放**不再重建表格**"（见 ApplyZoom）：
    ///   格子的字号是在造格子的那一刻定下来的，没法靠样式继承改，
    ///   所以造的时候顺手登记一下 —— 以后改字号就不必把格子拆了重造。
    /// ★ 由 <see cref="MakeText"/> 登记、<see cref="RenderTable"/> 开头清空
    ///   （它会把整张表连同这些文字一起重造，旧引用必须丢掉）。
    /// </summary>
    private readonly List<(TextBlock Text, double Design)> _zoomTexts = new();

    private TextBlock MakeText(string text, bool header = false, bool center = false,
        double fontSize = AutoFontSize)
    {
        // ★ 表格缩放：默认字号的调用（单元格 / 表头 / 总分 / 名次）一律乘上倍率。
        //   行高是 Auto，字号变大行就跟着变高 —— 所以"整张表等比缩放"是布局自己算出来的，
        //   而不是把画面整体拉变形（那样和滚动、列宽、命中测试全都对不上，就是"乱套"）。
        //   ★ 显式传了字号的调用（缘由窗口那些浮层）不参与缩放：那不是表格。
        var auto = fontSize <= 0;
        var design = header ? HeaderFontSize : CellFontSize;
        var size = auto ? design * _zoom : fontSize;

        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal,
            HorizontalAlignment = center ? HorizontalAlignment.Center : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        // ★ 只有"走缩放"的文字才登记：显式给了字号的那些（浮层）不该被滑块改动
        if (auto) _zoomTexts.Add((block, design));

        return block;
    }

    // ============================================================
    //  表格缩放（右下角那条：滑块 / ± / 百分比）
    // ============================================================

    /// <summary>
    /// 缩放倍率（1.0 = 100%）。
    /// ★ 它只管**字号**：列宽永远由 FitToWidth 按视口算成"刚好铺满"（见 RenderTable），
    ///   行高是 Auto、字号一变大它自己跟着长 —— 所以整张表看上去是等比放大的。
    /// </summary>
    private double _zoom = 1;

    /// <summary>这一次缩放的字号更新已经排进渲染帧了（见 QueueZoomFrame，一帧只要一次）。</summary>
    private bool _zoomFrameQueued;

    /// <summary>
    /// 学生端（一体机）按**这块屏**自动选的表格缩放档。
    ///
    /// ★ 依据是 <see cref="UiScale.Factor"/>（"有效像素"算出来的界面系数）：
    ///   · 1080p / 1366（系数 1.0）→ **100%**：跟改造前一样，老机器不吃亏；
    ///   · 2560 / 4K@150%（系数 1.35 左右）→ **125%**；
    ///   · 4K@100%（系数 1.75）→ **150%**：这类屏"有效像素"最宽，
    ///     17 号的字在教室里站两米外根本看不清，所以直接给一档大的。
    /// ★ 只给学生端用：班主任端保留滑杆（那里是鼠标，而且排版本来就该老师管）。
    /// </summary>
    private static double TableZoomForScreen()
    {
        var factor = UiScale.Factor;

        if (factor >= 1.7) return 1.5;
        if (factor >= 1.3) return 1.25;
        return 1.0;
    }

    private void ZoomSlider_ValueChanged(object sender,
        Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // 没真的变（含 XAML 里初始化成 100 的那一次）就直接返回，免得白重排一遍
        if (Math.Abs(e.NewValue - (_zoom * 100)) < 0.5) return;

        ApplyZoom(e.NewValue / 100);
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom - 0.1);

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom + 0.1);

    /// <summary>
    /// 右下角那条最右侧的「开发人员 | 主要贡献者」（2026-11-27 按用户要求）。
    /// ★ 露出的是铺满整页的黑底名单层（PageRoot 最后一个孩子，见 XAML 的 CreditsLayer）——
    ///   它只是这一页的覆盖层：不换页、不动数据，关掉就还是原来这一屏。
    /// ★ 开不起来也绝不能影响表格：异常只记一行日志。
    /// </summary>
    private void Credits_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CreditsLayer.Show();
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("名单层打不开（不影响表格）", ex);
        }
    }

    /// <summary>按 10% 一档设置缩放（± 按钮 / 滑块都走这里）。</summary>
    private void SetZoom(double zoom)
    {
        zoom = Math.Clamp(Math.Round(zoom * 100) / 100, 0.5, 2);
        if (Math.Abs(zoom - _zoom) < 0.001) return;

        // 滑块跟着走；它自己会再触发一次 ValueChanged，被上面的差值判断挡掉
        if (ZoomSlider is not null) ZoomSlider.Value = zoom * 100;

        ApplyZoom(zoom);
    }

    /// <summary>
    /// 应用缩放：**只改字号，不重建表格**（2026-10-15 改，见下面那段说明）。
    /// </summary>
    /// <remarks>
    /// ★★ 原来这里是"每次都 RenderTable()" —— 那正是"拖缩放滑块非常卡"的根因：
    ///   一次重建要把每名学生的每一格元素删掉重造（50 人 × 12 列 = 六百多格、
    ///   上千个元素对象，还要重新挂 Tapped / 重建列定义），一次就是上百毫秒；
    ///   而滑块拖动时这个动作要发生十几次，界面于是"一格一格地卡"，手都拖不动。
    ///
    /// ★ 但缩放真正要变的**只有字号**：
    ///   · 列宽与缩放无关（列宽永远由 FitToWidth 按视口算成"刚好铺满"，见 RenderTable 里那段）；
    ///   · 行高是 Auto，字号一变它自己就跟着长；
    ///   · 内容、事件、标记颜色、就地编辑全都与字号无关。
    ///   所以现在只需要把"跟着缩放走"的那些文字的字号改一遍
    ///   （名单见 <see cref="_zoomTexts"/>，由 MakeText 登记）。
    ///
    /// ★ 顺便去掉了原来那句"恢复横向滚动位置"：那时是因为整表重建会把滚动位置弄丢；
    ///   现在一个元素都没动过，滚动位置本来就在原地。
    ///
    /// ★ 而且改字号这件事**一帧最多做一次**（见 QueueZoomFrame）：
    ///   指针事件在 1000Hz 鼠标上每秒能来几百次，照单全收等于一秒算几百遍字高。
    /// </remarks>
    private void ApplyZoom(double zoom)
    {
        _zoom = zoom;

        // 右下角那个百分比**立刻**改：它是"我这一下动到哪了"的唯一反馈，不能等
        if (ZoomText is not null) ZoomText.Text = Math.Round(zoom * 100) + "%";

        QueueZoomFrame();
    }

    /// <summary>把这次缩放排到下一个渲染帧（一帧最多处理一次，与拖列那套同一个做法）。</summary>
    private void QueueZoomFrame()
    {
        if (_zoomFrameQueued) return;
        _zoomFrameQueued = true;

        void OnFrame(object? sender, object e)
        {
            CompositionTarget.Rendering -= OnFrame;
            _zoomFrameQueued = false;
            ApplyZoomFonts();
        }

        CompositionTarget.Rendering += OnFrame;
    }

    /// <summary>把当前倍率套到表里所有"跟着缩放走"的文字上（一个元素都不重建）。</summary>
    private void ApplyZoomFonts()
    {
        if (_zoomTexts.Count == 0)
        {
            // 名单是空的：说明表还没画出来（MakeText 一登记就有内容）。
            // ★ 空表（还没有学生）时什么都不用做 —— 重建也还是没有文字。
            if (_sheet is not null && _sheet.Students.Count > 0) RenderTable();
            return;
        }

        foreach (var (text, design) in _zoomTexts)
        {
            var size = design * _zoom;

            // ★ 只在真的变了时才赋值：省掉一次没必要的文字重新量高
            if (Math.Abs(text.FontSize - size) > 0.01) text.FontSize = size;
        }
    }

    /// <summary>可见列 = 固定列 + 自定义列 + 自动列（与网页端 getAllColumns() 顺序一致）</summary>
    private List<(string Key, string Label, string Type, int Width)> VisibleColumns()
    {
        var list = new List<(string, string, string, int)>();
        foreach (var c in ClassQuant.FixedColumns)
        {
            var label = DisplayLabel(c.Key, c.Label);
            var width = c.Key switch
            {
                "no" => 90,
                "name" => 90,
                "dorm" => 70,
                // 「日常」是唯一带「−／＋」的列，要给两个大按钮留出位置
                "daily" => 132,
                // 「缘由」列里放的是按钮
                "reason" => 104,
                _ => 70,
            };
            list.Add((c.Key, label, c.Type, width));
        }

        if (_sheet is not null)
        {
            foreach (var col in _sheet.Columns)
            {
                // 带「−／＋」的计分列要给两个大按钮留位置；「*」文本列不需要
                var width = ClassQuant.IsTextColumn(col) ? 90 : 128;
                list.Add((ClassQuant.ColumnKey(col), ClassQuant.ColumnLabel(col),
                          ClassQuant.CustomType, width));
            }
        }

        foreach (var c in ClassQuant.AutoColumns)
        {
            list.Add((c.Key, c.Label, c.Type, c.Key == ClassQuant.KeyTotal ? 80 : 60));
        }

        var ordered = ApplyViewOrder(list);

        // 被删掉的列不显示（操作列不允许删，所以不会命中）
        if (_hiddenCols.Count > 0)
        {
            ordered = ordered.Where(c => !_hiddenCols.Contains(c.Key)).ToList();
        }

        // ★ 「缘由」列固定在**整张表数据列的最后**（总分 / 排名之后）：
        //   位置写死在最右边，不参与拖动排序 —— 拖别的列时它也不会跟着漂。
        //   最右那个「操作」列是动作列（班主任端才有），仍然钉在它右边。
        var reasonIndex = ordered.FindIndex(c => c.Key == ClassQuant.KeyReason);
        if (reasonIndex >= 0)
        {
            var reason = ordered[reasonIndex];
            ordered.RemoveAt(reasonIndex);
            ordered.Add(reason);
        }

        return ordered;
    }

    /// <summary>一列都不剩时（用户把列全删了）给一句能自救的提示，不要留一片空白。</summary>
    private void RenderEmptyColumns()
    {
        HeaderGrid.Children.Clear();
        HeaderGrid.ColumnDefinitions.Clear();
        BodyHost.Children.Clear();

        _columnSlots.Clear();
        _headerCells.Clear();
        _bodyCellsByColumn.Clear();
        _dragWidths = new List<int>();

        BodyHost.Children.Add(new TextBlock
        {
            Text = "所有列都被删掉了。点上方「添加自定义列…」可以：\n"
                 + "　· 点「已删除的列」里的按钮，把原来的列恢复回来\n"
                 + "　· 或者直接填一个列名新建一列",
            Margin = new Thickness(8, 16, 8, 8),
            LineHeight = 22,
            TextWrapping = TextWrapping.Wrap,
        });
    }

    /// <summary>
    /// 按用户拖出来的顺序（view_order）重排：
    ///  · 记录过的列按记录顺序排
    ///  · 没记录过的（例如新加的自定义列）按默认顺序接在后面
    ///  · 操作列永远钉在最后
    /// </summary>
    private List<(string Key, string Label, string Type, int Width)> ApplyViewOrder(
        List<(string Key, string Label, string Type, int Width)> list)
    {
        if (_viewOrder.Count == 0) return list;

        var byKey = new Dictionary<string, (string Key, string Label, string Type, int Width)>(StringComparer.Ordinal);
        foreach (var item in list) byKey[item.Key] = item;

        var ordered = new List<(string Key, string Label, string Type, int Width)>();
        foreach (var key in _viewOrder)
        {
            if (byKey.Remove(key, out var found)) ordered.Add(found);
        }
        foreach (var item in list)
        {
            if (byKey.Remove(item.Key, out var rest)) ordered.Add(rest);
        }

        return ordered;
    }

    private void RenderTable()
    {
        if (_sheet is null) return;

        // 重绘会重建所有格子：把指向旧格子的"待收尾"动作丢掉，避免提交到已废弃的元素上
        _commitInlineEdit = null;

        // ★ 缩放名单同理：下面这些文字全是新造的，旧引用必须丢掉
        //   （否则 ApplyZoomFonts 会去改一批已经从界面上摘下来的元素）
        _zoomTexts.Clear();

        var cols = VisibleColumns();

        if (cols.Count == 0)
        {
            RenderEmptyColumns();
            return;
        }

        // 可用宽度足够时按比例撑满屏幕，不够时保持原宽并交给横向滚动条
        _appliedViewport = BodyScroll.ViewportWidth;
        var widths = TableLayout.FitToWidth(
            cols.Select(c => c.Width).ToList(), _appliedViewport);

        // ★ 缩放**不动列宽**：列宽永远由 FitToWidth 算成"刚好铺满视口"，
        //   所以任何倍率下这张表都严丝合缝地铺满窗口 ——
        //   右侧不会有留白，也不会因为放大而多出一条横向滚动条。
        //
        //   缩放只作用在字号上（见 MakeText），行高是 Auto 会跟着走，于是：
        //     放大 = 字大、行高、一屏看到的行少；
        //     缩小 = 字小、行矮、一屏看到的行多。
        //   而表格始终钉在窗口上铺满，列宽比例也不变 —— 不会"越缩越乱"。

        // ---- 表头 ----
        _columnSlots.Clear();
        _headerCells.Clear();
        _dragWidths = widths.ToList();

        var headerCells = BuildRow(HeaderGrid, widths, true);
        var slotLeft = 0d;
        for (var i = 0; i < cols.Count; i++)
        {
            var col = cols[i];
            headerCells[i].Child = BuildHeaderContent(col);
            _headerCells.Add(headerCells[i]);

            // ★ 标记：表头那一格的颜色（按列 key 存）。常量列不参与标记。
            if (CanMarkColumn(col.Key))
            {
                var headerColor = _sheet.GetHeaderMark(col.Key);
                if (headerColor.Length > 0) headerCells[i].Background = MarkBrush(headerColor);

                // ★ 贴纸：表头那一格的角标（按列 key 存）。放在底色之后 ——
                //   角标是叠在内容上的，与底色互不干扰。表头右上是删除小叉，
                //   所以角标放**左上**（见 DressSticker）。
                var headerSticker = _sheet.GetHeaderSticker(col.Key);
                if (headerSticker.Length > 0) DressSticker(headerCells[i], headerSticker, topLeft: true);

                // ★ 手绘：表头那一格上已经画好的笔迹（按列 key 存，与颜色 / 贴纸平行）。
                //   放在贴纸之前 —— 兜帽（贴纸角标）永远压在最上面。
                var headerInk = _sheet.GetHeaderInk(col.Key);
                if (headerInk is not null) DressInk(headerCells[i], headerInk);

                // ★ 标记：点列头就给这一列表头格上色 / 贴纸 / 画两笔。
                //   只在标记模式里接管 —— 平时点列头另有用途（改名 / 删除菜单）。
                var markHeaderCell = headerCells[i];
                var markHeaderKey = col.Key;
                markHeaderCell.Tapped += (_, e) =>
                {
                    if (_markMode)
                    {
                        e.Handled = true;           // 不让平时那套列头操作跟着一起响应
                        ShowMarkPanel(markHeaderCell, null, markHeaderKey);
                    }
                    else if (_stickerMode)
                    {
                        e.Handled = true;
                        ShowStickerPanel(markHeaderCell, null, markHeaderKey);
                    }
                    else if (_inkMode)
                    {
                        e.Handled = true;
                        ShowInkPanel(markHeaderCell, null, markHeaderKey);
                    }
                };
            }

            // ★ 「能不能拖动」与「能不能管理」是两件事：
            //   · 「缘由」列是老师写评语的入口，位置必须固定住（不能被拖走），
            //     但仍然可以改名 / 删除。
            // ★ 学生面板：列既不能拖、也不能改名/删除
            //   （manageable=false 同时意味着列头右上角没有小叉、点列头也不弹菜单）。
            var draggable = !StudentMode && col.Key != ClassQuant.KeyReason;
            var manageable = !StudentMode;

            if (i < widths.Count)
            {
                _columnSlots.Add(new ColumnSlot
                {
                    Index = i,
                    Key = col.Key,
                    Type = col.Type,
                    Header = headerCells[i],
                    Left = slotLeft,
                    Width = widths[i],
                    Draggable = draggable,
                });
            }

            var captured = col.Key;
            var headerCell = headerCells[i];

            if (manageable)
            {
                // 点列头 = 操作选择（改名 / 删除）。点在右上角小叉上时不弹，
                // 免得和"删除确认"两个对话框打架。
                headerCell.Tapped += (_, e) =>
                {
                    if (e.OriginalSource is DependencyObject source && IsInsideButton(source)) return;
                    OnHeaderTapped(captured);
                };
            }

            if (draggable)
            {
                headerCell.PointerPressed += HeaderDrag_Pressed;
                headerCell.PointerMoved += HeaderDrag_Moved;
                headerCell.PointerReleased += HeaderDrag_Released;
                headerCell.PointerCaptureLost += (_, _) => EndHeaderDrag();
                headerCell.PointerCanceled += (_, _) => EndHeaderDrag();
            }

            ToolTipService.SetToolTip(headerCell, StudentMode
                ? "这一列学生端不能改动（改名、删除、拖动都不行）"
                : draggable
                    ? "按住左右拖动可调整这一列的位置；点一下可以改名或删除"
                    : "这一列位置固定；点一下可以改名或删除");

            if (i < widths.Count) slotLeft += widths[i];
        }

        // ★ 默认不自动排列（2026-12）：渲染时只重算总分/排名数字，**保持当前行顺序**；
        //   要按名次重排由「计算排名」按钮显式触发（CalcRank_Click）。
        ClassQuant.RecalcAll(_sheet.Students, _sheet.Columns);

        // 表头浮在表体上，高度定下来后给表体留出等高的顶部空白
        ApplyHeaderInset();

        // ---- 表体 ----
        //
        // ★ 这里刻意**不**用 Children.Clear() 之后全部重建。
        //   行对象必须复用：系统的重排过渡比较的是同一个元素前后两次的位置，
        //   全新的元素没有"旧位置"，只会被当作入场 —— 那样"名次一变、
        //   行上下移动"就永远没有动画。复用之后，每行只要改一次 Grid.SetRow，
        //   位移就会被 BodyHost 上挂的 RepositionThemeTransition 平滑播出来。

        // 记下每一列的单元格，拖动时整列一起动
        _bodyCellsByColumn.Clear();
        for (var i = 0; i < cols.Count; i++) _bodyCellsByColumn.Add(new List<Border>());

        if (_sheet.Students.Count == 0)
        {
            BodyHost.Children.Clear();
            BodyHost.RowDefinitions.Clear();
            _rowViews.Clear();

            _emptyHint = new TextBlock
            {
                Text = StudentMode
                    ? "这张表还没有学生。请让班主任在「班主任管理面板」里添加学生。"
                    : "暂无学生。可以点「添加学生」，或「导入名单…」从 Excel / 文本批量导入。",
                Margin = new Thickness(8, 14, 8, 8),
                TextWrapping = TextWrapping.Wrap,
            };
            BodyHost.Children.Add(_emptyHint);
            return;
        }

        // ★ 空表时挂的那句占位文字必须摘掉 —— 否则导入名单后，
        //   它不会自己消失，会和下面的表格行叠在一起。
        if (_emptyHint is not null)
        {
            BodyHost.Children.Remove(_emptyHint);
            _emptyHint = null;
        }

        // 行定义要和行数一样多：元素落在哪一行完全由 Grid.Row 决定，
        // 少一行定义的话多出来的行会全挤在最后一行上。
        while (BodyHost.RowDefinitions.Count < _sheet.Students.Count)
        {
            BodyHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        while (BodyHost.RowDefinitions.Count > _sheet.Students.Count)
        {
            BodyHost.RowDefinitions.RemoveAt(BodyHost.RowDefinitions.Count - 1);
        }

        // 已经被删掉的学生：把它的行摘下来（出场交给 AddDeleteThemeTransition）
        var alive = new HashSet<long>();
        foreach (var student in _sheet.Students) alive.Add(QuantSheet.AsLong(student["id"]));
        foreach (var id in _rowViews.Keys.ToList())
        {
            if (alive.Contains(id)) continue;
            var stale = _rowViews[id];
            if (stale.Parent is Panel owner) owner.Children.Remove(stale);
            _rowViews.Remove(id);
            _searchFrames.Remove(id);     // ★ 人都不在表里了，它的搜索方框也一并扔掉
        }

        for (var rowIndex = 0; rowIndex < _sheet.Students.Count; rowIndex++)
        {
            var student = _sheet.Students[rowIndex];
            var rowId = QuantSheet.AsLong(student["id"]);

            // 同一个学生始终用同一个行对象，它换位置时才动得起来
            if (!_rowViews.TryGetValue(rowId, out var grid))
            {
                grid = new Grid();
                _rowViews[rowId] = grid;
                BodyHost.Children.Add(grid);
            }

            // 行内分两格：第 0 行放单元格，第 1 行放行末那条分割线
            grid.RowDefinitions.Clear();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var cells = BuildRow(grid, widths, false);

            for (var i = 0; i < cols.Count; i++)
            {
                var col = cols[i];
                if (i < _bodyCellsByColumn.Count) _bodyCellsByColumn[i].Add(cells[i]);


                if (col.Type == "auto-total")
                {
                    var tb = MakeText(FormatNumber(QuantSheet.CellNumber(student, ClassQuant.KeyTotal)), center: true);
                    tb.FontWeight = FontWeights.SemiBold;
                    cells[i].Child = tb;
                    continue;
                }

                if (col.Type == "auto-rank")
                {
                    // 网页端 rank 为 0 时显示 '-'，保持一致
                    var rank = QuantSheet.AsLong(student[ClassQuant.KeyRank]);
                    cells[i].Child = MakeText(rank > 0 ? rank.ToString() : "-", center: true);
                    continue;
                }

                var isTextCol = IsTextColumn(col.Key, col.Type);
                cells[i].Child = BuildCellContent(student, col.Key, col.Type, isTextCol);

                // ★ 带「−／＋」的列不再支持点击编辑：那些格子的分数只走两个按钮，
                //   免得手一抖点到数字就把分数改成别的值。
                //   其余列（学号/姓名/宿舍 与自定义考核项）仍然点一下就能直接输入。
                if (HasQuickAdjust(col.Key)) continue;

                // ★ 学生端：学号 / 姓名 / 宿舍 三个常量列禁止编辑（身份字段，只能班主任维护）
                if (StudentMode && StudentLockedKey(col.Key)) continue;

                // ★ 「缘由」格子只能通过格子里那个按钮来设置：
                //   它装的是按钮而不是数据，格子上再挂一层"点一下就地编辑"
                //   既会跟按钮抢点击，也容易手一抖把已经写好的缘由改掉。
                if (col.Type == "reason") continue;

                var cell = cells[i];
                var rowRef = student;
                var colKey = col.Key;
                var textColRef = isTextCol;
                cell.Tapped += (_, _) => BeginInlineEdit(cell, rowRef, colKey, textColRef);
            }

            // 整行标红：手动标了，或评价等级低到"较差 / 很差"。
            // ★ 学生端也照常标红 —— 与老师端看到的一致。
            if (ClassQuant.IsRowFlagged(student))
            {
                foreach (var cell in cells) cell.Background = RowAlertBrush;
            }

            // ★ 标记：逐格上色 + 给每一格挂上"只在标记模式里生效"的点击。
            //   · 放在整行标红**之后**：逐格标记是更精确的意图，应该压过整行底色；
            //   · 常量列（学号 / 姓名 / 宿舍 / 日常 / 缘由）一律不能标记。
            for (var i = 0; i < cols.Count && i < cells.Count; i++)
            {
                var markColKey = cols[i].Key;
                if (!CanMarkColumn(markColKey)) continue;

                var markCell = cells[i];
                var markStudent = student;

                var markColor = _sheet.GetCellMark(QuantSheet.AsLong(student["id"]), markColKey);
                if (markColor.Length > 0) markCell.Background = MarkBrush(markColor);

                markCell.Tapped += (_, _) =>
                {
                    if (_markMode) ShowMarkPanel(markCell, markStudent, markColKey);
                    else if (_stickerMode) ShowStickerPanel(markCell, markStudent, markColKey);
                    else if (_inkMode) ShowInkPanel(markCell, markStudent, markColKey);
                };
            }

            // ★ 手绘：逐格把**已经画好的笔迹**画回格子里（常量列跳过）。
            for (var i = 0; i < cols.Count && i < cells.Count; i++)
            {
                if (!CanMarkColumn(cols[i].Key)) continue;
                var inkStrokes = _sheet.GetCellInk(QuantSheet.AsLong(student["id"]), cols[i].Key);
                if (inkStrokes is not null) DressInk(cells[i], inkStrokes);
            }

            // ★ 贴纸：逐格在角上叠一个小图标（常量列跳过）。
            for (var i = 0; i < cols.Count && i < cells.Count; i++)
            {
                if (!CanMarkColumn(cols[i].Key)) continue;
                var sticker = _sheet.GetCellSticker(QuantSheet.AsLong(student["id"]), cols[i].Key);
                if (sticker.Length > 0) DressSticker(cells[i], sticker, topLeft: false);
            }

            // 行与行之间：一条七彩渐变的细线（关掉七彩时就是一条普通细线）。
            // ★ 画在行自己的第 1 格里：它跟着这一行一起移动，横向滚动也跟着滚 ——
            //   与本来"直接加到 BodyHost"的外观完全一致，只是不会在行重排时掉队。
            //   最后一行之后不画，收口干净。
            if (rowIndex < _sheet.Students.Count - 1)
            {
                var rainbow = AppState.Current.Settings.RainbowRowLines;
                var line = new Border
                {
                    // 关掉"七彩分割线"后就是一条普通细线（1px，表格线的颜色）
                    Height = rainbow ? 2 : 1,
                    Width = widths.Sum(),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Background = rainbow ? RainbowRowLine : TableLine,
                    IsHitTestVisible = false,
                };
                Grid.SetRow(line, 1);
                grid.Children.Add(line);
            }

            // ★ 放在最后一步：行对象从头到尾没换过，只是行号变了 ——
            //   系统据此把这次位移播成平滑的移动动画。
            Grid.SetRow(grid, rowIndex);
        }

        // ★ 标记模式下每次重绘都要再收紧一次：RenderTable 会重建所有格子，
        //   新格子里那些内容控件默认是可命中的（−／＋、缘由按钮、列头小叉）。
        if (AnyMarkMode) LockCellContent();

        // ★ 搜索命中的整行加框：重绘把行里的子元素清空重建了，方框必须补回来 ——
        //   否则后台每几秒的版本比对（或计分引起名次变化）一重绘，老师搜出来的框就全没了。
        DressSearchFrames();
    }

    private JsonObject? FindColumn(string key)
    {
        if (_sheet is null) return null;
        foreach (var col in _sheet.Columns)
        {
            if (ClassQuant.ColumnKey(col) == key) return col;
        }
        return null;
    }

    // ============================================================
    //  拖动表头调整列顺序（除操作列外，所有列都能拖）
    // ------------------------------------------------------------
    //  视觉做法：
    //   · 被拖的那一列（表头 + 整列单元格）跟着指针走
    //   · 指针越过某一列的中心时，那一列就整列让开一个身位（表头 + 单元格一起动），
    //     所以看到的是"拖到谁附近，谁就自动变换位置"，而不是一条插入线
    //   · 松手后才真正改顺序并重绘 —— 拖动过程中不重绘，手势不会被打断
    //   · 拖到窗口左右边缘会自动横向滚动
    //  操作列（删除）不参与排序，永远钉在最后。
    // ============================================================
    private sealed class ColumnSlot
    {
        public int Index { get; init; }
        public string Key { get; init; } = "";
        public string Type { get; init; } = "";
        public Border Header { get; init; } = null!;
        public double Left { get; init; }
        public double Width { get; init; }
        public bool Draggable { get; init; }
        public double Center => Left + Width / 2;
    }

    private const double HeaderDragThreshold = 4;

    /// <summary>指针离左右边缘这么近（有效像素）就进入"自动滚动区"。</summary>
    private const double HeaderAutoScrollEdge = 44;

    /// <summary>
    /// 自动滚动的速度：**每秒**走多少有效像素。
    ///
    /// ★★ 2026-10 修（用户报"拖到特定位置会卡一下"）：这里原来叫 HeaderAutoScrollStep = 18，
    ///   含义是"**每一个指针事件**走 18 像素"，而拖动是直接挂在 PointerMoved 上的 ——
    ///   于是滚动速度完全取决于鼠标的回报率：125Hz 的鼠标约 2250 px/s，
    ///   1000Hz 的电竞鼠标就是 18000 px/s（快到失控），而且每个事件都要
    ///   真实滚动一次 + 触发 ViewChanged + Mirror() + 落点重算 ——
    ///   指针一进边缘区（贴左/贴右），UI 线程每秒要干几百遍这种重活，
    ///   表现就是"拖到那个位置就卡一下"。
    ///   改成"每秒多少像素"之后：速度与设备无关，而且一帧只推进一次（见 AutoScrollTick）。
    /// </summary>
    private const double HeaderAutoScrollSpeed = 900;

    private readonly List<ColumnSlot> _columnSlots = new();
    private readonly List<Border> _headerCells = new();
    private readonly List<List<Border>> _bodyCellsByColumn = new();

    // ============================================================
    //  标记（老师端逐格上色）
    // ============================================================

    /// <summary>是否处于「颜色标记」模式：整张表可选、但数据不可改，点格子上色。</summary>
    private bool _markMode;

    /// <summary>
    /// 是否处于「贴纸标记」模式：整张表可选、但数据不可改，点格子贴／揭一个小图标。
    /// ★ 与颜色标记**互斥**（同一时刻只会有一个是真），做法完全平行 ——
    ///   共用同一条聚光灯提示条、同一套"锁住格子内容"的机制（见 SetStickerMode）。
    /// </summary>
    private bool _stickerMode;

    /// <summary>
    /// 是否处于「手绘标记」模式（2026-10-15 新增）：整张表可选、但数据不可改，
    /// 点格子就在**那一格里**用笔写字 / 画圈（见 ShowInkPanel）。
    /// ★ 与颜色 / 贴纸标记**互斥**，做法完全平行 ——
    ///   共用同一条聚光灯提示条、同一套"锁住格子内容"的机制（见 SetInkMode）。
    /// </summary>
    private bool _inkMode;

    /// <summary>三种标记模式是否有任意一个开着（锁格子、聚光灯、重绘后收紧都以它为准）。</summary>
    private bool AnyMarkMode => _markMode || _stickerMode || _inkMode;

    /// <summary>当前打开的颜色面板（同一时刻只留一个）。</summary>
    private Microsoft.UI.Xaml.Controls.Primitives.Popup? _markPopup;

    /// <summary>当前打开的贴纸面板（与颜色面板同一时刻只会有一个）。</summary>
    private Microsoft.UI.Xaml.Controls.Primitives.Popup? _stickerPopup;

    /// <summary>当前打开的手绘面板（与上面两块同一时刻只会有一个）。</summary>
    private Microsoft.UI.Xaml.Controls.Primitives.Popup? _inkPopup;

    /// <summary>标记色 → 画笔。★ 用户自选的颜色没法从主题资源里取，只能按色值现造；
    /// 同一色值复用同一支刷子，免得每次重绘都新建对象。</summary>
    private readonly Dictionary<string, SolidColorBrush> _markBrushes = new();

    /// <summary>
    /// 取色面板里的候选颜色：6 列 × 2 行 = 12 色。
    /// ★ 清一色浅色系 —— 标记是给格子**打底**用的，底色太深会把格子里的数字盖住。
    /// </summary>
    private static readonly (string Hex, string Name)[] MarkPalette =
    {
        ("#FFF2B2", "浅黄"), ("#FFD966", "黄"), ("#F8CBAD", "浅橙"), ("#FFB3B3", "浅红"),
        ("#F4B6D7", "粉"), ("#D9C2F0", "紫"),
        ("#C5DFF8", "浅蓝"), ("#9FD5E8", "青"), ("#C6E7C8", "浅绿"), ("#D9D9D9", "灰"),
        ("#E6CCB2", "棕"), ("#FFFFFF", "白"),
    };

    /// <summary>
    /// 正在闪烁的"选中框"动画。
    /// ★ 留着引用是为了关面板时能**停掉它**：这是个 Forever 循环的动画，
    ///   不停的话会一直占着合成资源，框也会赖在画布上继续闪。
    /// </summary>
    private Storyboard? _markBlinkStoryboard;

    private List<int> _dragWidths = new();

    private Border? _dragCell;
    private uint _dragPointerId;
    private double _dragStartX;
    private bool _dragActive;
    private bool _dragMoved;
    private int _dragFrom = -1;
    private int _dragTo = -1;

    /// <summary>最近一次指针位置（表头内容坐标系）—— 拖动更新按**帧**处理，见 OnDragFrame。</summary>
    private double _pendingDragX;

    /// <summary>最近一次指针位置（视口坐标系）—— 判断"是不是贴着左右边缘"要用它。</summary>
    private double _pendingViewportX;

    /// <summary>渲染帧回调是否已经挂上（一场拖动只挂一次、只摘一次，见 HookDragFrame）。</summary>
    private bool _dragFrameHooked;

    /// <summary>自动滚动上一帧的时刻（毫秒），用来按**时间**推进而不是按事件次数。</summary>
    private long _lastAutoScrollTicks;

    // ---- ApplySlotPreview 的复用缓冲 ----
    //   ★ 每越过一列的中心就会调用一次；原来每次都 new 一个 List + 两个 double[]，
    //     一次拖动下来要分配几十次数组 —— 全是垃圾，最后以一次 GC 的形式还回来
    //     （那一下就长这样："卡一下"）。改成复用同一组缓冲，热路径零分配。
    private readonly List<int> _previewOrder = new();
    private double[] _previewOldLeft = Array.Empty<double>();
    private double[] _previewNewLeft = Array.Empty<double>();

    /// <summary>刚拖完的那一次要压掉紧随其后的单击，否则一松手就弹出改名菜单。</summary>
    private bool _suppressHeaderTap;

    /// <summary>
    /// 列相关对话框是否开着。
    ///
    /// ★ 为什么必须有这道闸：点列头右上角的小叉时，事件仍有可能冒泡到列头，
    ///   于是"删除确认"和"列菜单"会同时想弹出来；而 WinUI 同一时刻只允许
    ///   存在一个 ContentDialog，第二个会直接抛异常。宁可不响应，也不能崩。
    /// </summary>
    private bool _columnDialogOpen;

    private void OnHeaderTapped(string columnKey)
    {
        if (_suppressHeaderTap)
        {
            _suppressHeaderTap = false;
            return;
        }

        // 任何列都能打开菜单（自定义列多了个"重命名"）
        _ = OpenColumnMenuAsync(columnKey);
    }

    private void HeaderDrag_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border cell) return;

        // 按在列头右上角那个小叉上时，不要开始拖列 —— 那是"删除"按钮
        if (e.OriginalSource is DependencyObject source && IsInsideButton(source)) return;

        ColumnSlot? slot = null;
        foreach (var candidate in _columnSlots)
        {
            if (!ReferenceEquals(candidate.Header, cell)) continue;
            slot = candidate;
            break;
        }
        if (slot is null || !slot.Draggable) return;

        // ★ 先清掉上一次拖动留下的"抑制标记"：
        //   拖完那次如果系统没有再发 Tapped，标记会一直挂着，
        //   下一次单击就会第一次点不动（需要点两下）。在这里清最稳。
        _suppressHeaderTap = false;

        _dragCell = cell;
        _dragFrom = slot.Index;
        _dragTo = slot.Index;
        _dragStartX = e.GetCurrentPoint(HeaderGrid).Position.X;
        _dragPointerId = e.Pointer.PointerId;
        _dragActive = false;
        _dragMoved = false;

        cell.CapturePointer(e.Pointer);
    }

    private void HeaderDrag_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragCell is null || e.Pointer.PointerId != _dragPointerId) return;

        var x = e.GetCurrentPoint(HeaderGrid).Position.X;
        var dx = x - _dragStartX;

        if (!_dragActive)
        {
            if (Math.Abs(dx) < HeaderDragThreshold) return;
            _dragActive = true;
            _dragMoved = true;
        }

        // ★ 指针事件在 1000Hz 鼠标上每秒能来几百次，而每次都要挪动整列
        //   几十上百个单元格 —— 照单全收会把 UI 线程打满，表现就是"拖动卡顿"。
        //   这里只记下最新位置，合并到每个渲染帧处理一次（见 OnDragFrame）：
        //   手感一样跟手，实际工作量降到 1/10 以下。
        _pendingDragX = x;
        _pendingViewportX = e.GetCurrentPoint(BodyScroll).Position.X;

        HookDragFrame();
    }

    /// <summary>
    /// 把拖动更新挂到渲染帧上（一场拖动只挂一次）。
    ///
    /// ★★ 2026-10 修（用户报"拖到特定位置会卡一下"）：这里原来是"每来一个指针事件
    ///   就挂一次 CompositionTarget.Rendering、回调里再摘掉"——每个事件都要加一次
    ///   事件订阅 + 一次解除订阅，而且**自动滚动是挂在指针事件里的**，
    ///   鼠标不动就完全停住。现在改成整场拖动只挂一次帧回调，
    ///   拖动更新与边缘自动滚动都由帧回调按**时间**推进（见 AutoScrollTick）。
    /// </summary>
    private void HookDragFrame()
    {
        if (_dragFrameHooked) return;
        _dragFrameHooked = true;
        _lastAutoScrollTicks = 0;
        CompositionTarget.Rendering += OnDragFrame;
    }

    /// <summary>摘掉帧回调（一场拖动只摘一次，见 EndHeaderDrag）。</summary>
    private void UnhookDragFrame()
    {
        if (!_dragFrameHooked) return;
        _dragFrameHooked = false;
        CompositionTarget.Rendering -= OnDragFrame;
        _lastAutoScrollTicks = 0;
        _pendingViewportX = 0;
    }

    /// <summary>每渲染帧只处理一次：挪被拖的列 → 重算落点 → 推进边缘自动滚动。</summary>
    private void OnDragFrame(object? sender, object e)
    {
        // 手势可能在帧与帧之间就结束了（拖到表格边缘时尤其容易发生）
        if (!_dragActive || _dragCell is null)
        {
            UnhookDragFrame();
            return;
        }

        ShiftColumn(_dragFrom, _pendingDragX - _dragStartX);
        UpdateDragTarget(_pendingDragX);
        AutoScrollTick();
    }

    private void HeaderDrag_Released(object sender, PointerRoutedEventArgs e)
    {
        if (_dragCell is null || e.Pointer.PointerId != _dragPointerId) return;

        var moved = _dragMoved;
        var from = _dragFrom;
        var to = _dragTo;
        EndHeaderDrag();

        if (!moved) return;      // 没移动过 = 单击，交给 Tapped 开菜单

        _suppressHeaderTap = true;
        ApplyColumnDrag(from, to);
    }

    private void EndHeaderDrag()
    {
        // ★ 先摘帧回调：不然手势结束后它还每帧跑一次（空转 + 抓着已释放的对象）
        UnhookDragFrame();

        var cell = _dragCell;
        _dragCell = null;        // 先置空：ReleasePointerCaptures 会回调 CaptureLost，避免重入

        if (cell is not null)
        {
            cell.RenderTransform = null;
            try { cell.ReleasePointerCaptures(); } catch { }
        }

        // 手势结束：所有临时位移清零（让过位的列回到原位，被拖的列回原槽）
        for (var i = 0; i < _dragWidths.Count; i++) ShiftColumn(i, 0);

        _dragActive = false;
        _dragMoved = false;
        _dragFrom = -1;
        _dragTo = -1;
    }

    /// <summary>
    /// 整列平移 dx。
    ///
    /// ★ 复用已有的 TranslateTransform 而不是每次 new 一个：
    ///   拖动时每帧都会调用它，一个班几十行 × 十几列，新建对象会拖成掉帧。
    ///
    /// ★★ 2026-10 修（用户报"拖到特定位置会卡一下"）：这里原来走的是一个
    ///   `IEnumerable&lt;UIElement&gt; ColumnElements(index)` —— C# 的 yield 迭代器
    ///   **每次调用都要 new 一个状态机对象**。拖动时每帧都要对每一列调一次 ShiftColumn，
    ///   十几列 × 每帧 = 每秒钟上千次分配，攒够一次 GC 就正好是用户看到的"卡一下"。
    ///   这里改成直接遍历两个集合，热路径不再产生任何分配。
    /// </summary>
    private void ShiftColumn(int index, double dx)
    {
        if (index < 0) return;

        // 表头（被拖的那一列就在这儿）
        if (index < _headerCells.Count) ApplyShift(_headerCells[index], dx);

        // 这一列的所有单元格
        if (index >= _bodyCellsByColumn.Count) return;
        var cells = _bodyCellsByColumn[index];
        for (var i = 0; i < cells.Count; i++) ApplyShift(cells[i], dx);
    }

    /// <summary>把一个元素平移到 dx（能复用 Transform 就复用，值没变就不写）。</summary>
    private static void ApplyShift(UIElement element, double dx)
    {
        if (element.RenderTransform is TranslateTransform transform)
        {
            // 位置没变就别写：写入即使值相同也会触发一次视觉更新
            if (Math.Abs(transform.X - dx) < 0.01) return;
            transform.X = dx;
        }
        else
        {
            element.RenderTransform = new TranslateTransform { X = dx };
        }
    }

    /// <summary>
    /// 落点 = "排除自己之后，有多少列的中心点在指针左边"，也就是插入位置的下标。
    /// 用中心点判定 = 指针过了一半才换位；一换位就让其它列滑动让开。
    /// </summary>
    private void UpdateDragTarget(double pointerX)
    {
        if (_columnSlots.Count < 2) return;

        var boundary = 0;
        foreach (var slot in _columnSlots)
        {
            if (slot.Index == _dragFrom) continue;
            if (slot.Center < pointerX) boundary++;
        }

        if (boundary == _dragTo) return;
        _dragTo = boundary;
        ApplySlotPreview();
    }

    /// <summary>
    /// 按"把第 _dragFrom 列插到第 _dragTo 位"算出新布局里每一列的左边界，
    /// 差值就是它要滑动的距离；被拖的那一列不动（它由指针控制）。
    ///
    /// ★★ 2026-10 修（用户报"拖到特定位置会卡一下"）：这里原来每次都
    ///   `new List&lt;int&gt;` + 两个 `new double[count]`。指针每越过一列中心就会调用一次，
    ///   一次拖动下来要分配几十次数组 —— 全是垃圾，最后以一次 GC 的形式还回来
    ///   （那一下就长这样："卡一下"）。改成复用三个缓冲，热路径零分配。
    /// </summary>
    private void ApplySlotPreview()
    {
        var count = _dragWidths.Count;
        if (count == 0 || _dragFrom < 0 || _dragTo < 0) return;

        var order = _previewOrder;
        order.Clear();
        for (var i = 0; i < count; i++) order.Add(i);
        order.RemoveAt(_dragFrom);
        order.Insert(Math.Clamp(_dragTo, 0, order.Count), _dragFrom);

        // 缓冲不够长才重开（列数变了），否则一直复用
        if (_previewOldLeft.Length < count) _previewOldLeft = new double[count];
        if (_previewNewLeft.Length < count) _previewNewLeft = new double[count];
        var oldLeft = _previewOldLeft;
        var newLeft = _previewNewLeft;

        var acc = 0d;
        for (var i = 0; i < count; i++) { oldLeft[i] = acc; acc += _dragWidths[i]; }

        acc = 0;
        foreach (var index in order)
        {
            newLeft[index] = acc;
            acc += _dragWidths[index];
        }

        for (var i = 0; i < count; i++)
        {
            if (i == _dragFrom) continue;
            // 其它列整列平移一格 —— 看起来就是"被拖的列插进来，它们自动让位"
            ShiftColumn(i, newLeft[i] - oldLeft[i]);
        }
    }

    /// <summary>
    /// 边缘自动滚动：指针贴住表格左/右边缘时，让表体自己滚，把还看不见的列"送"进视口。
    ///
    /// ★★ 2026-10 修（用户报"拖到特定位置会卡一下"）：这原来是一个
    ///   挂在 PointerMoved 上的函数，步长写死"每个事件 18 像素"（HeaderAutoScrollStep）。
    ///   于是：① 滚动速度完全取决于鼠标回报率（1000Hz 鼠标快到失控）；
    ///   ② 每个指针事件都要真实滚一次 + 触发 ViewChanged + Mirror() + 落点重算；
    ///   ③ 反过来，鼠标停着不动就**完全不滚**（指针事件不再来）。
    ///   现在改成按**时间**推进：由帧回调每帧调一次，用两帧之间的真实间隔（毫秒）
    ///   换算位移（HeaderAutoScrollSpeed = 每秒多少像素），速度与设备无关，
    ///   鼠标停住也照样继续滚。边缘 44px 内还做了线性加速：越贴边滚得越快。
    /// </summary>
    private void AutoScrollTick()
    {
        var viewport = BodyScroll.ViewportWidth;
        if (viewport <= 0) return;

        var x = _pendingViewportX;
        double speed;
        if (x < HeaderAutoScrollEdge)
        {
            // 深度 0（正好在边缘）→ 满速；越往里越慢，离开边缘区立刻停
            var depth = (HeaderAutoScrollEdge - Math.Max(0, x)) / HeaderAutoScrollEdge;
            speed = -HeaderAutoScrollSpeed * Math.Clamp(depth, 0.2, 1);
        }
        else if (x > viewport - HeaderAutoScrollEdge)
        {
            var depth = (HeaderAutoScrollEdge - Math.Max(0, viewport - x)) / HeaderAutoScrollEdge;
            speed = HeaderAutoScrollSpeed * Math.Clamp(depth, 0.2, 1);
        }
        else
        {
            // 回到中间区：清零时刻，下次再进边缘区重新起算
            _lastAutoScrollTicks = 0;
            return;
        }

        var now = Environment.TickCount64;
        if (_lastAutoScrollTicks == 0)
        {
            // 刚进边缘区的第一帧只记时刻，不滚（否则第一次会跳一大步）
            _lastAutoScrollTicks = now;
            return;
        }

        var dt = (now - _lastAutoScrollTicks) / 1000.0;
        _lastAutoScrollTicks = now;
        if (dt <= 0) return;

        // 掉帧/卡顿之后 dt 会很大，别让画面"唰"地一次跳很远；最多按 50ms 算
        if (dt > 0.05) dt = 0.05;

        var oldOffset = BodyScroll.HorizontalOffset;
        var target = oldOffset + speed * dt;
        if (target < 0) target = 0;
        var max = BodyScroll.ScrollableWidth;
        if (max > 0 && target > max) target = max;
        if (Math.Abs(target - oldOffset) < 0.5) return;

        // 驱动 BodyScroll：表头由 Mirror() 跟着一起滚，两者不会错位
        BodyScroll.ChangeView(target, null, null, true);

        // ★ 表头内容是跟着一起滚的，所以指针在"表头内容坐标系"里的位置
        //   也平移了同样的距离。不补这一笔，落点判定与被拖列的跟手都会落后于滚动
        //   （原来的做法是靠下一个指针事件重新取一次坐标，现在一帧才更新一次，
        //     必须自己把这笔账算上）。
        _pendingDragX += target - oldOffset;
        UpdateDragTarget(_pendingDragX);
    }

    private async void ApplyColumnDrag(int from, int to)
    {
        if (_sheet is null) return;
        if (from < 0 || to < 0 || from == to) return;
        if (from >= _columnSlots.Count) return;

        // 全部可见列的下标先整体重排一次，再按新顺序取 key
        var order = new List<int>();
        for (var i = 0; i < _columnSlots.Count; i++) order.Add(i);
        order.RemoveAt(from);
        order.Insert(Math.Clamp(to, 0, order.Count), from);

        var keys = new List<string>();
        foreach (var index in order)
        {
            if (index < 0 || index >= _columnSlots.Count) continue;
            var key = _columnSlots[index].Key;
            if (key.Length == 0) continue;
            if (!keys.Contains(key)) keys.Add(key);
        }

        // ① 整表列顺序 —— 用户眼睛看到的这一排列
        _viewOrder = keys;

        // ② 自定义列在数据里的顺序跟着走：导出与老逻辑都按它来
        var customKeys = _sheet.ColumnKeys();
        var customOrder = keys.Where(customKeys.Contains).ToList();
        _sheet.ApplyColumnOrder(customOrder);
        _colOrder = _sheet.ColumnKeys();

        // ★★ 松手后**不再整表重建**（那是"松手卡一下"的根因）：
        //   拖动只是换列的位置，每格内容都没变。这里按最终可见顺序就地重排
        //   现有元素，代价只与列数有关、与行数无关。
        //   最终顺序以 VisibleColumns() 为准（它会把「缘由」列移回最右），
        //   所以先把可见列按 key 映射回旧下标，再交给就地重排。
        var keyToOld = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < _columnSlots.Count; i++) keyToOld[_columnSlots[i].Key] = i;

        var finalOrder = new List<int>();
        foreach (var c in VisibleColumns())
        {
            if (keyToOld.TryGetValue(c.Key, out var oldIndex)) finalOrder.Add(oldIndex);
        }

        if (finalOrder.Count == _columnSlots.Count)
        {
            ApplyColumnOrderInPlace(finalOrder);
        }
        else
        {
            // 结构对不上（极少见）时退回整表重绘，保证结果一定正确
            RenderTable();
        }

        MarkDirty();
        await PersistOrderAsync();
    }

    /// <summary>
    /// 松手后把现有元素按新列顺序就地重排 —— **不重建任何格子**。
    ///
    /// ★ 拖动只是把列换个位置，每格的内容（文字、−/＋ 按钮、标记、搜索框）
    ///   一个都没变。走 RenderTable() 会把几十行 × 十几列全部重新造一遍，
    ///   松手那一下就会明显卡顿。这里只改 Grid.Column / ColumnDefinitions
    ///   和几个索引表，代价与列数成正比、与行数无关。
    /// </summary>
    /// <param name="order">order[新位置] = 旧位置。</param>
    private void ApplyColumnOrderInPlace(List<int> order)
    {
        if (order.Count == 0) return;

        var oldHeaders = _headerCells.ToList();
        var oldSlots = _columnSlots.ToList();
        var oldBodyByColumn = _bodyCellsByColumn.ToList();
        var oldWidths = _dragWidths.ToList();

        // ---- 表头 + 列槽 ----
        HeaderGrid.ColumnDefinitions.Clear();
        _headerCells.Clear();
        _columnSlots.Clear();
        _dragWidths = new List<int>(order.Count);

        var left = 0d;
        for (var newPos = 0; newPos < order.Count; newPos++)
        {
            var oldPos = order[newPos];
            var width = oldPos < oldWidths.Count ? oldWidths[oldPos] : 0;

            HeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });

            if (oldPos < oldHeaders.Count)
            {
                var header = oldHeaders[oldPos];
                Grid.SetColumn(header, newPos);
                _headerCells.Add(header);
            }

            if (oldPos < oldSlots.Count)
            {
                var slot = oldSlots[oldPos];
                _columnSlots.Add(new ColumnSlot
                {
                    Index = newPos,
                    Key = slot.Key,
                    Type = slot.Type,
                    Header = slot.Header,
                    Left = left,
                    Width = width,
                    Draggable = slot.Draggable,
                });
            }

            _dragWidths.Add(width);
            left += width;
        }

        // ---- 表体：每一行只改列定义与 Grid.Column，不动格子内容 ----
        //
        // ★ 不能从 grid.Children 里"猜"哪些是数据格：行里除了数据格，
        //   还有行末分割线（Grid.Row == 1）和**搜索高亮框**（Grid.Row == 0，
        //   ColumnSpan = 整行）。按 Row == 0 过滤会把搜索框也当成数据格，
        //   导致该行"格子数对不上"而整行跳过重排 —— 列就错位了。
        //   直接从 _bodyCellsByColumn（列 → 该列所有行的格子）里取最可靠。
        if (_sheet is null) return;
        for (var rowIndex = 0; rowIndex < _sheet.Students.Count; rowIndex++)
        {
            var id = QuantSheet.AsLong(_sheet.Students[rowIndex]["id"]);
            if (!_rowViews.TryGetValue(id, out var grid)) continue;

            grid.ColumnDefinitions.Clear();
            for (var newPos = 0; newPos < order.Count; newPos++)
            {
                var oldPos = order[newPos];
                var width = oldPos < oldWidths.Count ? oldWidths[oldPos] : 0;
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });

                if (oldPos < oldBodyByColumn.Count && rowIndex < oldBodyByColumn[oldPos].Count)
                {
                    Grid.SetColumn(oldBodyByColumn[oldPos][rowIndex], newPos);
                }
            }
        }

        // ---- 拖动用的"列 → 该列所有格子"索引也跟着换 ----
        _bodyCellsByColumn.Clear();
        for (var newPos = 0; newPos < order.Count; newPos++)
        {
            var oldPos = order[newPos];
            _bodyCellsByColumn.Add(oldPos < oldBodyByColumn.Count
                ? oldBodyByColumn[oldPos]
                : new List<Border>());
        }
    }
    // ============================================================
    //  常量列的「−／＋」快速加减
    // ------------------------------------------------------------
    //  凡是"能加减数字的列"都有按钮：
    //    · 常量列里的「日常」
    //    · 自定义考核项里的计分列（以后新加的也一样，标签不以「*」开头的那些）
    //  学号 / 姓名 / 宿舍 与「*」开头的文本列是纯文本，没有按钮（仍可直接输入）；
    //  总分 / 排名是算出来的，也没有。
    //  每一格都是：左边「−」、中间数值、右边「＋」，点一下变 QuickStep 分。
    //
    //  ★ 三处细节都是有意的：
    //    ① 有按钮的列**不再支持点击编辑** —— 分数只靠两个按钮变，
    //       免得手一抖点到数字就把分数改成别的值；
    //    ② 一格里不是数字时按钮变灰（悬停有提示）—— 宁可点不动，
    //       也不能把「高一」这种内容覆盖成 1 分；
    //    ③ 可以减成负数：扣分超过得分的学生就该是负分，不设下限。
    // ============================================================
    private const double QuickStep = 1;

    /// <summary>列头右上角小叉的颜色：低调一点，不抢列名。</summary>
    private static readonly SolidColorBrush HeaderCloseBrush =
        ThemeBrush("HyTextTertiaryBrush", 0xFF, 0x8A, 0x8A, 0x8A);

    /// <summary>整行标红时的底色（主题里的浅红，深浅色主题各有一套）。</summary>
    private static readonly SolidColorBrush RowAlertBrush =
        ThemeBrush("HyErrorSoftBrush", 0xFF, 0xFD, 0xE7, 0xE9);

    /// <summary>
    /// 列头右上角那个小叉（点它 = 删除这一列）。
    ///
    /// ★ 用系统图标字形（原生 IconElement），不再自己拼矩形 + 旋转：
    ///   字形由系统按当前 DPI 渲染，没有像素级毛边，而且天生居中、跟前景色走。
    /// </summary>
    private static IconElement BuildCloseGlyph(SolidColorBrush tint)
    {
        return new FontIcon
        {
            Glyph = "\uE711",                  // Segoe Fluent Icons: Cancel（小叉）
            FontSize = 10,
            Foreground = tint,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    /// <summary>
    /// 列头内容：中间是列名，右上角一个小叉（叉 = 删除这一列，会先让你确认）。
    /// ★ 叉按钮必须挡住指针事件，否则按下去会顺带启动"拖动这一列"。
    /// </summary>
    private FrameworkElement BuildHeaderContent((string Key, string Label, string Type, int Width) col)
    {
        var grid = new Grid();

        var label = MakeText(col.Label, header: true, center: true);
        // ★ 学生端不画那个小叉，也就不需要给它让位置
        label.Margin = StudentMode ? new Thickness(0) : new Thickness(0, 0, 14, 0);
        grid.Children.Add(label);

        // ★ 学生端**不生成**"删除这一列"的小叉：
        //   常量列（学号/姓名/宿舍/日常/缘由）和考核项都不该由学生删掉。
        //   这里以前只判了"是不是操作列"，于是学生端虽然禁了列头菜单和拖动，
        //   小叉却照样画出来、照样点得动 —— 学生还是能把列删掉。
        if (!StudentMode)
        {
            var close = new Button
            {
                Content = BuildCloseGlyph(HeaderCloseBrush),
                Width = 18,
                Height = 18,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(9),
                Background = Clear,
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(close, "删除这一列");

            var captured = col.Key;
            close.Click += (_, _) => _ = DeleteColumnFromHeaderAsync(captured);

            grid.Children.Add(close);
        }

        return grid;
    }

    /// <summary>这个点击是不是落在某个按钮里（按钮自己的点按不该被当成"点这一格/这一列"）。</summary>
    private static bool IsInsideButton(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is Button) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    /// <summary>
    /// 单元格里加减分按钮上的"加"或"减"。
    ///
    /// ★ 用系统图标字形（原生 IconElement）：
    ///   Add = U+E710、Remove = U+E738，这两个字形在按钮里本身就是视觉居中的，
    ///   比自己拿矩形拼更稳 —— 手画的图形在非整数缩放的高分屏上会有毛边。
    /// </summary>
    private static IconElement BuildGlyph(bool plus, SolidColorBrush tint)
    {
        return new FontIcon
        {
            Glyph = plus ? "\uE710" : "\uE738",   // Segoe Fluent Icons: Add / Remove
            // ★ 字形跟着按钮尺寸走：学生面板的圆按钮放大到 46，字形也要跟着变大，
            //   否则会变成一个"大圆里一个小加号"。
            FontSize = StudentMode ? 20 : 14,
            Foreground = tint,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    /// <summary>值里开头的那个数字（"103 班" → 103）。</summary>
    private static readonly Regex LeadingNumber =
        new(@"^[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?", RegexOptions.Compiled);

    /// <summary>
    /// 把这一格的值加减一点，结果放进 result。返回 false 表示"这一格不能加减"。
    ///
    /// ★ 三种情形分开处理，为的是**绝不改坏内容**：
    ///   ① 数值格（日常这种）        → 直接算
    ///   ② 整格就是数字的文本格      → 也算
    ///   ③ "103 班" 这种数字+文字    → 只替换数字那一节，文字原样保留（→ "104 班"）
    ///   取不到数字（如"高一"）→ false，按钮会变灰。
    /// ★ 可以减成负数：扣分超过得分的学生就是负分（真实用法，不设下限）。
    /// </summary>
    internal static bool TryStepValue(JsonNode? node, double delta, out JsonNode? result)
    {
        result = null;

        // ① 本身就是数字节点
        if (node is JsonValue direct && direct.TryGetValue<double>(out var number))
        {
            return Stepped(number, delta, out result);
        }

        var text = node is null ? "" : QuantSheet.AsString(node);

        // 空格子按 0 起算，于是「＋」能把它变成 1
        if (text.Trim().Length == 0)
        {
            return Stepped(0, delta, out result);
        }

        var match = LeadingNumber.Match(text);
        if (!match.Success) return false;
        if (!double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        var stepped = parsed + delta;
        if (Math.Abs(stepped - parsed) < 1e-9) return false;   // 没有变化就不动

        var replacement = NumberText(stepped);

        // 原数字带前导零（"003班"）时保留宽度，免得写出来像"4班"这种换了内容的样子
        var digits = match.Value.TrimStart('+', '-');
        if (digits.Length > 1 && digits[0] == '0'
            && stepped == Math.Floor(stepped) && stepped >= 0
            && replacement.Length < digits.Length)
        {
            replacement = replacement.PadLeft(digits.Length, '0');
        }

        result = match.Length == text.Length
            ? JsonValue.Create(stepped)                        // ② 整格就是数字
            : JsonValue.Create(text.Substring(0, match.Index) + replacement
                               + text.Substring(match.Index + match.Length));   // ③ 保留文字
        return true;
    }

    /// <summary>
    /// 加减之后确实变了才算成功。
    /// ★ 没有变化时返回 false：不会白白触发一次保存，按钮也不会亮着骗人。
    /// </summary>
    private static bool Stepped(double current, double delta, out JsonNode? result)
    {
        var next = current + delta;
        if (Math.Abs(next - current) < 1e-9)
        {
            result = null;
            return false;
        }
        result = JsonValue.Create(next);
        return true;
    }

    /// <summary>写回 JSON 用的数字文本（整数不带小数点）。</summary>
    private static string NumberText(double value) =>
        value == Math.Floor(value) && Math.Abs(value) < 1e15
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>
    /// 这一列要不要带「−／＋」按钮。
    ///
    /// ★ 一句话规则：**能加减数字的列才有按钮**。
    ///   · 常量列：只有「日常」是数值列（学号/姓名/宿舍 是文本，加减没有意义）；
    ///   · 自定义考核项（含以后新加的）：标签以「*」开头的是文本列，
    ///     其余都是计分列 → 有按钮；
    ///   · 总分 / 排名 / 操作列：找得到才怪，自然没有按钮。
    ///
    /// ★ 文本列刻意不给按钮：它们的格子若关了"点击编辑"就再也填不进内容，
    ///   而按钮对一个文字格又毫无用处。
    /// </summary>
    /// <summary>这个 key 是不是常量列（学号/姓名/宿舍/日常/缘由）。</summary>
    private static bool IsFixedColumnKey(string key)
    {
        foreach (var col in ClassQuant.FixedColumns)
        {
            if (col.Key == key) return true;
        }
        return false;
    }

    /// <summary>
    /// 这一列能不能做颜色 / 贴纸 / 手绘标记。
    /// ★ 常量列（学号、姓名、宿舍、日常、缘由）一律不能标记；宿舍视图本身也不进标记。
    /// </summary>
    private static bool CanMarkColumn(string key) =>
        !string.IsNullOrEmpty(key) && !IsFixedColumnKey(key);

    private bool HasQuickAdjust(string key)
    {
        foreach (var col in ClassQuant.FixedColumns)
        {
            if (col.Key != key) continue;
            return col.Type == "number";
        }

        var custom = FindColumn(key);
        return custom is not null && !ClassQuant.IsTextColumn(custom);
    }

    /// <summary>
    /// 这一列是不是"纯文本列"。
    ///
    /// ★ 两个来源缺一不可：
    ///     ① 常量列里 type == "text" 的（学号 / 姓名 / 宿舍）
    ///     ② 自定义列里标签以「*」开头的
    ///   以前只认了 ②，于是 学号/姓名/宿舍 的编辑走进了"数字清洗"分支：
    ///   把非数字字符全剥掉 → 输入"张三"变成空串 → 存成 0。
    ///   中文名字存不进去，根因就在这里。
    /// </summary>
    private bool IsTextColumn(string key, string type)
    {
        if (type == "text") return true;
        return type == ClassQuant.CustomType && ClassQuant.IsTextColumn(FindColumn(key));
    }

    /// <summary>
    /// 学生端**必须锁定**的常量列：学号 / 姓名 / 宿舍。
    ///
    /// ★ 这是一条明确的规则（不是"文本列一概只读"的副作用）：
    ///   这三个是学生身份字段，只能由班主任维护；学生端哪怕走任何编辑路径
    ///   （行内点格子、编辑窗口里的文本框）都改不了它们。
    ///   日常 / 缘由 / 自定义考核项不在此列 —— 学生该做的加减分、写缘由照常。
    /// </summary>
    private static bool StudentLockedKey(string key) =>
        key is "no" or "name" or "dorm";

    /// <summary>
    /// 生成一格的内容。表格重绘与"只刷新一格"都走这里，
    /// 两处判断不可能再出现不一致。
    /// </summary>
    private UIElement BuildCellContent(JsonObject student, string key, string type, bool isTextCol)
    {
        // 「缘由」列：格子里放一个按钮，点了写缘由（班主任还能顺便写评价）。
        // ★ 学生面板同样保留这个按钮：学生也能设置缘由（两端互通）。
        //   评价 / 评价等级 / 整行标红仍然只有班主任能写 —— 那是窗口里分开控制的，
        //   见 ShowStudentDetailAsync。
        if (type == "reason")
        {
            return BuildReasonButton(student);
        }

        if (HasQuickAdjust(key))
        {
            return BuildQuickAdjustCell(student, key, isTextCol);
        }

        var text = MakeText(QuantSheet.Cell(student, key), center: !isTextCol);
        if (!isTextCol) text.HorizontalAlignment = HorizontalAlignment.Center;
        return text;
    }

    /// <summary>
    /// 「缘由」列里的小按钮。按钮上的字跟着内容走：
    ///   没写 → 「填写」；写了缘由 → 显示缘由开头几个字；写了评价 → 「已评价」；
    ///   整行标红 → 「⚠ 查看」并变红。
    /// 点它弹出这个学生的详情，老师在里面写缘由、写评价。
    /// </summary>
    private Button BuildReasonButton(JsonObject student)
    {
        var flagged = ClassQuant.IsRowFlagged(student);
        var reason = QuantSheet.AsString(student[ClassQuant.KeyReason]).Trim();
        var comment = QuantSheet.AsString(student[ClassQuant.KeyComment]).Trim();

        var text = flagged ? "⚠ 查看"
                 : reason.Length > 0 ? Shorten(reason)
                 : comment.Length > 0 ? "已评价"
                 : "填写";

        var brush = flagged ? MinusBrush : HeaderCloseBrush;

        var button = new Button
        {
            Content = text,
            FontSize = 13,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(10, 2, 10, 2),
            CornerRadius = new CornerRadius(6),
            Background = Clear,
            BorderThickness = new Thickness(1),
            BorderBrush = brush,
            Foreground = brush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(button,
            flagged ? "这一行已标红，点开可以查看或修改" : "填写缘由与评价");

        button.Click += (_, _) => _ = ShowStudentDetailAsync(student, focusWriting: true);
        return button;
    }

    private static string Shorten(string text, int max = 6) =>
        text.Length <= max ? text : text.Substring(0, max) + "…";

    /// <summary>常量列的格子内容：− 数值 ＋。</summary>
    private UIElement BuildQuickAdjustCell(JsonObject student, string colKey, bool isTextCol)
    {
        // 两个按钮各自判断能不能点：已经到 0 时「−」自然变灰
        var canSub = TryStepValue(student[colKey], -QuickStep, out _);
        var canAdd = TryStepValue(student[colKey], QuickStep, out _);
        var noNumber = "这一格里没有可加减的数字（点中间的数值可以直接输入）";

        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var minus = BuildMinusButton(canSub, canSub ? "减 " + QuickStep + " 分" : noNumber);
        minus.Click += (_, _) => StepCellValue(student, colKey, -QuickStep);

        var plus = BuildPlusButton(canAdd, canAdd ? "加 " + QuickStep + " 分" : noNumber);
        plus.Click += (_, _) => StepCellValue(student, colKey, QuickStep);

        var text = MakeText(QuantSheet.Cell(student, colKey), center: !isTextCol);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.VerticalAlignment = VerticalAlignment.Center;

        Grid.SetColumn(minus, 0);
        Grid.SetColumn(text, 1);
        Grid.SetColumn(plus, 2);
        grid.Children.Add(minus);
        grid.Children.Add(text);
        grid.Children.Add(plus);
        return grid;
    }

    /// <summary>减分按钮的色调：红（扣分直觉上就是红的）。</summary>
    private static readonly SolidColorBrush MinusBrush =
        ThemeBrush("HyErrorBrush", 0xFF, 0xC4, 0x2B, 0x1C);

    /// <summary>加分按钮的色调：绿。</summary>
    private static readonly SolidColorBrush PlusBrush =
        ThemeBrush("HySuccessBrush", 0xFF, 0x10, 0x7C, 0x41);

    /// <summary>
    /// 圆形加减按钮：正圆 + 居中画出来的几何字形。
    /// 减分红、加分绿（取主题里的语义色，深色主题下会自动换成亮一档的版本）。
    /// </summary>
    /// <summary>
    /// 单元格里"−／＋"那两个圆按钮的直径。
    ///
    /// ★ 学生面板跑在教室一体机上（**触摸**操作）：32 太小、按不准，放大到 46；
    ///   班主任面板用鼠标、表格信息密度也要高一些，保持原来的 32 不变。
    /// ★ 放大是安全的：表格列宽是按视口比例撑满的（见 TableLayout.FitToWidth），
    ///   宽屏上一列足够放下两个 46 的圆；窗口窄到放不下时会出横向滚动条，不会挤坏。
    /// </summary>
    private static double StepButtonSize => StudentMode ? 46 : 32;

    private static Button BuildStepButton(bool plus, bool enabled, string tip, SolidColorBrush tint)
    {
        var button = new Button
        {
            Content = BuildGlyph(plus, tint),
            Width = StepButtonSize,
            Height = StepButtonSize,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            // 正方形配一半边长的圆角 = 正圆
            CornerRadius = new CornerRadius(StepButtonSize / 2),
            Background = Clear,
            BorderThickness = new Thickness(1.5),
            BorderBrush = tint,
            // ★ 显式声明内容居中：自己指定了尺寸与 Padding 之后，
            //   这一项才决定字形最终落在圆里的哪个位置。
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            // ★ 指定了前景/边框色后，模板自带的"禁用变灰"不再生效，
            //   所以用透明度表达"点不动"，否则灰按钮看着像能点。
            Opacity = enabled ? 1.0 : 0.35,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = enabled,
        };
        ToolTipService.SetToolTip(button, tip);
        return button;
    }

    private static Button BuildMinusButton(bool enabled, string tip) =>
        BuildStepButton(plus: false, enabled, tip, MinusBrush);

    private static Button BuildPlusButton(bool enabled, string tip) =>
        BuildStepButton(plus: true, enabled, tip, PlusBrush);

    /// <summary>
    /// 把这一格的分数加上/减去 QuickStep，然后重算总分并保存。
    ///
    /// ★ 返回"这一步是不是真的发生了"：编辑窗口要靠它判断该不该记一条缘由记录 ——
    ///   按钮点不动、或者格子里没有可加减的数字时，不能算一次加减分。
    /// </summary>
    private bool StepCellValue(JsonObject student, string colKey, double delta)
    {
        if (_sheet is null) return false;

        // 正在编辑别的格子时先收尾，免得把用户刚敲进去的值丢掉
        CommitPendingInlineEdit();

        // ★★ 记分面板锁上之后，**表格这一侧也一起锁**（2026-10 按用户要求）：
        //    锁存在 SheetSession（唯一写入者）上，两个入口读的是同一个开关。
        //    ★ 这里说一句给用户看，而不是"点了没反应、以为软件卡了"；
        //      真正的拦截在 ScoreWriter.Step（所有记分路径的唯一入口）。
        if (SheetSession.Locked)
        {
            ShowInfo(InfoBarSeverity.Informational,
                     "已锁定：请先在记分面板上解锁，再加减分。");
            return false;
        }

        // ★★ "记分"这件事本身搬去 Services/ScoreWriter 了（2026-10 第三阶段）：
        //   流水 / 学生端上报 / 待重放 / 重算总分名次 / 标脏 / 广播，全在那边，
        //   **只有一份实现** —— 所以下一步的悬浮栏「记分」在学生面板里
        //   （那时这一页根本不存在）也能记分，而且不会和这里互相覆盖。
        //   这一页只负责"我看到的这一格 / 这一张表怎么重画"。
        var step = ScoreWriter.Step(student, colKey, delta, ScoreItemLabel(colKey));
        if (!step.Ok) return false;

        // 总分与名次已经在 ScoreWriter 里重算过了，这里把"算出来的列"刷到界面上
        RefreshComputedColumns();
        UpdateSummary();

        // ★ 表格是按名次排的，所以名次一变、行的位置也要跟着变（见 SortByRank）。
        //   顺序真的动了才整表重绘 —— 那时行对象复用、只换行号，
        //   位移会被播成平滑的移动动画；
        //   如果只是分数变了而名次没动，仍然只刷这一格：既快，
        //   也不会把"刚刚按下的那个按钮"重建掉（连续点「＋」才不会落空）。
        // ★★ 按下就变（2026-10 按用户要求"所有数据实时同步、操作即变、不会有延迟"）：
        //    **这一格立刻刷**；名次变了也**不当场整表重绘** ——
        //    整表重绘要重建所有行的元素、再播一大排行位移动画，
        //    连点几下就会积压成"点了半天才动一下"。
        //    行顺序改为**等手停下来**再排一次（见 ScheduleReorder）。
        RefreshCell(student, colKey);

        if (step.Reordered) ScheduleReorder();

        // ★ 记下"刚才那一步"，让「撤销上一步」出现（学生端；见 RememberStep）。
        //   ★ 撤销本身走的也是这里（反向 delta），所以要用 _undoing 挡住"撤销又生成新的可撤销项"。
        if (!_undoing) RememberStep(student, colKey, delta);

        return true;
    }

    // ============================================================
    //  「找人」与「撤销上一步」（2026-10：班长在一体机上的两条主路径）
    // ------------------------------------------------------------
    //  在一体机上，班长最常做的两件事是：
    //    ① 找到某位同学 —— 一个班几十号人，靠滚很慢，而且滚的过程中很容易错行点错人；
    //    ② 手抖点错了要能撤回来 —— 再点一次反方向**不是**同一样东西：
    //       那会多记一条流水与缘由记录，事后看谁都以为是"这个人真的被加了又减"。
    //
    //  ★ 两者的实现都**不碰表格的行复用逻辑**（那是"名次变化时行位移动画"的命根子）：
    //    找人 = 滚到那一行 + 高亮一下；撤销 = 用相反的方向再走一次同一条记分链路。
    // ============================================================

    /// <summary>可撤销的时间窗（秒）。</summary>
    private const int UndoSeconds = 10;

    /// <summary>最近一次加减分（窗口内可撤销）。null = 现在没有可撤销的。</summary>
    private (JsonObject Student, string Key, double Delta)? _lastStep;

    /// <summary>撤销里的"反向一步"不该再产生新的可撤销项，用它挡住。</summary>
    private bool _undoing;

    /// <summary>10 秒后自动把「撤销上一步」收起来。</summary>
    private DispatcherQueueTimer? _undoHideTimer;

    // ★ 这里原有一个 _rowHighlightTimer（1.6 秒后自动取消行高亮）——
    //   2026-10 按用户要求改成"高亮常驻、点到那一行才消失"（见 HighlightRow /
    //   OnHighlightRowTapped），自动恢复的定时器不再需要，已移除。

    /// <summary>被高亮的行与它原来的底色（恢复时要还原，别把"标红"那种底色吃掉）。</summary>
    private Grid? _highlightRow;
    private Brush? _highlightRowOldBackground;

    /// <summary>
    /// 当前高亮的是**哪个学生**（0 = 没有）—— 用来在整表重绘之后把蓝色补回来。
    /// ★★ 为什么必须记这一份：高亮是加在**行对象**上的，而 RenderTable 会重建行；
    ///    只记行对象的话，后台每几秒的版本比对（或计分引起名次变化）一重绘，蓝色就丢了，
    ///    而用户要的是"一直蓝着，直到点它"（见 ReapplyHighlight）。
    /// ★ 点掉高亮、或那一位已经不在表里了就清 0。
    /// </summary>
    private long _highlightStudentId;

    /// <summary>
    /// 「找人」框输入变化：滚到第一位匹配的同学，并把他的行高亮一下。
    /// ★ 匹配姓名 / 学号 / 宿舍三者任一（不区分大小写）。
    /// </summary>
    private void StudentFind_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (!StudentMode || _sheet is null) return;

        var text = (sender.Text ?? "").Trim();
        if (text.Length == 0) return;

        try
        {
            foreach (var student in _sheet.Students)
            {
                if (!MatchesStudent(student, text)) continue;

                ScrollToStudent(student);
                break;
            }
        }
        catch
        {
            // 找不动不影响表格本身
        }
    }

    private static bool MatchesStudent(JsonObject student, string text)
    {
        foreach (var key in new[] { "name", "no", "dorm" })
        {
            var cell = QuantSheet.Cell(student, key);
            if (cell.Length > 0 && cell.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>
    /// 滚到某位同学那一行，并把它**整行标蓝**。
    ///
    /// ★★ 2026-10 按用户要求改了两处：
    ///   ① 这一行停在表格**正中**（原来只往上露出 12px）—— 搜到谁，一眼就在画面中间；
    ///   ② 蓝色标记**一直留着**，点到这一行的蓝色区域才消失
    ///      （原来 1.6 秒就自动恢复：扫一眼没看清，标记已经没了）。
    /// ★ 行高是 Auto、每行由内容决定，所以不能"按行号乘行高"算位置 —— 直接量这一行的位置。
    /// </summary>
    private void ScrollToStudent(JsonObject student)
    {
        if (!_rowViews.TryGetValue(QuantSheet.AsLong(student["id"]), out var row)) return;

        BodyHost.UpdateLayout();

        var y = row.TransformToVisual(BodyHost)
                   .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;

        // 让这一行的**中心**落在视口中心：往上退"半个（视口 − 行高）"
        var center = y - Math.Max(0, (BodyScroll.ViewportHeight - row.ActualHeight) / 2);

        try { BodyScroll.ChangeView(null, Math.Max(0, center), null, false); } catch { }

        // 记住"高亮的是谁"：整表重绘之后要把蓝色补回来（见 ReapplyHighlight）
        _highlightStudentId = QuantSheet.AsLong(student["id"]);

        HighlightRow(row);
    }

    /// <summary>
    /// 整行标蓝 —— **不自动消失**，一直留到用户点这一行（见 <see cref="OnHighlightRowTapped"/>）。
    /// ★ 只改 Background：不动列宽、不动行高，表格排版一点不受影响。
    /// ★ 恢复时会把原来的底色还回去（"标红"那种底色不会被吃掉，见 _highlightRowOldBackground）。
    /// </summary>
    private void HighlightRow(Grid row)
    {
        RestoreHighlight();

        _highlightRow = row;
        _highlightRowOldBackground = row.Background;
        row.Background = HubDataTable.ThemeBrush("AccentFillColorDefaultBrush", 0x40);

        // ★★ 点了这行才算"看见了"：蓝色标记消失（原来这里挂的是 1.6 秒的自动恢复定时器）
        row.Tapped += OnHighlightRowTapped;
    }

    /// <summary>点了那条蓝色行 → 标记消失（这就是"点一下才清掉"的那一下）。</summary>
    private void OnHighlightRowTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (sender is Grid row)
        {
            try { row.Tapped -= OnHighlightRowTapped; } catch { }
        }

        _highlightStudentId = 0;        // 用户看过、点掉了：以后重绘也不补
        RestoreHighlight();
    }

    /// <summary>
    /// 整表重绘之后，把"刚才搜到的那一位"重新标蓝。
    ///
    /// ★★ 为什么需要它：高亮是加在**行对象**上的，而 <see cref="RenderTable"/> 会重建行 ——
    ///    不补这一下，后台每几秒的版本比对（或计分引起名次变化）一重绘，蓝色就没了，
    ///    而用户要的是"一直蓝着，直到点它"。
    /// ★ 那一位要是已经不在表里了（被删 / 换班）：当作没高亮过，顺手清掉。
    /// </summary>
    private void ReapplyHighlight()
    {
        if (_highlightStudentId == 0) return;

        if (_rowViews.TryGetValue(_highlightStudentId, out var row) && row is not null)
        {
            HighlightRow(row);      // 重新标蓝（一次性点击处理器挂到**新的**这一行上）
            return;
        }

        _highlightStudentId = 0;
    }

    /// <summary>
    /// 还原那一行的底色（并摘掉一次性点击处理器）。
    /// ★ 这里**故意不动** _highlightStudentId：整表重绘时 HighlightRow → RestoreHighlight
    ///   会走一遍，若在这里把 id 清掉，重绘之后就再也补不回高亮了（见 ReapplyHighlight）。
    ///   要清 id 的地方只有两处：用户点掉（OnHighlightRowTapped）、那一位不在了。
    /// </summary>
    private void RestoreHighlight()
    {
        var row = _highlightRow;
        _highlightRow = null;

        if (row is null) return;

        try { row.Tapped -= OnHighlightRowTapped; } catch { }
        try { row.Background = _highlightRowOldBackground; } catch { }

        _highlightRowOldBackground = null;
    }

    /// <summary>记下"刚才那一步"，并让「撤销上一步」出现（<see cref="UndoSeconds"/> 秒后自己消失）。</summary>
    private void RememberStep(JsonObject student, string colKey, double delta)
    {
        if (!StudentMode) return;

        _lastStep = (student, colKey, delta);

        try
        {
            // 文案里带上"撤销了什么"：点之前就看得清，不用猜
            var what = QuantSheet.Cell(student, "name")
                       + " " + ScoreItemLabel(colKey)
                       + " " + (delta > 0 ? "+" : "") + delta.ToString("0.##");

            UndoStepText.Text = string.Format(Loc.T("sheet.undoLast"), what);
            UndoStepButton.Visibility = Visibility.Visible;

            if (_undoHideTimer is null)
            {
                _undoHideTimer = DispatcherQueue.CreateTimer();
                _undoHideTimer.Interval = TimeSpan.FromSeconds(UndoSeconds);
                _undoHideTimer.IsRepeating = false;
                _undoHideTimer.Tick += (_, _) =>
                {
                    _lastStep = null;      // 过期就不再能撤：撤销太久以前的分数更危险
                    try { UndoStepButton.Visibility = Visibility.Collapsed; } catch { }
                };
            }

            _undoHideTimer.Stop();
            _undoHideTimer.Start();
        }
        catch
        {
            // 显示不出来也不影响记分本身
        }
    }

    /// <summary>
    /// 「撤销上一步」：把刚才那一次加减分按**相反方向**再走一次同一条链路 ——
    /// 分数回到原值、流水与缘由记录各留一条相反方向的痕迹（而不是删除历史）。
    /// </summary>
    private void UndoStep_Click(object sender, RoutedEventArgs e)
    {
        var last = _lastStep;
        if (last is null) return;

        _lastStep = null;
        try { _undoHideTimer?.Stop(); UndoStepButton.Visibility = Visibility.Collapsed; } catch { }

        _undoing = true;
        try
        {
            StepCellValue(last.Value.Student, last.Value.Key, -last.Value.Delta);
        }
        finally
        {
            _undoing = false;
        }
    }

    /// <summary>
    /// 某一列的**中文名**（流水里要写人能看懂的名字，不能只写 daily）。
    /// ★ 先查内建列（日常…），再查自定义考核项；
    ///   实在找不到就退回 key 本身 —— 至少还能对上。
    /// </summary>
    private string ScoreItemLabel(string colKey)
    {
        try
        {
            foreach (var col in ClassQuant.FixedColumns)
            {
                if (col.Key == colKey) return col.Label;
            }

            var columns = _sheet?.Columns;
            if (columns is not null)
            {
                foreach (var col in columns)
                {
                    if (ClassQuant.ColumnKey(col) == colKey) return ClassQuant.ColumnLabel(col);
                }
            }
        }
        catch
        {
            // 取不到就退回 key
        }

        return colKey;
    }

    /// <summary>
    /// 记下一次还没落地的加减分。
    /// 只保留最近 500 次：长期断网时不能让这个列表无限长下去。
    /// </summary>
    private void AddPendingStep(long studentId, string key, double delta)
        => SheetSession.AddPendingStep(studentId, key, delta);

    /// <summary>
    /// 只重建这一格的内容。
    /// ★ 不整表 RenderTable()：既快，也不会把"刚刚按下的那个按钮"重建掉
    ///   （那会让连续点「＋」时中间几次点击落空）。
    /// </summary>
    private void RefreshCell(JsonObject student, string colKey)
    {
        if (_sheet is null) return;

        var colIndex = _columnSlots.FindIndex(slot => slot.Key == colKey);
        var rowIndex = _sheet.Students.IndexOf(student);
        if (colIndex < 0 || rowIndex < 0) return;
        if (colIndex >= _bodyCellsByColumn.Count) return;

        var cells = _bodyCellsByColumn[colIndex];
        if (rowIndex >= cells.Count) return;

        var slot = _columnSlots[colIndex];
        cells[rowIndex].Child = BuildCellContent(student, colKey, slot.Type,
                                                 IsTextColumn(colKey, slot.Type));

        // ★ 贴纸：重建内容时把角标装回来（否则加分之后贴纸就没了）
        var sticker = _sheet.GetCellSticker(QuantSheet.AsLong(student["id"]), colKey);
        if (sticker.Length > 0) DressSticker(cells[rowIndex], sticker, topLeft: false);

        // ★ 手绘：同上 —— 换内容会把托架整个丢掉，笔迹要重新画回来
        //   （否则改完这一格的分数 / 备注，格子上的画就没了，要等下一次整表重绘才回来）
        var inkStrokes = _sheet.GetCellInk(QuantSheet.AsLong(student["id"]), colKey);
        if (inkStrokes is not null) DressInk(cells[rowIndex], inkStrokes);
    }

    // ============================================================
    //  搜索学生 → 弹出该生的详细量化面板
    // ------------------------------------------------------------
    //  输入姓名 / 学号 / 宿舍的任意片段都会给候选；点候选（或回车）就
    //  弹出这个学生的详细面板：
    //    · 文本列（学号/姓名/宿舍 与「*」开头的列）→ 直接输入
    //    · 计分列（日常与自定义考核项）→ 用 −／＋ 改
    //    · 总分 / 排名 → 只读，但会跟着加减实时变
    //  改动一律即时保存（走和表格同一个防抖保存链路）。
    // ============================================================
    // ============================================================
    //  搜索命中 → 整行加框（2026-10 新增）
    // ------------------------------------------------------------
    //  老师在搜索框里打字之后，表格里**每一个命中的学生**那一整行都会套上一个
    //  强调色的方框；搜索框里的字只要还在，框就一直在；
    //  把搜索框清空（或删到没有匹配）时，所有方框一起消失。
    //
    //  ★ 与上面的"搜索学生"共用**同一套匹配规则**（StudentMatches：姓名 / 学号 /
    //    宿舍，不区分大小写）—— 候选列表里出现的人，表格里那一行必定也框着，
    //    两处永远不会互相打架。
    //  ★ 为什么用"叠加一个方框"而不是改行底色：
    //    行底色已经被两件事占用了 ——「整行标红」（IsRowFlagged）与「找人」的蓝色
    //    高亮（HighlightRow）；再抢底色只会互相覆盖。方框是**描边**，与底色井水不犯河水，
    //    而且逐格的颜色标记 / 贴纸照样看得见。
    //  ★ 方框 Border 由 _searchFrames 按学生 id 缓存：RenderTable 每次都会把行里的
    //    子元素清空重建，缓存起来就能原样贴回去，不必反复新建对象。
    //  ★ IsHitTestVisible = false：方框绝不挡住格子上的点选、就地编辑与 −／＋ 按钮。
    //  ★ 只在老师端生效（SearchBox 本身就只挂在 HeadSearchGroup 里，学生端整组收起）。
    // ============================================================

    /// <summary>当前让表格整行加框的搜索词（去掉首尾空白；空串 = 没有加框）。</summary>
    private string _searchHighlight = "";

    /// <summary>每一行那条"搜索命中"方框（按学生 id 缓存，行重建后复用同一个对象）。</summary>
    private readonly Dictionary<long, Border> _searchFrames = new();

    /// <summary>方框的描边色：系统强调色（跟随用户改主题 / 强调色，醒目又不突兀）。</summary>
    private static readonly SolidColorBrush SearchHitStroke =
        ThemeBrush("AccentFillColorDefaultBrush", 0xFF, 0x00, 0x78, 0xD4);

    /// <summary>方框粗细：2px —— 多行同时套框也看得清，又不会粗到像"选中"。</summary>
    private const double SearchHitStrokeThickness = 2;

    /// <summary>
    /// 搜索框内容变化 → 同步表格里的整行加框。
    /// ★ 与"要不要弹候选列表"是两件事，所以单独成一个入口（见 SearchBox_TextChanged）。
    /// </summary>
    private void SetSearchHighlight(string? text)
    {
        var key = (text ?? "").Trim();
        if (key == _searchHighlight) return;

        _searchHighlight = key;
        DressSearchFrames();
    }

    /// <summary>
    /// 按当前搜索词，把所有行的方框重新贴一遍（创建 / 贴上 / 摘下）。
    /// ★ RenderTable 末尾也会调它：整表重绘清空了行里的子元素，方框必须补回来。
    /// </summary>
    private void DressSearchFrames()
    {
        if (_sheet is null) return;

        var key = _searchHighlight;
        if (key.Length == 0)
        {
            // 搜索框清空了：所有方框摘掉 —— 这就是"直到删掉搜索词才消失"的那一步
            foreach (var frame in _searchFrames.Values) DetachFrame(frame);
            return;
        }

        foreach (var student in _sheet.Students)
        {
            var id = QuantSheet.AsLong(student["id"]);
            _searchFrames.TryGetValue(id, out var frame);

            if (!StudentMatches(student, key))
            {
                if (frame is not null) DetachFrame(frame);
                continue;
            }

            // 行还没画出来（正在加载 / 这一行刚被删）：等下次重绘再说
            if (!_rowViews.TryGetValue(id, out var row)) continue;

            if (frame is null)
            {
                frame = BuildSearchFrame();
                _searchFrames[id] = frame;
            }

            // ★ 方框必须**跨满整行**：横向滚动出去的那些列也要框在里面，
            //   所以除了拉伸，还要显式跨列（只靠 Stretch 只会铺满它所在的那一列）。
            Grid.SetRow(frame, 0);
            Grid.SetColumn(frame, 0);
            Grid.SetColumnSpan(frame, Math.Max(1, row.ColumnDefinitions.Count));

            if (!ReferenceEquals(frame.Parent, row)) row.Children.Add(frame);
        }
    }

    /// <summary>造一条方框：纯描边、不填色、不吃点击（一次造好，之后一直复用）。</summary>
    private static Border BuildSearchFrame()
    {
        return new Border
        {
            BorderThickness = new Thickness(SearchHitStrokeThickness),
            BorderBrush = SearchHitStroke,
            CornerRadius = new CornerRadius(4),
            // ★ 不设 Background：行底色（标红）与逐格标记色都要原样透出来
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            // ★ 绝不吃掉指针事件：格子上的点选 / 就地编辑 / −／＋ 按钮都得照常能用
            IsHitTestVisible = false,
        };
    }

    /// <summary>把方框从它所在的行里摘下来（对象本身留着，下次命中还能原样贴回去）。</summary>
    private static void DetachFrame(Border frame)
    {
        if (frame.Parent is Panel owner) owner.Children.Remove(frame);
    }

    private static string StudentLabel(JsonObject student)
    {
        var name = QuantSheet.Cell(student, "name").Trim();
        var no = QuantSheet.Cell(student, "no").Trim();
        if (name.Length == 0 && no.Length == 0) return "（未命名学生）";
        if (no.Length == 0) return name;
        if (name.Length == 0) return no;
        return name + "（" + no + "）";
    }

    /// <summary>一格在界面上显示的文字（与表格里的显示规则保持一致）。</summary>
    private static string CellText(JsonObject student, string key)
    {
        if (key == ClassQuant.KeyRank)
        {
            var rank = QuantSheet.AsLong(student[key]);
            return rank > 0 ? rank.ToString() : "-";
        }
        if (key == ClassQuant.KeyTotal)
        {
            return FormatNumber(QuantSheet.CellNumber(student, key));
        }
        return QuantSheet.Cell(student, key);
    }

    /// <summary>
    /// 关键词是否命中这位学生。
    ///
    /// ★ 匹配姓名 / 学号 / 宿舍三者任一（不区分大小写）。
    ///
    /// ★★ 2026-10 修（用户报"输入框明明输入了存在的学生，软件却提示没有找到匹配的学生"）：
    ///   AutoSuggestBox 在**选中候选之后会把搜索框里的文字换成候选的整条标签**
    ///   —— 也就是"张三（9701）"这种"姓名（学号）"形态。
    ///   老实现只问"姓名 / 学号 / 宿舍 里是否包含这**一整串**"，于是：
    ///     · "张三（9701）" 既不等于姓名 "张三"、也不等于学号 "9701" —— 一个都匹不中；
    ///     · 用户再按一次回车（或点一下搜索图标）就误报"没有找到匹配的学生"，
    ///       而人明明就在表里。
    ///   现在把标签形态也认下来：先按整段比，再按圆括号 / 空白拆成片段逐片比。
    /// </summary>
    private static bool StudentMatches(JsonObject student, string keyword)
    {
        var key = keyword.AsSpan().Trim();
        if (key.IsEmpty) return false;

        // ① 整段：姓名 / 学号 / 宿舍 任一包含
        if (MatchesAnyField(student, key)) return true;

        // 没有括号也没有空白 → ① 已经覆盖完所有情况，不必再拆
        if (!HasLabelSeparator(key)) return false;

        // ② 标签形态："张三（9701）" 拆成 张三、9701 逐片比，
        //    于是"选中候选之后的文字"再提交一次也能认出人来。
        //    ★ 片段必须非空 —— 否则用户只打一个"（"就会变成"全员命中"。
        var start = 0;
        for (var i = 0; i < key.Length; i++)
        {
            if (!IsLabelSeparator(key[i])) continue;

            var part = key[start..i].Trim();
            if (!part.IsEmpty && MatchesAnyField(student, part)) return true;
            start = i + 1;
        }

        var tail = key[start..].Trim();
        return !tail.IsEmpty && MatchesAnyField(student, tail);
    }

    /// <summary>
    /// 姓名 / 学号 / 宿舍 三个字段里有没有包含这一段（不区分大小写）。
    /// ★ 全程用 <see cref="ReadOnlySpan{T}"/>：搜索框每敲一个键都会对全班跑一遍，
    ///   这里不留任何中间字符串。
    /// </summary>
    private static bool MatchesAnyField(JsonObject student, ReadOnlySpan<char> fragment)
        => FieldContains(student, "name", fragment)
        || FieldContains(student, "no", fragment)
        || FieldContains(student, "dorm", fragment);

    private static bool FieldContains(JsonObject student, string field, ReadOnlySpan<char> fragment)
    {
        if (fragment.IsEmpty) return false;

        var text = QuantSheet.Cell(student, field);
        return text.Length > 0 &&
               text.AsSpan().Contains(fragment, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>标签里"姓名"与"学号"之间的分隔符：全文 / 半角圆括号，以及空白（含全角空格）。</summary>
    private static bool IsLabelSeparator(char c)
        => c is '（' or '）' or '(' or ')' or ' ' or '\t' or '\u3000';

    private static bool HasLabelSeparator(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (IsLabelSeparator(c)) return true;
        }
        return false;
    }

    private List<JsonObject> SearchStudents(string keyword)
    {
        var found = new List<JsonObject>();
        if (_sheet is null) return found;

        var key = keyword.Trim();
        if (key.Length == 0) return found;

        foreach (var student in _sheet.Students)
        {
            if (StudentMatches(student, key)) found.Add(student);
            if (found.Count >= 30) break;         // 候选太多反而不好挑
        }
        return found;
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        var text = sender.Text ?? "";

        // ★★ 先把"整行加框"同步掉，再做候选列表那套。
        //   为什么放在 Reason 判断**之前**：点搜索框自带的那个 × 清空时，
        //   系统给出的 Reason 不一定是 UserInput —— 放在后面就会漏掉"摘框"，
        //   框会赖在表格上不走（而那正是用户要求"删掉搜索词就得消失"的那一下）。
        SetSearchHighlight(text);

        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        sender.ItemsSource = SearchStudents(text).Select(StudentLabel).ToList();
    }

    private void SearchBox_SuggestionChosen(AutoSuggestBox sender,
        AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        var label = args.SelectedItem as string ?? "";
        var target = SearchStudents(sender.Text).FirstOrDefault(s => StudentLabel(s) == label);
        if (target is not null) _ = ShowStudentDetailAsync(target);
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender,
        AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = args.QueryText.Trim();
        var matches = SearchStudents(query);

        if (args.ChosenSuggestion is string label)
        {
            var picked = matches.FirstOrDefault(s => StudentLabel(s) == label);
            if (picked is not null)
            {
                _ = ShowStudentDetailAsync(picked);
                return;
            }
        }

        // ★★ 2026-10 加：搜索框里可能已经是候选的**整条标签**（"张三（9701）"）——
        //   选中候选之后，AutoSuggestBox 会把框里的字换成这条标签，
        //   用户再敲一次回车时进来的就是它。这里先按标签精确对一次：
        //   对上了直接开面板，也顺手解决"同名同姓"要靠学号才分得清的那一位。
        var exact = matches.FirstOrDefault(s => StudentLabel(s) == query);
        if (exact is not null)
        {
            _ = ShowStudentDetailAsync(exact);
            return;
        }

        if (matches.Count == 1)
        {
            _ = ShowStudentDetailAsync(matches[0]);
            return;
        }

        if (matches.Count == 0)
        {
            Warn("没有找到匹配的学生（可以按姓名、学号或宿舍搜）。");
            return;
        }

        sender.IsSuggestionListOpen = true;        // 多个候选，让用户自己挑一个
    }

    /// <summary>
    /// 弹出某个学生的详细信息：
    ///   上半部分 = 老师写字的地方（缘由 / 评价 / 评价等级 / 整行标红）；
    ///   下半部分 = 这个学生的各列数据（计分列可加减，文本列可直接输入）。
    /// 改动一律即时保存。
    /// </summary>
    private async Task ShowStudentDetailAsync(JsonObject student, bool focusWriting = false)
    {
        if (_sheet is null) return;

        // 每个"会变的显示"都登记一个刷新动作（分数 / 总分 / 名次），加减分后统一跑一遍。
        // ★ 用 Action 而不是直接存 TextBlock：计分列要把自己显示成"原值 → 现值"，
        //   各列的显示规则不一样，交给各自的闭包管最清楚。
        var live = new Dictionary<string, Action>();

        // ---- 窗口骨架：三个区域并排一行 ----
        //
        //   ┌────────────┬────────────┬────────────┐
        //   │ ①缘由与评价 │ ②学生信息   │ ③加减分     │
        //   └────────────┴────────────┴────────────┘
        //
        // ★ 一行三块、每块各自带边框：哪块管什么一眼分明 ——
        //   左边写"为什么加减分"，中间看"这是谁"，右边直接加减分。
        //   三列等宽，内容多了在各自区域里往下排，互相不挤。
        //   宽度不写死：窗口本身是固定尺寸的（见下面的 card），三列自然平分即可。
        var root = new Grid { ColumnSpacing = 12 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 每个区域套一层细边框的卡片，界线清楚，不会看成一大片
        static Border AreaBox(StackPanel content) => new()
        {
            Child = content,
            BorderBrush = TableLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 10),
        };

        var reasonArea = new StackPanel { Spacing = 6 };      // ① 缘由与评价
        var infoArea = new StackPanel { Spacing = 6 };        // ② 学生信息
        var adjustArea = new StackPanel { Spacing = 6 };      // ③ 加减分

        reasonArea.Children.Add(SectionTitle("缘由与评价"));
        infoArea.Children.Add(SectionTitle("学生信息"));
        adjustArea.Children.Add(SectionTitle("加减分"));

        var reasonCard = AreaBox(reasonArea);
        var infoCard = AreaBox(infoArea);
        var adjustCard = AreaBox(adjustArea);

        Grid.SetColumn(reasonCard, 0);
        Grid.SetColumn(infoCard, 1);
        Grid.SetColumn(adjustCard, 2);
        root.Children.Add(reasonCard);
        root.Children.Add(infoCard);
        root.Children.Add(adjustCard);

        // ★ 打开窗口那一刻的分数，后面要用两次：
        //   · 每列显示"原值 → 现值"，让老师一眼看出这次加减了多少；
        //   · 「恢复原始分数」把这些值原样写回去。
        var baseline = new Dictionary<string, double>();
        foreach (var col in VisibleColumns())
        {
            if (!HasQuickAdjust(col.Key)) continue;
            baseline[col.Key] = QuantSheet.CellNumber(student, col.Key);
        }

        // 打开窗口那一刻的总分与名次（同样用来显示"原 → 现"）
        var totalBaseline = QuantSheet.CellNumber(student, ClassQuant.KeyTotal);
        var rankBaseline = (int)QuantSheet.AsLong(student[ClassQuant.KeyRank]);

        // 刷新本窗口里所有会变的值，以及表格里对应的格子
        void RefreshAll()
        {
            foreach (var refresh in live.Values) refresh();

            foreach (var key in baseline.Keys) RefreshCell(student, key);
            RefreshCell(student, ClassQuant.KeyTotal);
            RefreshCell(student, ClassQuant.KeyRank);
        }

        // ---- 写字的地方 ----
        //
        // ★★ 这里的输入框**一律始终可写**（2026-10 改造）：
        //   · 缘由框：老师想先把原因写清楚、再照着加减分，是完全正常的顺序，
        //     不该被界面挡住；
        //   · 自定义文本列（比如 "*备注"）：记的是学生情况（请假、座位、临时代管…），
        //     跟"这次加减了几分"根本没关系 —— 灰着只会让人以为这一格是坏的。
        //   ★ 原来这两处都是"先点过加减分才解锁"（`gate` 那套机制），现已去掉。
        //   本窗口里发生过的加减分会攒在一起，关窗时记成一条「缘由记录」。
        var steps = new List<(string Key, string Label, double Delta)>();

        // ★ 缘由始终可写（不再"先加减分才解锁"）：老师想先把原因写清楚、
        //   再照着加减分，是完全正常的顺序，不该被界面挡住。
        var reasonBox = new TextBox
        {
            Header = "缘由（含加减分缘由）",
            Text = QuantSheet.AsString(student[ClassQuant.KeyReason]),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 96,
        };
        reasonBox.TextChanged += (_, _) =>
        {
            student[ClassQuant.KeyReason] = reasonBox.Text;
            MarkDirty();
        };
        reasonArea.Children.Add(reasonBox);

        // 本次加减的明细（缘由框已经始终可写，这里只负责"报账"）
        var hint = new TextBlock
        {
            Text = "本次还没有加减分。",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13,
            Opacity = 0.8,
        };

        void RefreshHint()
        {
            // ★ 只说"净加减了多少"（先合并）：连点五下「＋」就是"日常 +5"，
            //   而不是五条重复的文字一直往下堆 —— 固定一句格式，只有数字在变。
            var merged = MergeSteps(steps);

            hint.Text = merged.Count == 0
                ? "本次还没有加减分。"
                : "本次加减：" + string.Join("、", merged.Select(
                      s => s.Label + " " + (s.Delta > 0 ? "+" : "") + FormatNumber(s.Delta)));
        }

        // 每发生一次"真的加减了"就调一次：累计明细 + 刷新那句"本次加减"
        void Note(string key, string label, double delta)
        {
            if (steps.Count < 200) steps.Add((key, label, delta));
            RefreshHint();
        }

        // ---- 恢复原始分数 ----
        // ★ 一键退回"打开这个窗口那一刻"的分数：点错了、或者只是想试算一下，
        //   不用自己一格一格减回去。
        var restoreBtn = new Button
        {
            Content = "恢复原始分数",
            FontSize = 14,
            Padding = new Thickness(14, 6, 14, 6),
            VerticalAlignment = VerticalAlignment.Center,
        };

        restoreBtn.Click += (_, _) =>
        {
            var sheet = _sheet;
            if (sheet is null) return;

            foreach (var pair in baseline)
            {
                var now = QuantSheet.CellNumber(student, pair.Key);
                var back = pair.Value - now;
                if (Math.Abs(back) < 0.0001) continue;         // 这一列本来就没动过

                student[pair.Key] = JsonValue.Create(pair.Value);

                // ★ 把这次"回退"也当成一次真实的加减分记下来：
                //   万一提交时撞上服务端的新版本、需要按 pendingSteps 重放，
                //   回退会跟着一起重放，分数才对得上（否则会凭空多出这一次的量）。
                AddPendingStep(QuantSheet.AsLong(student["id"]), pair.Key, back);
            }

            steps.Clear();                                     // 这次窗口里不再算"加减分过"
            ClassQuant.RecalcAll(sheet.Students, sheet.Columns);
            ClassQuant.SortByRank(sheet.Students);
            MarkDirty();
            RefreshHint();                                     // 明细清空 → 提示回到初始文案
            RefreshAll();
        };

        var restoreRow = new Grid { ColumnSpacing = 10 };
        restoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        restoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(restoreBtn, 0);
        restoreRow.Children.Add(restoreBtn);
        Grid.SetColumn(hint, 1);
        restoreRow.Children.Add(hint);
        reasonArea.Children.Add(restoreRow);

        // ---- 同一个宿舍的同学 ----
        // ★ 宿舍在量化表里是一个单位（同一间宿舍常常要一起加分 / 扣分）：
        //   写缘由的时候能顺手看到这间宿舍还有谁，不用退出去翻表格找人。
        var dorm = QuantSheet.Cell(student, "dorm").Trim();
        var roommateSource = _sheet;
        if (dorm.Length > 0 && roommateSource is not null)
        {
            var roommates = new List<JsonObject>();
            foreach (var other in roommateSource.Students)
            {
                if (ReferenceEquals(other, student)) continue;
                if (QuantSheet.Cell(other, "dorm").Trim() != dorm) continue;
                roommates.Add(other);
            }

            infoArea.Children.Add(new TextBlock
            {
                Text = "同宿舍（" + dorm + "）："
                       + (roommates.Count == 0
                           ? "只有他一个"
                           : string.Join("、", roommates.Select(StudentLabel))),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Opacity = 0.85,
            });
        }

        if (!StudentMode)
        {
            // 表现评价 / 评价等级 / 整行标红：班主任专属，学生端不显示（学生只能写缘由）
            // ★ 「表现评价」已按要求移除：这个窗口只做"写缘由 + 加减分"。
            //   comment 字段本身还在表格数据里（服务器上照旧保存、同步到 Excel），
            //   只是这里不再提供编辑入口 —— 已经写过的内容不会因此丢失。
            var ratingBox = new ComboBox
            {
                Header = "评价等级（选到较差 / 很差 会自动整行标红）",
                ItemsSource = ClassQuant.Ratings.ToList(),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            var currentRating = QuantSheet.AsString(student[ClassQuant.KeyRating]);
            ratingBox.SelectedItem = ClassQuant.Ratings.Contains(currentRating)
                ? currentRating
                : ClassQuant.DefaultRating;

            var redSwitch = new ToggleSwitch
            {
                Header = "整行标红",
                OnContent = "标红",
                OffContent = "不标",

                // ★ 开关显示的是"这一行现在到底红不红"：
                //   手动标了、或者等级低到会自动标红，都算红。
                //   以前只按"手动标记"显示 —— 于是等级是「较差」的行明明是红的、
                //   开关却显示"不标"，再关一次什么也没变，看着就像开关失灵。
                IsOn = ClassQuant.IsRowFlagged(student),
            };

            // 这两个控件互相影响（改等级可能让整行变红；关标红可能要把等级改回一般），
            // 所以初值都设好之后再挂事件，免得谁引用到还没声明的那个。
            ratingBox.SelectionChanged += (_, _) =>
            {
                if (ratingBox.SelectedItem is string picked)
                {
                    student[ClassQuant.KeyRating] = picked;
                    MarkDirty();
                    redSwitch.IsOn = ClassQuant.IsRowFlagged(student);   // 开关跟着实际状态走
                }
            };

            redSwitch.Toggled += (_, _) =>
            {
                student[ClassQuant.KeyRed] = redSwitch.IsOn;

                // ★ 关掉标红 = 这一行真的不再是红的：
                //   除了清掉手动标记，等级若是「较差 / 很差」也一并改回「一般」
                //   —— 不然关了开关这一行还是红的（低等级本身就会标红）。
                if (!redSwitch.IsOn
                    && ClassQuant.IsLowRating(QuantSheet.AsString(student[ClassQuant.KeyRating])))
                {
                    student[ClassQuant.KeyRating] = ClassQuant.DefaultRating;
                    ratingBox.SelectedItem = ClassQuant.DefaultRating;
                }

                MarkDirty();
            };

            reasonArea.Children.Add(ratingBox);
            reasonArea.Children.Add(redSwitch);
        }

        // ---- 这个学生的各列数据 ----
        foreach (var col in VisibleColumns())
        {

            // ★ 「缘由」列在这里不再重复一遍：上面的缘由书写框就是它。
            //   以前这一格会在窗口最下方再给一个缘由输入框，同一份内容两处可改，
            //   看着像两个东西，也容易改串行。
            if (col.Key == ClassQuant.KeyReason) continue;

            var row = new Grid { ColumnSpacing = 8 };
            // ★ 三列并排后每列只有 280 上下，标签栏收窄一点，把宽度让给右边的值
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var label = MakeText(col.Label, fontSize: 14);
            label.HorizontalAlignment = HorizontalAlignment.Left;
            label.Opacity = 0.75;
            Grid.SetColumn(label, 0);

            var editor = BuildDetailEditor(student, col, live, Note,
                                           baseline, totalBaseline, rankBaseline, RefreshAll);
            Grid.SetColumn(editor, 1);

            row.Children.Add(label);
            row.Children.Add(editor);

            // ★ 分流：加减分列、以及它的直接结果（总分 / 名次）归右栏，
            //   身份与文字信息归左栏下半区 —— 三个区域的分工就落在这里。
            var adjustColumn = HasQuickAdjust(col.Key)
                               || col.Type is "auto-total" or "auto-rank";
            (adjustColumn ? adjustArea : infoArea).Children.Add(row);
        }

        // 关窗那一刻才知道缘由最终写成什么，所以先把打开时的原文记下来
        var originalReason = QuantSheet.AsString(student[ClassQuant.KeyReason]);

        // ---- 打开窗口 = 进入"暂存编辑"状态 ----
        //
        // ★ 从这里到点「保存」为止，所有改动都只落在内存里，一个字节都不上传：
        //   · 点「保存」→ 放开开关，这一窗的改动照常排队上传；
        //   · 点「取消」→ 把这个人整份还原到下面这份快照，等于这一窗没发生过。
        var stepsBefore = _pendingSteps.Count;    // 打开前就已排队的加减分
        var snapshot = (JsonObject)student.DeepClone();

        // ★ 挂起保存（连已经排上队的那次也先按住）：由 SheetSession 统一管 ——
        //   它会顺手记下"打开前本来有没有未落盘的改动"，取消时还原成那一刻。
        SheetSession.BeginDefer();

        // ============================================================
        //  自绘弹窗（Popup），不再用 ContentDialog
        // ------------------------------------------------------------
        //  ★ 为什么换掉：ContentDialog 的宽度和位置都由它自己的模板硬控制 ——
        //    宽度被主题资源锁在 548（顶开之后右侧第三个区域才露出来），
        //    而顶开宽度后它又不会重新居中，整块贴在左边。
        //    这张窗口的宽度需求是固定的（一行并排三个区域 880），
        //    改成自己摆位置，尺寸和居中就都说了算，不再受模板摆布。
        // ============================================================
        var closed = new TaskCompletionSource<bool>();

        // 卡片底色跟系统主题走（浅色 / 深色自动对应），取不到就退回浅色
        static Brush CardBrush()
        {
            if (Application.Current.Resources.TryGetValue(
                    "SolidBackgroundFillColorBaseBrush", out var found)
                && found is Brush brush)
            {
                return brush;
            }
            return new SolidColorBrush(Color.FromArgb(255, 250, 250, 250));
        }

        // 遮罩铺满整个窗口，卡片在遮罩里居中 —— 居中交给布局系统，不会偏
        var overlay = new Grid
        {
            Width = XamlRoot?.Size.Width ?? 1000,
            Height = XamlRoot?.Size.Height ?? 700,
            Background = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)),
        };

        var saveButton = new Button
        {
            Content = "保存",
            MinWidth = 140,
            Padding = new Thickness(18, 6, 18, 6),
        };

        // 「保存」用强调色当主按钮（取不到就用默认样式，不影响功能）
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accent)
            && accent is Style accentStyle)
        {
            saveButton.Style = accentStyle;
        }

        var cancelButton = new Button
        {
            Content = "取消",
            MinWidth = 140,
            Padding = new Thickness(18, 6, 18, 6),
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { saveButton, cancelButton },
        };

        // ★ 窗口尺寸固定：标题 / 内容 / 按钮三行摆好，中间那行占满剩余高度、
        //   在内部滚动 —— 于是内容多少、加减分多少，窗口大小都不变，位置也不跳。
        var titleText = new TextBlock
        {
            Text = StudentLabel(student),
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
        };

        var cardBody = new ScrollViewer
        {
            Content = root,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        var cardGrid = new Grid { RowSpacing = 12 };
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Grid.SetRow(titleText, 0);
        Grid.SetRow(cardBody, 1);
        Grid.SetRow(buttons, 2);
        cardGrid.Children.Add(titleText);
        cardGrid.Children.Add(cardBody);
        cardGrid.Children.Add(buttons);

        var card = new Border
        {
            Width = 940,
            Height = 640,
            Background = CardBrush(),
            BorderBrush = TableLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18, 14, 18, 14),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = cardGrid,
        };

        overlay.Children.Add(card);

        var popup = new Microsoft.UI.Xaml.Controls.Primitives.Popup
        {
            XamlRoot = XamlRoot,
            Child = overlay,
        };

        var saved = false;

        // 点「保存」：到这里才把这一窗的改动真正放开、排队上传
        saveButton.Click += (_, _) =>
        {
            saved = true;
            // ★ 点了「保存」：放开保存开关，这一窗的改动照常排队上传（见 SheetSession.EndDefer）
            SheetSession.EndDefer(true);
            popup.IsOpen = false;
        };

        // 点「取消」：整份还原 —— 分数、缘由、评价一并回到打开那一刻，
        // 表格也跟着刷回去，等于这一窗什么都没发生过。
        void Cancel()
        {
            // 整份还原（这一窗里多出来的键删掉，被改掉的键补回原值）
            student.Clear();
            foreach (var pair in snapshot) student[pair.Key] = pair.Value?.DeepClone();

            // 这一窗里的加减分从"待重放"队列里撤掉，
            // 免得提交时撞上服务端新版本、需要重放时被重复叠上去
            if (_pendingSteps.Count > stepsBefore)
            {
                _pendingSteps.RemoveRange(stepsBefore, _pendingSteps.Count - stepsBefore);
            }

            // ★ 放开保存，并把"有没有未落盘改动"还原成打开前那一刻
            //   （打开前本来就排着队的那次保存，接着排）—— 见 SheetSession.EndDefer
            SheetSession.EndDefer(false);

            popup.IsOpen = false;
        }

        cancelButton.Click += (_, _) => Cancel();

        // 关窗时才记缘由记录；取消过的窗口不记（那一窗等于没发生）
        popup.Closed += (_, _) =>
        {
            if (saved) RecordReasonFromDialog(student, steps, originalReason);
            closed.TrySetResult(true);
        };

        popup.Opened += (_, _) =>
        {
            if (focusWriting && !StudentMode) reasonBox.Focus(FocusState.Programmatic);
        };

        // 点卡片外面 = 取消（与「取消」走同一套还原逻辑，误点也不会留下半截改动）
        overlay.Tapped += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, overlay)) Cancel();
        };

        popup.IsOpen = true;
        await closed.Task;
        CommitPendingInlineEdit();

        // 缘由 / 评价 / 标红都可能改过：整表重绘一次，
        // 让标红的行、以及「缘由」列按钮上的字立刻对上。
        RenderTable();
    }

    /// <summary>
    /// 关窗时记一条缘由记录：时间 / 班级 / 学生 / 加减分 / 缘由 / 操作者。
    ///
    /// ★ 只记"确实写了缘由"的那些：缘由是加减分的理由，没写就没什么可记的；
    ///   而且窗口里一次加减分都没有时，缘由框本来就是灰的，也写不进去。
    ///
    /// ★ 缘由只取**这次新增**的那一段：缘由格是累加的（历史缘由都留着），
    ///   把整段记进去只会把以前的内容重复一遍。
    /// </summary>
    private void RecordReasonFromDialog(JsonObject student,
        List<(string Key, string Label, double Delta)> steps, string originalReason)
    {
        // ★★ body 的构造 +"让老师端知道"整段搬去 Services/ReasonWriter 了（2026-10）：
        //   悬浮栏的「记分」也要写缘由，而**学生面板里没有这一页** ——
        //   两边各写一份，服务器认的那个 body 迟早会错一个键，另一端就读不到这条缘由。
        //   这里只留下"发送"：发失败要弹一句提示，那是界面的事。
        //   ★ 「同一项合并成净增减量」的口径与窗口里显示的一致（见 MergeSteps）。
        var body = ReasonWriter.Build(student, MergeSteps(steps), originalReason);
        if (body is not null) _ = SendReasonAsync(body);
    }

    /// <summary>
    /// 把一条缘由记录发给服务器。服务端会同时写进账户库和
    /// Data/excuse/&lt;昵称&gt;/&lt;时间&gt;_&lt;姓名&gt;_&lt;学号&gt;.txt。
    ///
    /// ★ 失败不打断使用：缘由本身已经存进表里了，记日志失败只提示一句。
    /// </summary>
    private async Task SendReasonAsync(JsonObject body)
    {
        try
        {
            var result = await _state.Auth.LogReasonAsync(body);
            if (!result.Ok && !result.Offline)
            {
                ShowInfo(InfoBarSeverity.Warning,
                         result.Message.Length > 0 ? result.Message : "缘由记录没能保存。");
            }
        }
        catch
        {
            // 网络不通之类：表格里的缘由照旧保存，不因为记日志失败打扰用户
        }
    }

    /// <summary>进「缘由记录」页（整页界面，不是弹窗；老师与学生都能看）。</summary>
    // ============================================================
    //  标记（老师端逐格上色）
    // ============================================================

    /// <summary>
    /// 进入 / 退出「颜色标记」：打开 = 整张表进入"可上色、不可改"
    /// （入口是右侧面板里的「颜色标记」，见 BuildMarkPanel）。
    ///
    /// ★ "不可改"不是逐个按钮去拦，而是把每个格子的**内容控件**设为不参与命中测试
    ///   （见 LockCellContent）：格子里那些 −／＋、缘由按钮、列头小叉就全都点不动了，
    ///   点击一律落到格子本身 —— 不会出现"想上色却顺手把分数改了"。
    /// </summary>
    private void SetMarkMode(bool on)
    {
        _markMode = on;
        if (on)
        {
            // 三种标记互斥：开这个就把另外两个关掉（否则"点一下到底是上色还是画"说不清）
            _stickerMode = false;
            _inkMode = false;
        }

        if (!AnyMarkMode)                       // 退出标记模式时顺手收掉三块面板
        {
            CloseMarkPanel();
            CloseStickerPanel();
            CloseInkPanel();
        }

        UpdateMarkBanner();
        LockCellContent();

        ShowMarkSpotlight(on);
    }

    /// <summary>
    /// 进入 / 退出「贴纸标记」：与颜色标记同一套做法（整表进入"可贴、不可改"，
    /// 点格子弹面板贴／揭，见 ShowStickerPanel）。
    /// ★ 两种标记互斥：开贴纸就把颜色标记关掉，反之亦然 —— 否则"点一下到底
    ///   是上色还是贴纸"就说不清了。
    /// </summary>
    private void SetStickerMode(bool on)
    {
        _stickerMode = on;
        if (on)
        {
            _markMode = false;
            _inkMode = false;
        }

        if (!AnyMarkMode)
        {
            CloseMarkPanel();
            CloseStickerPanel();
            CloseInkPanel();
        }

        UpdateMarkBanner();
        LockCellContent();

        ShowMarkSpotlight(on);
    }

    /// <summary>
    /// 进入 / 退出「手绘标记」（2026-10-15 新增）：与颜色 / 贴纸标记同一套做法
    /// （整表进入"可画、不可改"，点格子就在那一格里画，见 ShowInkPanel）。
    /// ★ 三块标记**互斥**：开手绘就把颜色、贴纸一起关掉 —— 否则"点一下到底
    ///   是上色、贴纸、还是画画"就说不清了。
    /// </summary>
    private void SetInkMode(bool on)
    {
        _inkMode = on;
        if (on)
        {
            _markMode = false;
            _stickerMode = false;
        }

        if (!AnyMarkMode)
        {
            CloseMarkPanel();
            CloseStickerPanel();
            CloseInkPanel();
        }

        UpdateMarkBanner();
        LockCellContent();

        ShowMarkSpotlight(on);
    }

    /// <summary>
    /// 提示条上的图标与文字跟着当前模式走：
    ///   颜色标记 = Highlight 图标 + "你正在标记"（mark.banner）；
    ///   贴纸标记 = 一个 Emoji      + "点格子贴上／揭掉"（mark.stickerBanner）；
    ///   手绘标记 = 一支笔的 Emoji  + "点格子在那格里画"（mark.inkBanner，2026-10-15 新增）。
    /// ★ 同一条提示条三套说法，用户一眼就能分清"现在是在上色、贴纸、还是画画"。
    /// </summary>
    private void UpdateMarkBanner()
    {
        try
        {
            var sticker = _stickerMode;
            var ink = _inkMode;

            // ★ 颜色标记用系统图标（SymbolIcon）；另外两种用 Emoji（手绘那支笔
            //   Segoe 字体里没有对应字形，只能走 Emoji 字体）。
            MarkBannerIcon.Visibility = sticker || ink ? Visibility.Collapsed : Visibility.Visible;

            MarkBannerEmoji.Visibility = sticker || ink ? Visibility.Visible : Visibility.Collapsed;
            // ★ 两种都要**显式写上**：这一格是共用的，只写一边的话
            //   从手绘切回贴纸时，上一条提示条留下的那支笔会赖在上面。
            MarkBannerEmoji.Text = ink ? "✍️" : "⭐";

            MarkBannerText.Text = Loc.T(ink
                ? "mark.inkBanner"
                : sticker ? "mark.stickerBanner" : "mark.banner");
        }
        catch
        {
            // 文案没取到之类：不影响标记本身
        }
    }

    /// <summary>
    /// 把三种标记模式一起收掉（提示条 / 面板 / 聚光灯 / 格子锁全都复位）。
    /// ★ 退出标记按钮与"页面被导航走"两处都用它 —— 一次收干净，不会漏掉某一样。
    /// </summary>
    private void ExitMarkModes()
    {
        _markMode = false;
        _stickerMode = false;
        _inkMode = false;

        CloseMarkPanel();
        CloseStickerPanel();
        CloseInkPanel();

        UpdateMarkBanner();
        LockCellContent();
        ShowMarkSpotlight(false);
    }

    /// <summary>
    /// 标记模式的"聚光灯"：除表格之外全都压暗，并在表格上方挂一条"你正在标记"。
    ///
    /// ★ 三块遮罩在 XAML 里就摆好了（顶部两行 / 底部一条 / 表格右边那块），
    ///   这里只负责开关 —— 它们跟着布局自适应，不用算坐标，窗口改了大小也不会错位。
    /// ★ 遮罩盖住的地方点不到，所以"只能操作表格"是自然而然的结果，
    ///   不需要逐个按钮去禁用（禁用还会让界面看起来像坏了）。
    /// </summary>
    private void ShowMarkSpotlight(bool on)
    {
        try
        {
            // ★ 左侧导航栏在页面**之外**（它是主窗口的 ShellLayer），
            //   页面里这几块遮罩管不到它，交给主窗口去盖。
            App.Main?.SetPaneSpotlight(on);

            if (on)
            {
                MarkSpotTop.Visibility = Visibility.Visible;
                MarkSpotBottom.Visibility = Visibility.Visible;
                // ★ 原来这里还有一块 MarkSpotRight（盖住"中缝 + 周报表"）：
                //   周报那一列已经取消、表格铺满整宽，右边没有要盖的东西了。
                MarkBanner.Visibility = Visibility.Visible;

                MarkBannerTranslate.Y = -14;   // 提示条从上方滑下来

                var duration = new Duration(TimeSpan.FromMilliseconds(200));
                var storyboard = new Storyboard();

                foreach (var layer in MarkSpotLayers())
                {
                    storyboard.Children.Add(FadeAnimation(layer, 0, 1, duration));
                }

                var slide = new DoubleAnimation
                {
                    From = -14,
                    To = 0,
                    Duration = duration,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };

                Storyboard.SetTarget(slide, MarkBannerTranslate);
                Storyboard.SetTargetProperty(slide, "Y");
                storyboard.Children.Add(slide);

                storyboard.Begin();
                return;
            }

            // 退出：先淡出，**动画跑完再真正藏起来** —— 否则会看到"啪"地一下消失
            var outDuration = new Duration(TimeSpan.FromMilliseconds(160));
            var fadeOut = new Storyboard();

            foreach (var layer in MarkSpotLayers())
            {
                fadeOut.Children.Add(FadeAnimation(layer, layer.Opacity, 0, outDuration));
            }

            fadeOut.Completed += (_, _) =>
            {
                // 动画期间用户又开了一次 → 这次回调作废，别把它收掉
                if (AnyMarkMode) return;

                foreach (var layer in MarkSpotLayers())
                {
                    layer.Visibility = Visibility.Collapsed;
                    layer.Opacity = 1;      // 复位，下次进入重新淡入
                }

                MarkBannerTranslate.Y = 0;
            };

            fadeOut.Begin();
        }
        catch
        {
            // 动画出问题就退成瞬间切换，功能不受影响
            var visibility = on ? Visibility.Visible : Visibility.Collapsed;

            foreach (var layer in MarkSpotLayers())
            {
                layer.Visibility = visibility;
                layer.Opacity = 1;
            }

            MarkBannerTranslate.Y = 0;
        }
    }

    /// <summary>聚光灯那几块遮罩 —— 开 / 关与动画都对着同一份名单，不会漏掉某一块。</summary>
    private UIElement[] MarkSpotLayers() => new UIElement[]
    {
        MarkSpotTop, MarkSpotBottom, MarkBanner,
    };

    /// <summary>
    /// 一段 Opacity 动画。
    /// ★ Opacity 是**合成属性**：动画在 GPU 合成层完成、不触发布局，
    ///   所以哪怕同时动四块遮罩也依然是满帧的流畅（和旁边周报面板同一套做法）。
    /// </summary>
    private static DoubleAnimation FadeAnimation(UIElement target, double from, double to, Duration duration)
    {
        var fade = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = duration,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        Storyboard.SetTarget(fade, target);
        Storyboard.SetTargetProperty(fade, "Opacity");

        return fade;
    }

    /// <summary>
    /// 右侧窗口里的「标记」界面：先让用户选一种标记方式。
    ///
    /// ★ 现在三种都能用：
    ///   · 颜色标记 = 原来那套（整表进入"可上色、不可改"，点格子挑颜色）；
    ///   · 贴纸标记 = 同一套机制，点格子挑一个小图标贴上（见 SetStickerMode）；
    ///   · 手绘标记 = 同一套机制，点格子就在那一格里写字 / 画圈（见 SetInkMode
    ///     与 ShowInkPanel，2026-10-15 新增）。
    ///   ★ 三种**互斥**：进任何一种，另外两种自动退出 —— 否则"点一下到底做什么"说不清。
    /// ★ 「高斯标记」按需求已移除（试过两版做法都不理想：Composition 的 backdrop
    ///   抓不到格子里的字；AcrylicBrush 在有些机器上构造就抛异常，会把整张表带崩）。
    ///
    /// ★★ 2026-10-15：未激活时整块换成"要激活才能用"（见 Services/Activation）。
    ///   ★ 拦在**这里**（而不是拦在菜单项的点击上）是因为：菜单是"鼠标划上去就展开"的，
    ///     在划过去的那一下跳走会把用户搞懵；换成一块写着原因的卡片就没事了 ——
    ///     他看得见"这块要激活"，想用就点卡片上那个「去激活」。
    /// </summary>
    private UIElement BuildMarkPanel()
    {
        var panel = new StackPanel { Spacing = 8, Width = 330 };

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("mark.title"),
            FontSize = 15,
        });

        var status = new TextBlock
        {
            Text = Loc.T("mark.hint"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Hint(),
        };

        // ① 颜色标记：进入"聚光灯"模式 —— 面板收掉、除表格外全暗、表格上方挂一条提示
        panel.Children.Add(MarkOption(
            Symbol.Highlight,
            Loc.T("mark.color"),
            Loc.T("mark.colorHint"),
            () =>
            {
                // ★ 先开标记模式（遮罩与提示条会一起亮起来），再收面板 ——
                //   面板留在这儿只会挡住已经压暗的区域。
                SetMarkMode(true);

                // ★ 推迟一拍再**整套**收起（列表连同右侧窗口，见 HideAdvancedList）：
                //   这个点击就发生在面板自己的按钮上，立刻把面板拆掉等于在事件处理途中
                //   删掉事件源 —— 缓一拍最稳。
                //   ★ 2026-10-15 按用户要求：进标记时「高定操作」那个列表也要收掉
                //     （原来只收右侧窗口，列表会一直杵在左边挡着表格）。
                DispatcherQueue.TryEnqueue(HideAdvancedList);
            }));

        // ② 贴纸标记：与颜色标记同一套"聚光灯"，只是点格子挑的是小图标而不是颜色
        panel.Children.Add(MarkOption(
            Symbol.Emoji,
            Loc.T("mark.sticker"),
            Loc.T("mark.stickerHint"),
            () =>
            {
                // 与颜色标记同样的次序：先开模式（遮罩与提示条亮起来），再缓一拍整套收起
                SetStickerMode(true);
                DispatcherQueue.TryEnqueue(HideAdvancedList);
            }));

        // ③ 手绘标记（2026-10-15 做好）：与前两种同一套"聚光灯 + 锁格子"，
        //    点格子就在**那一格里**随手写 / 画（见 SetInkMode 与 ShowInkPanel）。
        panel.Children.Add(MarkOption(Symbol.Edit, Loc.T("mark.draw"),
            Loc.T("mark.drawHint"),
            () =>
            {
                SetInkMode(true);
                DispatcherQueue.TryEnqueue(HideAdvancedList);
            }));

        panel.Children.Add(status);

        return panel;
    }

    /// <summary>标记方式列表里的一个条目：图标 + 名称 + 一句说明，整块可点。</summary>
    private static Button MarkOption(Symbol icon, string title, string hint, Action onClick)
    {
        var button = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10, 8, 10, 8),
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };

        row.Children.Add(new SymbolIcon
        {
            Symbol = icon,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(new TextBlock { Text = title });
        text.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 11,
            Foreground = Hint(),
            TextWrapping = TextWrapping.Wrap,
        });
        row.Children.Add(text);

        button.Content = row;
        button.Click += (_, _) => onClick();

        return button;
    }

    // ★ 「还没做的标记方式」那个小助手（ComingSoon）已经删掉 ——
    //   2026-10-15 手绘标记做好之后，这块面板里**三种方式都能用了**，
    //   没有"点了只弹一句正在开发中"的条目了（词条 mark.comingSoon 留着不影响）。

    // ============================================================
    //  反馈
    // ============================================================

    /// <summary>
    /// 工具条上的「反馈」：**在主窗口里打开「反馈」层**
    /// （见 MainWindow.xaml 的 FeedbackLayer，内容那一页是 Views/FeedbackPage）。
    ///
    /// ★★ 2026-10 按用户要求改的：原来这里弹一个 ContentDialog 写一段话，
    ///    后来整页按**微软反馈中心**的样子重做（大标题 → 三张类型卡片
    ///    「提出建议 / 报告问题 / 给予称赞」→ 账号那一行 → 「其他反馈与支持选项」）；
    ///    ★ 现在再进一步：这一整页**既不是整页导航、也不是独立窗口**，
    ///      而是主窗口里的一层浮层（见 MainWindow.ShowFeedback）——
    ///      关掉就回到原来的地方，窗口位置与大小都不动。
    ///    填写的字段与提交接口都没变（见 FeedbackPage.Submit_Click）。
    ///
    /// ★ 两端都留着这个按钮：学生也会遇到问题（按钮点不动、分数不对、看不清），
    ///   以前他们没有任何渠道说。
    /// </summary>
    private void Feedback_Click(object sender, RoutedEventArgs e) => App.Main?.ShowFeedback();

    // ★ 2026-12-05：「支持开发」（捐赠入口）已从本页工具条**移除**，
    //   改放到「设置 → 软件信息」里（见 SettingsPage 的 DonateButton / Donate_Click）。

    // ★ 2026-11-27：学生端的「反馈」入口与它上方那个提示气泡**不在这里**，
    //   已经挪到学生首页右侧功能栏的下方（见 StudentHubPage 的 HubFeedback 相关控件与
    //   StartStudentFeedbackTip）。表格页只保留老师端工具条上那个「反馈」。

    /// <summary>
    /// 语音进标记模式时把「高定操作」那两扇窗收掉 —— 和手动点进去时一个效果
    /// （手动那条路走的是 HideAdvancedList，这里直接调同一个，失败也不影响标记本身）。
    /// </summary>
    private void HideAdvancedListSilently()
    {
        try { HideAdvancedList(); } catch { }
    }

    /// <summary>
    /// 提示条上的「退出标记」：退出标记模式，并**把进来之前的那一屏原样恢复出来** ——
    /// 用户是从「高定操作 → 标记」进来的，退出去自然还回到那儿。
    ///
    /// ★ 2026-10-15 按用户要求补齐"两块都要回来"：
    ///   ①「高定操作」功能列表（左边那个）要重新展开；
    ///   ② 列表右侧的「标记方式」面板要跟着摆出来，对勾回到「标记」这一项。
    ///   （原来只恢复了右侧窗口，列表是空的，看着像"找不到刚才那一步了"。）
    ///
    /// ★ 顺序不能反：先开列表、再开右侧窗口 —— 右侧窗口的位置是**紧贴列表右边缘**
    ///   算出来的（见 ApplyDetailGeometry），列表没开就会按"按钮正下方"那套兜底算法摆，
    ///   位置会错一截。
    /// </summary>
    private void ExitMark_Click(object sender, RoutedEventArgs e)
    {
        ExitMarkModes();

        try
        {
            // ① 功能列表照旧展开（已经开着就别再放一次展开动画，免得闪一下）
            if (!AdvancedListPopup.IsOpen) ShowAdvancedList();

            // ② 右侧的「标记方式」面板贴回来，对勾回到「标记」
            CheckAdvancedMenu("mark");
            _advancedShownKey = "mark";
            ShowDetailPanel(BuildMarkPanel());
        }
        catch
        {
            // 恢复不出来也不该把页面卡在异常里
        }
    }

    /// <summary>按当前模式收紧 / 放开格子内部的交互（两种标记模式共用同一套锁）。</summary>
    private void LockCellContent()
    {
        foreach (var cell in _headerCells)
        {
            if (cell.Child is not null) cell.Child.IsHitTestVisible = !AnyMarkMode;
        }

        foreach (var column in _bodyCellsByColumn)
        {
            foreach (var cell in column)
            {
                if (cell.Child is not null) cell.Child.IsHitTestVisible = !AnyMarkMode;
            }
        }
    }

    /// <summary>
    /// 在某个格子旁边弹出**小型色板**。
    /// student 为 null 表示这一格是表头 —— 表头不属于任何学生，颜色按列 key 单独存。
    ///
    /// ★ 面板就一块色板（6 列 × 2 行 = 12 色）+ 一行按钮，宽度不到 220 ——
    ///   贴着格子弹出来也不挡表格。选色是"点一下色块"，不用去拖色环慢慢调。
    /// ★★ 点一下色块**当场就上色**（实时预览，2026-10-15 按用户要求）：
    ///   面板**不关**，可以连着点几个颜色挑到满意为止；
    ///   「确定」只是把面板收起来（颜色早就落上了），「恢复原色」才是清除。
    /// </summary>
    private void ShowMarkPanel(FrameworkElement cell, JsonObject? student, string colKey)
    {
        if (_sheet is null) return;
        if (!CanMarkColumn(colKey)) return;

        CloseMarkPanel();

        var current = student is null
            ? _sheet.GetHeaderMark(colKey)
            : _sheet.GetCellMark(QuantSheet.AsLong(student["id"]), colKey);

        var palette = new Grid { ColumnSpacing = 6, RowSpacing = 6 };

        for (var column = 0; column < 6; column++)
        {
            palette.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        palette.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        palette.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 当前选中的色值：这一格本来没颜色的话，默认落在第一个色块上
        var selected = current.Length > 0 ? current : MarkPalette[0].Hex;
        var swatches = new List<Border>();

        for (var i = 0; i < MarkPalette.Length; i++)
        {
            var (hex, name) = MarkPalette[i];

            var swatch = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(5),
                Background = MarkBrush(hex),
                BorderBrush = TableLine,
                BorderThickness = new Thickness(1),
            };

            ToolTipService.SetToolTip(swatch, name);

            var picked = hex;
            swatch.Tapped += (_, _) =>
            {
                selected = picked;
                HighlightSwatches(swatches, selected);

                // ★ 实时上色：点一下，格子当场变成这个颜色（面板留着，可以接着试别的）
                SetMarkColor(student, colKey, selected);
            };

            Grid.SetColumn(swatch, i % 6);
            Grid.SetRow(swatch, i / 6);
            palette.Children.Add(swatch);
            swatches.Add(swatch);
        }

        HighlightSwatches(swatches, selected);

        // 恢复原色：把这一格从"有标记色"退回"原本的样子"（等于清掉这一格的标记）
        var clear = new Button
        {
            Content = Loc.T("mark.clear"),
            HorizontalAlignment = HorizontalAlignment.Left,
            // ★ 跟着外观走（见 MarkInk）：浅色主题近黑 —— 比默认那支"87% 黑"更清楚；
            //   深色主题近白 —— 原来写死纯黑在深色底上等于看不见。
            Foreground = MarkInk(),
        };
        clear.Click += (_, _) => ApplyMark(student, colKey, "");

        var confirm = new Button
        {
            Content = Loc.T("mark.confirm"),
            Padding = new Thickness(18, 5, 18, 5),
        };

        // 主按钮用系统的强调色样式；取不到就退回默认样式，不影响功能
        try
        {
            if (Application.Current.Resources["AccentButtonStyle"] is Style accent)
            {
                confirm.Style = accent;
            }
        }
        catch
        {
            // 无所谓
        }

        // ★ 「确定」只负责收起面板：颜色在点色块的那一刻就已经落上了
        confirm.Click += (_, _) => CloseMarkPanel();

        var buttons = new Grid { ColumnSpacing = 8 };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(clear, 0);
        Grid.SetColumn(confirm, 1);
        buttons.Children.Add(clear);
        buttons.Children.Add(confirm);

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(palette);
        content.Children.Add(buttons);

        var slide = new TranslateTransform { Y = 8 };

        var card = new Border
        {
            // ★ 底色必须跟着主题走，而且要和系统的文字色是一对：
            //   原来用的是表头色（固定的一支），浅色主题下会出现"深底 + 深字"，
            //   面板里的文字（按钮、色值输入框）几乎看不见。
            //   换成系统卡片色后，浅色主题 = 浅底深字、深色主题 = 深底浅字，自动就对。
            Background = MarkSurfaceBrush(),
            BorderBrush = TableLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            Opacity = 0,                       // 先藏起来，下面 popup 打开后淡入
            RenderTransform = slide,
            Child = content,
        };

        var popup = CreateMarkPopup(card);

        // 摆到格子旁边。★ 坐标必须换算到 XamlRoot 的内容坐标系 ——
        //   Popup 的 HorizontalOffset / VerticalOffset 用的就是这个坐标系。
        try
        {
            if (XamlRoot?.Content is UIElement root)
            {
                var origin = cell.TransformToVisual(root)
                                 .TransformPoint(new Windows.Foundation.Point(0, 0));

                // 按"一块 6×2 色板 + 一行按钮"估算，只用于避让屏幕边缘
                const double panelWidth = 216;
                const double panelHeight = 140;
                var area = XamlRoot.Size;

                popup.HorizontalOffset = Math.Clamp(origin.X, 8,
                    Math.Max(8, area.Width - panelWidth - 8));

                // 优先贴在格子下方；下方放不下就翻到上方
                var below = origin.Y + cell.ActualHeight + 6;
                popup.VerticalOffset = below + panelHeight > area.Height - 8
                    ? Math.Max(8, origin.Y - panelHeight - 6)
                    : below;
            }
        }
        catch
        {
            // 定位失败就按默认位置弹出来 —— 功能不受影响
        }

        // ★ 点中的那一格套上闪烁的选中框（会一直闪到面板关掉为止）——
        //   一眼确认"要改的是这一格"，不用靠面板贴在哪儿去猜。
        StartMarkCellBlink(cell);

        _markPopup = popup;
        popup.IsOpen = true;

        // ★ 原生的"弹出来"的观感：淡入 + 从下方 8px 滑到位。
        //   只动 Opacity 与 TranslateTransform.Y —— 都是合成属性、不触发布局，所以顺。
        //   ★ 必须放在 IsOpen 之后：Popup 的内容这时才真正挂进视觉树，动画才有目标。
        try
        {
            var duration = new Duration(TimeSpan.FromMilliseconds(180));

            var glide = new DoubleAnimation
            {
                From = 8,
                To = 0,
                Duration = duration,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };

            Storyboard.SetTarget(glide, slide);
            Storyboard.SetTargetProperty(glide, "Y");

            var storyboard = new Storyboard();
            storyboard.Children.Add(FadeAnimation(card, 0, 1, duration));
            storyboard.Children.Add(glide);
            storyboard.Begin();
        }
        catch
        {
            // 动画出问题就直接显示，功能不受影响
            card.Opacity = 1;
            slide.Y = 0;
        }
    }

    private void CloseMarkPanel()
    {
        // ★ 闪烁的选中框要跟着面板一起收掉：面板都没了还留个框在原地闪，
        //   就分不清"现在到底还在不在改这一格"了。
        StopMarkCellBlink();

        if (_markPopup is null) return;

        try { _markPopup.IsOpen = false; } catch { }
        _markPopup = null;
    }

    /// <summary>
    /// 把"当前选中的那个色块"标出来。
    /// ★ 只改 BorderBrush / BorderThickness，宽高始终是 26 ——
    ///   所以选中哪一格都不会让整排色块跳一下。
    /// </summary>
    private void HighlightSwatches(List<Border> swatches, string selected)
    {
        for (var i = 0; i < swatches.Count && i < MarkPalette.Length; i++)
        {
            var isSelected = string.Equals(MarkPalette[i].Hex, selected, StringComparison.OrdinalIgnoreCase);

            swatches[i].BorderBrush = isSelected ? MarkAccentBrush() : TableLine;
            swatches[i].BorderThickness = new Thickness(isSelected ? 3 : 1);
        }
    }

    /// <summary>
    /// 点中某一格时，在它四周套一圈**持续闪烁**的强调色描边 ——
    /// 一眼就知道"现在改的是这一格"，不用靠面板贴在哪儿去猜。
    ///
    /// ★ 为什么是"往画布上加一层"而不是改格子自己的边框：
    ///   改 BorderThickness / BorderBrush 属于**布局属性**，动画会让整行重新测量；
    ///   这里动的是 Opacity —— 合成属性，不碰布局，所以满帧。
    /// ★ 这是个 Forever 循环的动画，**必须由 StopMarkCellBlink 收尾**（关面板时），
    ///   否则它会一直闪下去，还一直占着合成资源。
    /// </summary>
    private void StartMarkCellBlink(FrameworkElement cell)
    {
        try
        {
            StopMarkCellBlink();

            var width = cell.ActualWidth;
            var height = cell.ActualHeight;
            if (width <= 0 || height <= 0) return;

            // 画布和格子都在页面坐标系里，直接量出格子在画布上的位置
            var origin = cell.TransformToVisual(MarkPulseLayer)
                             .TransformPoint(new Windows.Foundation.Point(0, 0));

            var outline = new Border
            {
                Width = width,
                Height = height,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(2),
                BorderBrush = MarkAccentBrush(),
                IsHitTestVisible = false,
            };

            Canvas.SetLeft(outline, origin.X);
            Canvas.SetTop(outline, origin.Y);
            MarkPulseLayer.Children.Add(outline);

            // 明 → 暗 → 明：AutoReverse 负责"回"，Forever 负责"不断"，一个来回 1 秒。
            var blink = new DoubleAnimation
            {
                From = 1,
                To = 0.15,
                Duration = new Duration(TimeSpan.FromMilliseconds(500)),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };

            Storyboard.SetTarget(blink, outline);
            Storyboard.SetTargetProperty(blink, "Opacity");

            var storyboard = new Storyboard();
            storyboard.Children.Add(blink);
            storyboard.Begin();

            _markBlinkStoryboard = storyboard;
        }
        catch
        {
            // 框画不出来不影响标记本身
        }
    }

    /// <summary>停掉闪烁的选中框，并把画布清干净。</summary>
    private void StopMarkCellBlink()
    {
        try { _markBlinkStoryboard?.Stop(); } catch { }

        _markBlinkStoryboard = null;

        try { MarkPulseLayer.Children.Clear(); } catch { }
    }

    /// <summary>光环用的强调色（取不到就用品牌蓝兜底）。</summary>
    private static Brush MarkAccentBrush()
    {
        try
        {
            if (Application.Current.Resources["AccentFillColorDefaultBrush"] is Brush brush)
            {
                return brush;
            }
        }
        catch
        {
            // 取不到就用下面那支
        }

        return new SolidColorBrush(ReportBrandBlue);
    }

    /// <summary>
    /// 标记面板（颜色 / 贴纸）的底色 —— **跟着软件自己选的外观走**（浅色 / 深色）。
    ///
    /// ★ 为什么不从 Application.Current.Resources 里取那几支系统表面色：
    ///   软件的主题是设在**主窗口的根元素**上的（MainWindow 里改 RootGrid.RequestedTheme，
    ///   见 ApplyTheme），而 Application 级资源是按"应用主题"（多半是跟随系统）求值的 ——
    ///   用户把软件选成浅色、系统却是深色时，取回来的就是深色底，
    ///   表现就是"面板不跟着软件外观变"。
    /// ★ 所以这里直接按**本页实际生效的主题**（TrimIsDark ← ActualTheme）自己算颜色：
    ///   浅色给白底、深色给深灰底，不依赖任何资源字典，永远和软件的外观一致
    ///   （和表格里的 TrimInk / TrimLine 那几支是同一个口径）。
    /// ★ 必须是不透明色：半透明会把下面的表格透出来（数字、格线糊在面板文字上）。
    /// </summary>
    private Brush MarkSurfaceBrush() => new SolidColorBrush(TrimIsDark
        ? Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B)
        : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));

    /// <summary>
    /// 标记面板里「恢复原色」/「揭掉」这两个按钮的文字色。
    /// ★ 跟着外观走：浅色主题近黑、深色主题近白。
    ///   （原来写死纯黑 —— 浅色下确实清楚，但切到深色主题就是黑字压深灰底，等于看不见。）
    /// </summary>
    private SolidColorBrush MarkInk() => new(TrimIsDark
        ? Color.FromArgb(0xFF, 0xF2, 0xF2, 0xF2)
        : Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1B));

    /// <summary>
    /// 建一个"贴着格子弹出的小卡片"用的 Popup —— 颜色面板与贴纸面板共用这一处：
    /// 挂到本页的 XamlRoot、点别处自动关，并且**显式把软件选的外观套上去**。
    ///
    /// ★ 为什么必须显式套一次：Popup 是**另一棵可视树**，主窗口根元素上设的
    ///   RequestedTheme 管不到它 —— 不设的话它只跟随**系统**主题；用户把软件选成浅色、
    ///   系统却是深色时，面板里就成了"深色主题的按钮 + 浅色的面板底"，字和底撞在一起。
    ///   （托盘浮窗用的是同一套做法，见 Services/Appearance.ApplyThemeTo。）
    /// </summary>
    private Microsoft.UI.Xaml.Controls.Primitives.Popup CreateMarkPopup(Border card)
    {
        var popup = new Microsoft.UI.Xaml.Controls.Primitives.Popup
        {
            XamlRoot = XamlRoot,
            Child = card,
            IsLightDismissEnabled = true,      // 点别处自动关掉（原生行为）
        };

        Appearance.ApplyThemeTo(popup, _state.Settings.Theme);

        return popup;
    }

    /// <summary>「恢复原色」用：上色（color 为空 = 清除）之后把面板收掉。</summary>
    private void ApplyMark(JsonObject? student, string colKey, string color)
    {
        SetMarkColor(student, colKey, color);
        CloseMarkPanel();
    }

    /// <summary>
    /// 给一格上色（color 为空 = 清除）：立刻重画那一格 + 排队保存，**不动面板**。
    /// ★ 单独拆出来是为了"实时上色"（2026-10-15 按用户要求）：
    ///   色板上点一下色块就调这里 —— 格子当场变色，面板留着，
    ///   可以连着试几个颜色，挑到满意再点「确定」收起来。
    /// </summary>
    private void SetMarkColor(JsonObject? student, string colKey, string color)
    {
        if (_sheet is null) return;
        if (!CanMarkColumn(colKey)) return;

        var columnIndex = _columnSlots.FindIndex(slot => slot.Key == colKey);
        if (columnIndex < 0) return;

        if (student is null)
        {
            _sheet.SetHeaderMark(colKey, color);

            if (columnIndex < _headerCells.Count)
            {
                _headerCells[columnIndex].Background =
                    color.Length > 0 ? MarkBrush(color) : HeaderBg;
            }
        }
        else
        {
            _sheet.SetCellMark(QuantSheet.AsLong(student["id"]), colKey, color);

            var rowIndex = _sheet.Students.IndexOf(student);
            if (rowIndex >= 0 && columnIndex < _bodyCellsByColumn.Count
                && rowIndex < _bodyCellsByColumn[columnIndex].Count)
            {
                var cell = _bodyCellsByColumn[columnIndex][rowIndex];
                cell.Background = color.Length > 0
                    ? MarkBrush(color)
                    : (ClassQuant.IsRowFlagged(student) ? RowAlertBrush : CellFill);
            }
        }

        // 走原有的防抖保存：400ms 后上传。服务端把整份 JSON 原样存取，
        // 所以标记会跟着表格一起落到服务器，换台电脑打开也在。
        // ★ 实时上色会连点几次，但保存是 400ms 防抖的，实际只传最后一次。
        MarkDirty();
    }

    /// <summary>标记色 → 画笔（同一色值复用同一支，免得每次重绘都新建对象）。</summary>
    private SolidColorBrush MarkBrush(string hex)
    {
        if (_markBrushes.TryGetValue(hex, out var cached)) return cached;

        var brush = new SolidColorBrush(ColorFromHex(hex));
        _markBrushes[hex] = brush;
        return brush;
    }

    /// <summary>"#RRGGBB" → 颜色。写坏的值一律当透明色，不让渲染抛异常。</summary>
    private static Windows.UI.Color ColorFromHex(string hex)
    {
        var text = (hex ?? "").Trim().TrimStart('#');
        if (text.Length != 6) return Microsoft.UI.Colors.Transparent;

        try
        {
            return Windows.UI.Color.FromArgb(
                255,
                Convert.ToByte(text.Substring(0, 2), 16),
                Convert.ToByte(text.Substring(2, 2), 16),
                Convert.ToByte(text.Substring(4, 2), 16));
        }
        catch
        {
            return Microsoft.UI.Colors.Transparent;
        }
    }

    // ============================================================
    //  贴纸（老师端逐格贴一个小图标）
    // ------------------------------------------------------------
    //  ★ 与「颜色标记」完全平行的一套：同样的"聚光灯 + 锁住格子"、
    //    同样的"点格子弹一个小面板"，只是把"挑颜色"换成"挑一张贴纸"。
    //    数据存在 sheet 的 marks.stickers 里（见 Models/QuantSheet），
    //    跟着整张表的 JSON 一起落盘 / 同步，一个字都不用额外改。
    // ============================================================

    /// <summary>贴纸面板里候选的小图标（一屏摆满，不用翻页）。</summary>
    private static readonly string[] StickerPalette =
    {
        "⭐", "🌸", "🌹", "❤️", "👍", "✅",
        "❗", "⚠️", "🔥", "🎉", "😀", "🐢",
    };

    // ★ 这里原来有一个 StickerHostTag（贴纸专用托架的标记）——
    //   2026-10-15 手绘标记加进来时，托架扩成了通用的（见 CellHostTag）：
    //   手绘与贴纸共用同一个托架，各占一层，标记也统一成那一个。

    /// <summary>画贴纸那个 Emoji 的字型（WinUI 默认字型画不出彩色 Emoji）。</summary>
    private static readonly FontFamily StickerFont = new("Segoe UI Emoji");

    /// <summary>
    /// 在某个格子旁边弹出**小型贴纸板**。student 为 null 表示这一格是表头。
    /// ★ 点一张贴纸就**立刻贴上**并关掉面板 —— 贴纸不像颜色有深浅可言，
    ///   没什么可挑的；想揭掉就按最下面那个「揭掉」。
    /// </summary>
    private void ShowStickerPanel(FrameworkElement cell, JsonObject? student, string colKey)
    {
        if (_sheet is null) return;
        if (!CanMarkColumn(colKey)) return;

        CloseStickerPanel();
        CloseMarkPanel();

        var current = student is null
            ? _sheet.GetHeaderSticker(colKey)
            : _sheet.GetCellSticker(QuantSheet.AsLong(student["id"]), colKey);

        var palette = new Grid { ColumnSpacing = 4, RowSpacing = 4 };

        for (var column = 0; column < 6; column++)
        {
            palette.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        palette.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        palette.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < StickerPalette.Length; i++)
        {
            var icon = StickerPalette[i];
            var picked = icon;

            var button = new Button
            {
                Content = new TextBlock
                {
                    Text = icon,
                    FontFamily = StickerFont,
                    FontSize = 18,
                },
                Width = 36,
                Height = 36,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };

            // 这一格现在贴的就是它 → 描一圈强调色边，一眼看出"当前是这张"
            if (string.Equals(current, icon, StringComparison.Ordinal))
            {
                button.BorderThickness = new Thickness(2);
                button.BorderBrush = MarkAccentBrush();
            }

            button.Click += (_, _) => ApplySticker(student, colKey, picked);

            Grid.SetColumn(button, i % 6);
            Grid.SetRow(button, i / 6);
            palette.Children.Add(button);
        }

        var remove = new Button
        {
            Content = Loc.T("mark.stickerRemove"),
            HorizontalAlignment = HorizontalAlignment.Left,
            // ★ 与色板里的「恢复原色」一致：跟着外观走（见 MarkInk）
            Foreground = MarkInk(),
        };
        remove.Click += (_, _) => ApplySticker(student, colKey, "");

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            Text = Loc.T("mark.stickerPick"),
            FontSize = 12,
            Foreground = Hint(),
        });
        content.Children.Add(palette);
        content.Children.Add(remove);

        _stickerPopup = ShowCellPopup(cell, content, 258, 152);
    }

    /// <summary>收掉贴纸面板（并顺手停掉那一格的闪烁选中框）。</summary>
    private void CloseStickerPanel()
    {
        // 闪烁的选中框与颜色面板共用一块画布，这里也要一起收
        StopMarkCellBlink();

        if (_stickerPopup is null) return;

        try { _stickerPopup.IsOpen = false; } catch { }
        _stickerPopup = null;
    }

    // ============================================================
    //  手绘标记（2026-10-15 新增）
    // ------------------------------------------------------------
    //  老师拿笔（或手指、鼠标）在**格子里**写字 / 画图 / 圈画。
    //
    //  ★★ 为什么画在一块"放大板"上，而不是直接在格子里画：
    //    · 格子只有几十像素高，手指在上面写一个字都写不下；
    //    · 更硬的一条：格子套在表格的 ScrollViewer 里，用手指在格子上拖，
    //      手势会先被滚动容器拿去滚表格 —— 画不成。把画板放进 Popup
    //      （另一棵可视树、不在那个滚动条里）就没有这回事了。
    //    · 画板按**格子的长宽比**开（见 ShowInkPanel），所以你是在
    //      "同一个形状"上画；坐标是归一化的，画完缩回格子里位置一样。
    //
    //  ★ 存储见 Models/QuantSheet 的 marks.ink：跟着整张表的 JSON 一起
    //    落盘 / 同步，服务端一个字都不用改（与颜色、贴纸完全一样）。
    // ============================================================

    /// <summary>
    /// 手绘的候选颜色：4 列 × 2 行。
    /// ★ 与颜色标记那套（MarkPalette，全是浅色打底）**不是同一套**：
    ///   那是给格子打底的、越浅越好；这里是**笔**，得能在格子上看得清 ——
    ///   所以是一组饱和色，另外配上黑与白（深色主题的格子上照样能写）。
    /// </summary>
    private static readonly (string Hex, string Name)[] InkPalette =
    {
        ("#1B1B1B", "黑"), ("#FFFFFF", "白"), ("#E53935", "红"), ("#1E88E5", "蓝"),
        ("#43A047", "绿"), ("#FB8C00", "橙"), ("#8E24AA", "紫"), ("#EC407A", "粉"),
    };

    /// <summary>笔的粗细（在**画板**上的像素宽；缩回格子里时会按比例收敛，见 InkThicknessInCell）。</summary>
    private static readonly (double Width, string Key)[] InkWidths =
    {
        (2.5, "mark.inkThin"),
        (4.5, "mark.inkMid"),
        (7.5, "mark.inkThick"),
    };

    /// <summary>
    /// 画板的宽度（逻辑像素）。
    /// ★ 高度**不写死**：按这一格实际的长宽比算（见 ShowInkPanel）——
    ///   于是画板与格子形状一致，画的时候看到的就是收起来之后的样子。
    /// </summary>
    private const double InkBoardWidth = 480;

    /// <summary>
    /// 在某个格子旁边弹出**手绘画板**（2026-10-15 新增）。student 为 null 表示这一格是表头。
    ///
    /// ★ 全程**实时保存**：每画完一笔（以及撤销 / 全部擦掉）就把整份笔迹写回表格并排队上传。
    ///   这样即使面板被意外关掉、或者直接关掉软件，已经画好的也不会丢。
    /// ★ 画完点「完成」收起面板；点别处（Popup 的 IsLightDismissEnabled）也一样。
    /// </summary>
    private void ShowInkPanel(FrameworkElement cell, JsonObject? student, string colKey)
    {
        if (_sheet is null) return;
        if (!CanMarkColumn(colKey)) return;

        CloseInkPanel();
        CloseMarkPanel();
        CloseStickerPanel();

        var studentId = student is null ? 0L : QuantSheet.AsLong(student["id"]);
        var saved = student is null ? _sheet.GetHeaderInk(colKey) : _sheet.GetCellInk(studentId, colKey);

        // 这一格现在的笔迹。★ 全程只改这一份，每画完一笔就整份写回表格（见 Persist）。
        var strokes = saved?.DeepClone() as JsonArray ?? new JsonArray();

        // ---- 画板尺寸：与格子同一个长宽比（画的时候就是收起来之后的样子）----
        var cellWidth = cell.ActualWidth > 1 ? cell.ActualWidth : 120;
        var cellHeight = cell.ActualHeight > 1 ? cell.ActualHeight : 40;
        var boardWidth = InkBoardWidth;
        var boardHeight = Math.Clamp(boardWidth * (cellHeight / cellWidth), 150, 420);

        // ---- 画板底色：**就是这一格的底色** ----
        //   ★ 用自己的底色而不是固定白纸：格子上已经上过色、或者深色主题时，
        //     这里看到的与收起来之后**一样**，不会出现"白纸上写得挺好、贴上去看不见"。
        //   ★ 参数类型是 FrameworkElement（三个面板共用同一套定位），所以这里要转回 Border
        //     才读得到 Background —— 转不了（理论上不会）就用面板底色兜底。
        var boardBackground = (cell as Border)?.Background as Brush ?? MarkSurfaceBrush();

        // 两层画布：已画好的（committed）与正在画的那一笔（draft）。
        // ★ 分开是有原因的：已画好的层每次重画要整层清空（见 DrawInk），
        //   正在画的那一笔不能被它顺手清掉。
        var committed = new Canvas { IsHitTestVisible = false };
        var draft = new Canvas { IsHitTestVisible = false };

        var board = new Grid
        {
            Width = boardWidth,
            Height = boardHeight,
            Background = boardBackground,
        };
        board.Children.Add(committed);
        board.Children.Add(draft);

        var boardFrame = new Border
        {
            BorderBrush = TableLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Child = board,
        };

        // ---- 当前这一笔用什么颜色、多粗 ----
        var color = InkPalette[0].Hex;
        var penWidth = InkWidths[1].Width;

        // ---- 写回表格 ----
        //   写的是**这一份**（模型内部会存副本），并让格子里当场跟着变 ——
        //   面板挡着看不全，但一收起来就是对的。
        void Persist()
        {
            if (student is null) _sheet.SetHeaderInk(colKey, strokes);
            else _sheet.SetCellInk(studentId, colKey, strokes);

            // 走原有的防抖保存：400ms 后随整张表一起上传，换台电脑打开也还在
            MarkDirty();

            try
            {
                if (cell is Border border)
                {
                    if (strokes.Count == 0) ClearInkLayer(border);
                    else DressInk(border, strokes);
                }
            }
            catch
            {
                // 格子上画不出来不影响这一笔画本身（数据已经写进去了）
            }
        }

        // ---- 正在画的那一笔 ----
        Polyline? live = null;
        uint activePointer = 0;

        void FinishStroke()
        {
            var polyline = live;
            live = null;
            activePointer = 0;

            if (polyline is null) return;

            draft.Children.Remove(polyline);

            var width = board.ActualWidth > 1 ? board.ActualWidth : boardWidth;
            var height = board.ActualHeight > 1 ? board.ActualHeight : boardHeight;

            // ★ 存的是归一化坐标（0~1）：格子多宽多窄都落在同一个相对位置
            var points = new JsonArray();
            foreach (var point in polyline.Points)
            {
                points.Add(Math.Round(Math.Clamp(point.X / width, 0, 1), 4));
                points.Add(Math.Round(Math.Clamp(point.Y / height, 0, 1), 4));
            }

            // 只有一个点（点了一下没动）：当误触丢掉，不留一个看不见的"点"
            if (points.Count < 4) return;

            strokes.Add(new JsonObject
            {
                ["c"] = color,
                ["w"] = penWidth,
                ["p"] = points,
            });

            RenderInk(committed, strokes);
            Persist();
        }

        void CancelStroke()
        {
            if (live is not null) draft.Children.Remove(live);
            live = null;
            activePointer = 0;
        }

        board.PointerPressed += (_, e) =>
        {
            if (live is not null) return;

            var point = e.GetCurrentPoint(board);

            // 鼠标只认左键（右键 / 中键不画）；手指与触控笔一律认
            if (point.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
                && !point.Properties.IsLeftButtonPressed)
            {
                return;
            }

            activePointer = e.Pointer.PointerId;
            board.CapturePointer(e.Pointer);

            live = NewInkPolyline(color, penWidth);
            live.Points.Add(point.Position);
            draft.Children.Add(live);

            e.Handled = true;       // 别让这一下再冒泡出去（面板外层的点击关闭）
        };

        board.PointerMoved += (_, e) =>
        {
            if (live is null || e.Pointer.PointerId != activePointer) return;

            live.Points.Add(e.GetCurrentPoint(board).Position);
            e.Handled = true;
        };

        board.PointerReleased += (_, e) =>
        {
            if (live is null || e.Pointer.PointerId != activePointer) return;

            board.ReleasePointerCapture(e.Pointer);
            FinishStroke();

            e.Handled = true;
        };

        // 被系统打断 / 指针被别的控件抢走：这一笔就当没画（不半路落一个奇怪的形状）
        board.PointerCanceled += (_, _) => CancelStroke();

        // ★ 指针捕获丢了也要收尾：松手时 ReleasePointerCapture 会走到这里，
        //   而 FinishStroke 自己是幂等的（live 已经置空就直接返回）。
        board.PointerCaptureLost += (_, _) => FinishStroke();

        // ---- 工具条 ----
        var content = new StackPanel { Spacing = 8 };

        content.Children.Add(new TextBlock { Text = Loc.T("mark.inkTitle"), FontSize = 14 });

        content.Children.Add(new TextBlock
        {
            Text = Loc.T("mark.inkTip"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Hint(),
            MaxWidth = boardWidth,
        });

        content.Children.Add(boardFrame);

        // ① 笔的颜色
        content.Children.Add(new TextBlock
        {
            Text = Loc.T("mark.inkColor"),
            FontSize = 12,
            Foreground = Hint(),
        });

        var swatchGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (var i = 0; i < 4; i++)
        {
            swatchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        swatchGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        swatchGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var swatches = new List<Border>();

        for (var i = 0; i < InkPalette.Length; i++)
        {
            var hex = InkPalette[i].Hex;

            var swatch = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(4),
                Background = InkBrush(hex),
                BorderBrush = TableLine,
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                // ★ 悬停提示用**附加属性**的写法（ToolTipService.SetToolTip）——
                //   它不是普通属性，写在对象初始化器里那套 `X = {...}` 语法编不过。
                Tag = hex,
            };

            ToolTipService.SetToolTip(swatch, InkPalette[i].Name);

            swatch.Tapped += (_, _) =>
            {
                color = hex;
                HighlightInkSwatches(swatches, hex);
            };

            swatches.Add(swatch);

            Grid.SetColumn(swatch, i % 4);
            Grid.SetRow(swatch, i / 4);
            swatchGrid.Children.Add(swatch);
        }

        HighlightInkSwatches(swatches, color);

        content.Children.Add(swatchGrid);

        // ② 笔的粗细
        content.Children.Add(new TextBlock
        {
            Text = Loc.T("mark.inkWidth"),
            FontSize = 12,
            Foreground = Hint(),
        });

        var widthRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var widthButtons = new List<Button>();

        foreach (var (thickness, key) in InkWidths)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = Loc.T(key), FontSize = 12 },
                Padding = new Thickness(14, 4, 14, 4),
                MinWidth = 0,
            };

            var picked = thickness;

            button.Click += (_, _) =>
            {
                penWidth = picked;
                HighlightInkWidths(widthButtons, penWidth);
            };

            widthButtons.Add(button);
            widthRow.Children.Add(button);
        }

        HighlightInkWidths(widthButtons, penWidth);
        content.Children.Add(widthRow);

        // ③ 撤销 / 全部擦掉 / 完成
        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        var undo = new Button { Content = Loc.T("mark.inkUndo"), Padding = new Thickness(14, 6, 14, 6) };
        undo.Click += (_, _) =>
        {
            if (strokes.Count == 0) return;

            strokes.RemoveAt(strokes.Count - 1);
            RenderInk(committed, strokes);
            Persist();
        };

        var clear = new Button
        {
            Content = Loc.T("mark.inkClear"),
            Padding = new Thickness(14, 6, 14, 6),
            Foreground = MarkInk(),
        };
        clear.Click += (_, _) =>
        {
            if (strokes.Count == 0) return;

            strokes.Clear();
            RenderInk(committed, strokes);
            Persist();
        };

        var done = new Button
        {
            Content = Loc.T("mark.inkDone"),
            Padding = new Thickness(18, 6, 18, 6),
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        // 强调色按钮（与软件别处那几个主按钮同一支）——取不到就退回普通按钮
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accent)
            && accent is Style accentStyle)
        {
            done.Style = accentStyle;
        }

        done.Click += (_, _) => CloseInkPanel();

        actionRow.Children.Add(undo);
        actionRow.Children.Add(clear);
        actionRow.Children.Add(done);

        content.Children.Add(actionRow);

        // ---- 把已经画好的笔迹先摆上来 ----
        _inkPopup = ShowCellPopup(cell, content,
            panelWidth: boardWidth + 50,
            panelHeight: boardHeight + 240);

        // ★ 画布要先有真实尺寸才能画（ActualWidth 这会儿还是 0）——
        //   所以等它摆好之后再画一遍：LayoutUpdated 只跑一次就摘掉。
        void FirstPaint(object? sender, object e)
        {
            board.LayoutUpdated -= FirstPaint;
            RenderInk(committed, strokes);
        }

        board.LayoutUpdated += FirstPaint;
    }

    /// <summary>收掉手绘面板（并顺手停掉那一格的闪烁选中框）。</summary>
    private void CloseInkPanel()
    {
        StopMarkCellBlink();

        if (_inkPopup is null) return;

        try { _inkPopup.IsOpen = false; } catch { }
        _inkPopup = null;
    }

    /// <summary>新的一笔：一支粗细 / 颜色都已经设好的折线（点由指针事件往里加）。</summary>
    private static Polyline NewInkPolyline(string color, double thickness) => new()
    {
        Stroke = InkBrush(color),
        StrokeThickness = thickness,
        StrokeLineJoin = PenLineJoin.Round,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        IsHitTestVisible = false,
    };

    /// <summary>把"当前选中的那个颜色"标出来（与颜色标记的色板同一套做法）。</summary>
    private static void HighlightInkSwatches(List<Border> swatches, string selected)
    {
        for (var i = 0; i < swatches.Count && i < InkPalette.Length; i++)
        {
            var picked = string.Equals(InkPalette[i].Hex, selected, StringComparison.OrdinalIgnoreCase);

            swatches[i].BorderBrush = picked ? MarkAccentBrush() : TableLine;
            swatches[i].BorderThickness = new Thickness(picked ? 3 : 1);
        }
    }

    /// <summary>把"当前选中的那个粗细"标出来。</summary>
    private static void HighlightInkWidths(List<Button> buttons, double selected)
    {
        for (var i = 0; i < buttons.Count && i < InkWidths.Length; i++)
        {
            var picked = Math.Abs(InkWidths[i].Width - selected) < 0.01;

            buttons[i].BorderBrush = picked ? MarkAccentBrush() : TableLine;
            buttons[i].BorderThickness = new Thickness(picked ? 2 : 1);
        }
    }


    /// <summary>
    /// 给一格贴上 / 揭掉贴纸（sticker 为空 = 揭掉）。
    /// ★ 直接整表重画：贴纸是"往格子上叠一个角标"，重画才能保证每一格
    ///   （含总分 / 排名这种自动格）当场都画对，不用逐个去补。
    /// </summary>
    private void ApplySticker(JsonObject? student, string colKey, string sticker)
    {
        if (_sheet is null) return;
        if (!CanMarkColumn(colKey)) return;

        if (student is null) _sheet.SetHeaderSticker(colKey, sticker);
        else _sheet.SetCellSticker(QuantSheet.AsLong(student["id"]), colKey, sticker);

        // 走原有的防抖保存：400ms 后随整张表一起上传，换台电脑打开也还在
        MarkDirty();

        CloseStickerPanel();
        RenderTable();
    }

    /// <summary>
    /// 「格子上的覆盖层托架」：一个格子里除了本来的内容，还可能叠着**手绘墨迹**与
    /// **贴纸角标** —— 它们统一放进这一层托架 Grid，位置是固定的：
    ///     0 = 格子本来的内容（文字、−/+ 按钮、输入框…）
    ///     1 = 手绘墨迹层（Canvas，永远不吃点击）
    ///     2 = 贴纸角标（可以没有，永远压在最上面）
    ///
    /// ★★ 为什么必须"先把内容摘下来、再装进托架"（2026-10-15 修的那个 bug）：
    ///   WinUI 里一个元素**同时只能挂在一处**。旧内容这会儿还是这个 Border 的孩子，
    ///   直接 host.Children.Add(旧内容) 会抛 COMException（日志里那句
    ///   "没有检测到已安装的组件"），RenderTable 就断在半路 ——
    ///   界面上的表现正是"贴纸选完什么也不显示"。
    /// ★ 2026-10-15 从"贴纸专用托架"扩成通用托架：手绘也要往格子上叠一层，
    ///   两套各包一层会互相拆台（一个把另一个的内容当成自己的内容搬走）。
    /// </summary>
    private const string CellHostTag = "hy-cell-host";

    /// <summary>托架里那层手绘墨迹的标记（用来在重绘时认出它、复用同一个 Canvas）。</summary>
    private const string InkLayerTag = "hy-ink-layer";

    /// <summary>贴纸角标自己的标记（用来"揭掉"时精确地把它摘下来）。</summary>
    private const string StickerBadgeTag = "hy-sticker-badge";

    /// <summary>取这一格的托架；还没套托架返回 null。</summary>
    private static Grid? CellHostOf(Border cell) =>
        cell.Child is Grid host && host.Tag as string == CellHostTag ? host : null;

    /// <summary>
    /// 取这一格的托架，没有就**当场套一个**（把格子里本来的内容搬进去当第 0 个孩子）。
    /// ★ 格子是空的（Child 为 null）时返回 null —— 没内容可搬，也没什么好叠的。
    /// </summary>
    private static Grid? EnsureCellHost(Border cell)
    {
        if (CellHostOf(cell) is { } existing) return existing;
        if (cell.Child is not UIElement content) return null;

        cell.Child = null;                  // ★ 先摘下来，再放进托架（同一个元素不能挂两处）
        var host = new Grid { Tag = CellHostTag };
        host.Children.Add(content);
        cell.Child = host;
        return host;
    }

    /// <summary>
    /// 给一格"穿/脱"贴纸角标（sticker 为空 = 只把角标摘掉，内容与手绘照旧）。
    /// ★ 角标自己不吃点击（IsHitTestVisible=false）—— 点击仍然落到格子上。
    /// </summary>
    private static void DressSticker(Border cell, string sticker, bool topLeft)
    {
        var host = EnsureCellHost(cell);
        if (host is null) return;

        RemoveStickerBadge(host);           // 先揭掉旧的那一张（换一张 / 揭掉都走这里）

        if (string.IsNullOrEmpty(sticker)) return;

        host.Children.Add(new TextBlock
        {
            Tag = StickerBadgeTag,
            Text = sticker,
            FontFamily = StickerFont,
            FontSize = 12,
            // 稍微往外顶一点，让它落在格子的角上而不是压住格子里的数字
            Margin = topLeft ? new Thickness(-2, -4, 0, 0) : new Thickness(0, -4, -2, 0),
            HorizontalAlignment = topLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        });
    }

    /// <summary>把托架里的贴纸角标摘掉（没有就什么都不做）。</summary>
    private static void RemoveStickerBadge(Grid host)
    {
        for (var i = host.Children.Count - 1; i >= 0; i--)
        {
            if (host.Children[i] is TextBlock text
                && (text.Tag as string) == StickerBadgeTag)
            {
                host.Children.RemoveAt(i);
            }
        }
    }

    /// <summary>格子里的文字块 —— 被托架包住时取里面那一个（贴纸角标与手绘都不是它）。</summary>
    private static TextBlock? CellText(Border cell)
    {
        if (cell.Child is TextBlock only) return only;

        if (CellHostOf(cell) is { Children.Count: > 0 } host
            && host.Children[0] is TextBlock inner)
        {
            return inner;
        }

        return null;
    }

    // ============================================================
    //  手绘：把笔迹画进格子里（2026-10-15 新增）
    // ------------------------------------------------------------
    //  数据在 sheet 的 marks.ink 里（见 Models/QuantSheet.GetCellInk）：
    //  一笔 = { c: 颜色, w: 粗细, p: [x1,y1,x2,y2,…] }，坐标是 **0~1 的归一化值**。
    //
    //  ★ 为什么用 Canvas + Polyline、而不是 InkCanvas：
    //    · 全原生（Polyline 就是系统控件），不引任何库；
    //    · InkCanvas 存的是自己的墨迹格式，塞不进这张表的 JSON、也不好跨机器同步；
    //    · 我们只要"能画、能存、能重放"这三件事，Polyline 刚好够，而且笔画少、开销可以忽略。
    //  ★ 归一化坐标 × 格子实际尺寸 → 点。所以格子变宽变窄、表格缩放、
    //    换台电脑打开，笔迹都落在**同一个相对位置**上。
    // ============================================================

    /// <summary>Canvas → 这一格要画的笔迹（尺寸一变要按新尺寸重画，所以要记着）。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Canvas, JsonArray> InkStrokesOf = new();

    /// <summary>
    /// 把笔迹画到某一格上（strokes 为空则什么都不做，连托架都不建）。
    /// ★ 同一格反复重绘时复用同一个 Canvas（见 InkLayer），不重复往里塞层。
    /// </summary>
    private static void DressInk(Border cell, JsonArray? strokes)
    {
        if (strokes is null || strokes.Count == 0) return;

        var host = EnsureCellHost(cell);
        if (host is null) return;

        var canvas = InkLayer(host);
        if (canvas is null) return;

        RenderInk(canvas, strokes);
    }

    /// <summary>托架里那层墨迹 Canvas；还没建过返回 null（不会顺手建一个）。</summary>
    private static Canvas? FindInkLayer(Grid host)
    {
        for (var i = 0; i < host.Children.Count; i++)
        {
            if (host.Children[i] is Canvas layer && (layer.Tag as string) == InkLayerTag)
            {
                return layer;
            }
        }

        return null;
    }

    /// <summary>
    /// 取托架里那层墨迹 Canvas；没有就**当场插一个**（插在第 1 位 = 内容之后、
    /// 贴纸角标之前，所以角标永远在最上面）。
    /// ★ 这层 Canvas **永远不吃点击**：标记模式下点击必须落到格子本身（见 LockCellContent）。
    /// </summary>
    private static Canvas InkLayer(Grid host)
    {
        if (FindInkLayer(host) is { } existing) return existing;

        var canvas = new Canvas
        {
            Tag = InkLayerTag,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        // ★ 插、不是 Add：Add 会落到贴纸角标之上，把角标盖住
        host.Children.Insert(1, canvas);
        return canvas;
    }

    /// <summary>
    /// 把某一格的画**擦干净**（格子上那层笔迹清空；托架与贴纸角标照旧）。
    /// ★ 与 <see cref="DressInk"/> 的分工：那个是"有笔画就画上去"（空数组直接返回），
    ///   这个是"已经画着的东西要擦掉" —— 擦的时候得先找到那层 Canvas 才能清。
    /// </summary>
    private static void ClearInkLayer(Border cell)
    {
        if (CellHostOf(cell) is not { } host) return;
        if (FindInkLayer(host) is not { } canvas) return;

        InkStrokesOf.Remove(canvas);
        canvas.Children.Clear();
    }

    /// <summary>记下"这层 Canvas 要画什么"并立刻画一遍；之后尺寸一变它自己会重画。</summary>
    private static void RenderInk(Canvas canvas, JsonArray strokes)
    {
        InkStrokesOf.AddOrUpdate(canvas, strokes);

        canvas.SizeChanged -= InkCanvas_SizeChanged;    // 只挂一次（重绘时反复进来）
        canvas.SizeChanged += InkCanvas_SizeChanged;

        DrawInk(canvas);
    }

    /// <summary>格子尺寸变了 → 笔迹要按新尺寸重画一遍（归一化坐标 × 新尺寸）。</summary>
    private static void InkCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Canvas canvas) DrawInk(canvas);
    }

    /// <summary>
    /// 按 Canvas 当前的尺寸，把记着的笔迹全部重画一遍。
    ///
    /// ★ 每一笔都给"粗细"留了上限（<see cref="InkThicknessInCell"/>）：
    ///   笔迹板的尺寸（几百像素）比格子（几十像素）大得多，
    ///   照原样搬过去会把格子糊成一片 —— 这里只是"看得出有这么一笔"，不追求跟手写一样粗。
    /// </summary>
    private static void DrawInk(Canvas canvas)
    {
        canvas.Children.Clear();

        if (!InkStrokesOf.TryGetValue(canvas, out var strokes)) return;

        var width = canvas.ActualWidth;
        var height = canvas.ActualHeight;
        if (width < 2 || height < 2) return;           // 还没摆好（或格子被折叠了）：下次再说

        foreach (var node in strokes)
        {
            if (node is not JsonObject stroke) continue;

            var points = stroke["p"] as JsonArray;
            if (points is null || points.Count < 4) continue;

            var polyline = new Polyline
            {
                Stroke = InkBrush(QuantSheet.AsString(stroke["c"])),
                StrokeThickness = InkThicknessInCell(InkNumber(stroke["w"])),
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false,
            };

            // 点是一对一对给的（x1,y1,x2,y2,…）
            for (var i = 0; i + 1 < points.Count; i += 2)
            {
                polyline.Points.Add(new Windows.Foundation.Point(
                    Math.Clamp(InkNumber(points[i]), -0.2, 1.2) * width,
                    Math.Clamp(InkNumber(points[i + 1]), -0.2, 1.2) * height));
            }

            canvas.Children.Add(polyline);
        }
    }

    /// <summary>
    /// 笔迹在**格子里**用的粗细：按"笔迹板上的粗细"折半，并且夹在 1.5~4 之间。
    /// ★ 为什么不是原样搬：笔迹板有好几百像素宽、格子只有几十 ——
    ///   原样搬过来要么细得看不见、要么粗得把格子里的字糊住。这个区间两头都照顾到了。
    /// </summary>
    private static double InkThicknessInCell(double boardThickness) =>
        Math.Clamp(boardThickness * 0.6, 1.5, 4);

    /// <summary>笔的颜色 → 画笔（同一色值复用同一支；取坏的值一律当黑色）。</summary>
    private static SolidColorBrush InkBrush(string hex)
    {
        var color = ColorFromHex(hex);
        if (color.A == 0) color = Microsoft.UI.Colors.Black;   // 空串 / 写坏的值 → 黑色
        return new SolidColorBrush(color);
    }

    /// <summary>取 JSON 里的一个数（缺失 / 类型不对一律当 0，绝不抛异常）。</summary>
    private static double InkNumber(System.Text.Json.Nodes.JsonNode? node)
    {
        var text = QuantSheet.AsString(node);
        return double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
    }

    /// <summary>
    /// 把一块内容做成"贴着格子弹出"的小卡片面板：摆位、给这一格套上闪烁的选中框、
    /// 淡入 + 从下方滑到位。颜色面板与贴纸面板共用这一套（见 ShowMarkPanel / ShowStickerPanel）。
    /// ★ 参数是估算出来的宽高，只用于避让屏幕边缘。
    /// </summary>
    private Microsoft.UI.Xaml.Controls.Primitives.Popup? ShowCellPopup(
        FrameworkElement cell, UIElement content, double panelWidth, double panelHeight)
    {
        var slide = new TranslateTransform { Y = 8 };

        var card = new Border
        {
            // ★ 底色必须跟着主题走，才能和系统文字色是一对（浅底深字 / 深底浅字）
            Background = MarkSurfaceBrush(),
            BorderBrush = TableLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            Opacity = 0,                       // 先藏起来，下面 popup 打开后淡入
            RenderTransform = slide,
            Child = content,
        };

        var popup = CreateMarkPopup(card);

        // 摆到格子旁边。★ 坐标必须换算到 XamlRoot 的内容坐标系 ——
        //   Popup 的 HorizontalOffset / VerticalOffset 用的就是这个坐标系。
        try
        {
            if (XamlRoot?.Content is UIElement root)
            {
                var origin = cell.TransformToVisual(root)
                                 .TransformPoint(new Windows.Foundation.Point(0, 0));

                var area = XamlRoot.Size;

                popup.HorizontalOffset = Math.Clamp(origin.X, 8,
                    Math.Max(8, area.Width - panelWidth - 8));

                // 优先贴在格子下方；下方放不下就翻到上方
                var below = origin.Y + cell.ActualHeight + 6;
                popup.VerticalOffset = below + panelHeight > area.Height - 8
                    ? Math.Max(8, origin.Y - panelHeight - 6)
                    : below;
            }
        }
        catch
        {
            // 定位失败就按默认位置弹出来 —— 功能不受影响
        }

        // ★ 点中的那一格套上闪烁的选中框（一直闪到面板关掉为止）
        StartMarkCellBlink(cell);

        popup.IsOpen = true;

        // ★ 原生的"弹出来"的观感：淡入 + 从下方 8px 滑到位（都只动合成属性，所以顺）。
        //   ★ 必须放在 IsOpen 之后：Popup 的内容这时才真正挂进视觉树，动画才有目标。
        try
        {
            var duration = new Duration(TimeSpan.FromMilliseconds(180));

            var glide = new DoubleAnimation
            {
                From = 8,
                To = 0,
                Duration = duration,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };

            Storyboard.SetTarget(glide, slide);
            Storyboard.SetTargetProperty(glide, "Y");

            var storyboard = new Storyboard();
            storyboard.Children.Add(FadeAnimation(card, 0, 1, duration));
            storyboard.Children.Add(glide);
            storyboard.Begin();
        }
        catch
        {
            // 动画出问题就直接显示，功能不受影响
            card.Opacity = 1;
            slide.Y = 0;
        }

        return popup;
    }

    /// <summary>
    /// 右侧窗口里的「缘由记录」界面（原来这个按钮是跳到整页）。
    ///
    /// ★ 每次展开都新建一个：它本身就是个"打开就去服务器拉列表"的页面，
    ///   留着复用的话，第二次展开看到的会是上一次的旧记录。
    /// ★ 尺寸按当前窗口算（见 <see cref="PanelSize"/>），不再写死 560×420。
    /// </summary>
    private UIElement BuildReasonPanel()
    {
        var size = PanelSize();

        var page = new ReasonLogPage
        {
            Width = size.Width,
            Height = size.Height,
        };

        // ★ 告诉它"你现在是在浮动窗口里"：左上角按钮从"返回表格"换成"详细"，
        //   点了进这个功能的整页（窗口本来就浮在表格上，"返回表格"没有意义）。
        page.UseAsPanel();

        return page;
    }

    /// <summary>
    /// 右侧窗口里的「每日整理」界面（原来这个按钮是跳到整页）。
    /// ★ 与缘由记录同样处理：每次展开都新建，拿当天最新的一份总结。
    /// </summary>
    private UIElement BuildDailyPanel()
    {
        var size = PanelSize();

        var page = new DailyViewPage
        {
            Width = size.Width,
            Height = size.Height,
        };

        // ★ 左上角按钮换成"详细"（点了进整页）—— 与缘由记录一致
        page.UseAsPanel();

        return page;
    }

    /// <summary>浮动窗口外框的内边距（与 ClassQuantPage.xaml 里 DetailPopup 的 Padding 保持一致）。</summary>
    private const double PanelBorderPadding = 8;

    /// <summary>浮动窗口外框的边框粗细（与 XAML 里的 BorderThickness 保持一致）。</summary>
    private const double PanelBorderThickness = 2;

    /// <summary>
    /// 「缘由记录 / 每日整理」这两个浮动窗口该开多大。
    ///
    /// ★ 为什么不再写死 560×420：
    ///   一体机有 4K 大屏，也有 1366×768 的老教室里那种屏 ——
    ///   写死一个数字两头都不合适：大屏上白白浪费三分之二，小屏上还会顶出屏幕。
    ///   这里按**当前窗口**算：宽 = 窗口宽 - 两边各留一点，高 = 窗口高 - 上方工具条和标题栏。
    ///
    /// ★ 上下限都是"还能用"的底线：太窄了表格几列会挤成一团，太矮了一行记录都装不下。
    /// </summary>
    private (double Width, double Height) PanelSize()
    {
        double rootWidth = 1360, rootHeight = 900;

        try
        {
            if (XamlRoot is not null)
            {
                rootWidth = XamlRoot.Size.Width;
                rootHeight = XamlRoot.Size.Height;
            }
        }
        catch
        {
            // 取不到就按默认窗口（1360×900）算，不影响打开
        }

        return (Math.Clamp(rootWidth - 200, 720, 1200),
                Math.Clamp(rootHeight - 240, 420, 780));
    }

    /// <summary>
    /// 把"这次窗口里发生的加减分"合并成**净增减量**（同一项只留一条）。
    ///
    /// ★ 为什么不逐条罗列：连点五下「＋」就成了五条"日常 +1"，
    ///   窗口里的提示会越排越长，缘由记录里也是五条重复。
    ///   合并成"日常 +5"，一眼能看懂，日后核对也清楚。
    /// ★ 加了又减回原样的项直接丢掉 —— 净值是 0，等于没动过。
    /// </summary>
    private static List<(string Key, string Label, double Delta)> MergeSteps(
        List<(string Key, string Label, double Delta)> steps)
    {
        var merged = new List<(string Key, string Label, double Delta)>();
        foreach (var group in steps.GroupBy(s => s.Key))
        {
            var delta = group.Sum(s => s.Delta);
            if (Math.Abs(delta) < 0.0001) continue;
            merged.Add((group.Key, group.First().Label, delta));
        }
        return merged;
    }

    /// <summary>
    /// 窗口里一个区域的小标题：比正文略粗、略淡，只起分隔作用，不抢内容。
    /// </summary>
    private static TextBlock SectionTitle(string text) => new()
    {
        Text = text,
        FontSize = 15,
        FontWeight = FontWeights.SemiBold,
        Opacity = 0.9,
    };

    /// <summary>
    /// 详情面板里的一行：计分列给 −／＋（并实时显示"原值 → 现值"），
    /// 算出来的列同样显示"原 → 现"，
    /// 学号 / 姓名 / 宿舍**只读但套方框**（见 <see cref="BoxedText"/>），
    /// 自定义文本列（"*备注"这类）**始终可输入**。
    /// </summary>
    private FrameworkElement BuildDetailEditor(JsonObject student,
        (string Key, string Label, string Type, int Width) col,
        Dictionary<string, Action> live,
        Action<string, string, double>? onStep,
        IReadOnlyDictionary<string, double> baseline,
        double totalBaseline,
        int rankBaseline,
        Action refreshAll)
    {
        // ① 总分：只读，显示"原值 → 现值"，一眼看出这次加减分把总分推了多少
        if (col.Type == "auto-total")
        {
            // ★ 显式给 20（走"不缩放"那一支）：这是浮层里的明细文字，不是表格本体
            var readOnly = MakeText("", center: true, fontSize: 20);
            readOnly.FontWeight = FontWeights.SemiBold;

            live[col.Key] = () =>
            {
                var now = QuantSheet.CellNumber(student, col.Key);
                var changed = Math.Abs(now - totalBaseline) >= 0.0001;

                readOnly.Text = changed
                    ? FormatNumber(totalBaseline) + " → " + FormatNumber(now)
                    : FormatNumber(now);

                if (changed) readOnly.Foreground = now > totalBaseline ? PlusBrush : MinusBrush;
                else readOnly.ClearValue(TextBlock.ForegroundProperty);
            };
            live[col.Key]();
            return readOnly;
        }

        // ② 名次：只读，同样显示"原 → 现"（名次数字变小 = 更靠前）
        if (col.Type == "auto-rank")
        {
            // ★ 同样显式给 20（不跟着表格缩放走）
            var readOnly = MakeText("", center: true, fontSize: 20);

            static string RankText(int value) => value > 0 ? value.ToString() : "-";

            live[col.Key] = () =>
            {
                var now = (int)QuantSheet.AsLong(student[col.Key]);
                var changed = now != rankBaseline && now > 0 && rankBaseline > 0;

                readOnly.Text = changed
                    ? RankText(rankBaseline) + " → " + RankText(now)
                    : RankText(now);

                if (changed) readOnly.Foreground = now < rankBaseline ? PlusBrush : MinusBrush;
                else readOnly.ClearValue(TextBlock.ForegroundProperty);
            };
            live[col.Key]();
            return readOnly;
        }

        // ③ 计分列：− 值 ＋（值显示"原值 → 现值"）
        if (HasQuickAdjust(col.Key))
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // ★ 同样显式给 20（不跟着表格缩放走）
            var value = MakeText("", center: true, fontSize: 20);
            value.FontWeight = FontWeights.SemiBold;

            // ★ 实时显示"原始分数 → 加减分后的分数"：
            //   没动过的列只显示一个数（不制造视觉噪音）；
            //   动过之后变成 "10 → 13"，加了多少、减了多少一眼就能核对。
            live[col.Key] = () =>
            {
                var now = QuantSheet.CellNumber(student, col.Key);
                var origin = baseline.TryGetValue(col.Key, out var start) ? start : now;
                var changed = Math.Abs(now - origin) >= 0.0001;

                value.Text = changed
                    ? FormatNumber(origin) + " → " + CellText(student, col.Key)
                    : CellText(student, col.Key);

                if (changed) value.Foreground = now > origin ? PlusBrush : MinusBrush;
                else value.ClearValue(TextBlock.ForegroundProperty);
            };
            live[col.Key]();

            var minus = BuildMinusButton(true, "减 " + QuickStep + " 分");
            minus.Click += (_, _) =>
            {
                // ★ 只有"真的加减了"才算一次：按钮点不动、格子里没有数字时都不算，
                //   否则加减明细里会多出一条根本没发生过的记录。
                if (StepCellValue(student, col.Key, -QuickStep))
                {
                    onStep?.Invoke(col.Key, col.Label, -QuickStep);
                }
                refreshAll();
            };

            var plus = BuildPlusButton(true, "加 " + QuickStep + " 分");
            plus.Click += (_, _) =>
            {
                if (StepCellValue(student, col.Key, QuickStep))
                {
                    onStep?.Invoke(col.Key, col.Label, QuickStep);
                }
                refreshAll();
            };

            Grid.SetColumn(minus, 0);
            Grid.SetColumn(value, 1);
            Grid.SetColumn(plus, 2);
            grid.Children.Add(minus);
            grid.Children.Add(value);
            grid.Children.Add(plus);
            return grid;
        }

        // ④ 学号 / 姓名 / 宿舍：**只显示，不给改**（身份字段，改错了整张表都对不上人）。
        //    要改去「班主任管理面板」，那里改一处、整张表跟着变 ——
        //    老师端与学生端一视同仁，免得两边各改一版、谁也不知道哪个是对的。
        //    ★★ 只读也套一个方框（2026-10 改造）：这一栏里别的格子都是输入框（自带边框），
        //      只有学号 / 姓名 / 宿舍是几行裸文字，看着像"这一列没做出来"、跟旁边对不齐。
        //      套上框之后整栏一条线对下来，也一眼能看出"这是已填好的值（点不开）"。
        if (StudentLockedKey(col.Key))
        {
            return BoxedText(QuantSheet.Cell(student, col.Key), fontSize: 16);
        }

        // ⑤ 其余文本列（自定义列，例如 "*备注"）：可直接输入
        //    ★ 始终可写（2026-10 改造）：原来要"先在这个窗口里点过加减分"才解锁，
        //      但"备注"这类列记的是学生情况（请假、座位、临时代管…），
        //      跟本次加减几分没有任何关系 —— 被挡住只会让老师以为这个格子是坏的。
        var box = new TextBox { Text = QuantSheet.Cell(student, col.Key) };
        box.TextChanged += (_, _) =>
        {
            student[col.Key] = box.Text;
            MarkDirty();
            RefreshCell(student, col.Key);
        };

        return box;
    }

    /// <summary>
    /// 「只读、但套着方框」的一格：外观跟旁边的输入框对齐
    /// （同样的线色、圆角 4、内边距、最小高度 32），只是点不开、改不了。
    ///
    /// ★ 为什么不做成禁用的 TextBox：
    ///   禁用的输入框整块变灰、文字也发灰，长了一副"坏掉的"样子；
    ///   这里要表达的是"这是已经填好的值"，不是"这个控件不能用了"。
    ///   所以只画一个框，文字保持正常颜色。
    /// </summary>
    private static Border BoxedText(string text, double fontSize) => new()
    {
        Child = MakeTextStatic(text, fontSize),
        BorderBrush = TableLine,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),          // 与 TextBox 的圆角一致
        Padding = new Thickness(10, 5, 10, 5),       // 与 TextBox 的内边距一致
        MinHeight = 32,                              // 与 TextBox 的高度一致
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>
    /// 静态版的一行文字（<see cref="MakeText"/> 要读实例字段 <c>_zoom</c>，静态方法里用不了它）。
    /// ★ 只用于缘由窗口里的浮层：那里的字号是显式给的，**不参与表格缩放**。
    /// </summary>
    private static TextBlock MakeTextStatic(string text, double fontSize) => new()
    {
        Text = text,
        FontSize = fontSize,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private static string FormatNumber(double value) =>
        value == Math.Floor(value) && Math.Abs(value) < 1e15
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.####", CultureInfo.InvariantCulture);

    // ============================================================
    //  单元格编辑（行内编辑；改完值再问缘由，与网页端一致）
    // ============================================================
    /// <summary>
    /// 网页端 onCellBlur 的数字清洗：先去掉除 0-9 . - 之外的字符，再 parseFloat，NaN 记 0。
    /// ★ 有意修正一处网页端缺陷：网页端把**文本自定义列**也按数字清洗
    ///   （判定是 col.type === 'number' || col.type === 'custom'），
    ///   结果在 "*备注" 这类列里一编辑就把文字清空了。
    ///   桌面端只对真正的数值列做数字清洗，文本列原样保留。
    /// </summary>
    private void BeginInlineEdit(Border cell, JsonObject student, string colKey, bool isTextColumn)
    {
        if (_sheet is null) return;

        // ★ 标记模式：点格子是用来上色 / 贴纸的，不是编辑数据 —— 直接转给对应的面板。
        //   常量列（含宿舍）不能标记：点了也不开面板。
        if (_markMode)
        {
            if (CanMarkColumn(colKey)) ShowMarkPanel(cell, student, colKey);
            return;
        }

        if (_stickerMode)
        {
            if (CanMarkColumn(colKey)) ShowStickerPanel(cell, student, colKey);
            return;
        }

        if (_inkMode)
        {
            if (CanMarkColumn(colKey)) ShowInkPanel(cell, student, colKey);
            return;
        }

        if (cell.Child is TextBox) return;

        // 上一格还没收尾就先收尾，保证同一时间只有一格在编辑
        CommitPendingInlineEdit();

        var oldText = QuantSheet.Cell(student, colKey);

        // ★★ 2026-10 修（用户报"表格中的方格大小和光标的高度不一致"）：
        //   点开一格之后，那根输入光标和格子方框对不上 —— 根子在**格子被撑高了**：
        //
        //   WinUI 的 TextBox 自带一个最小高度（主题资源 TextControlThemeMinHeight，
        //   32 有效像素）。格子行高才二十几像素，一进编辑就被它顶到 32 ——
        //   而同一行所有格子共用行高，于是整行变高、整张表跟着往下跳；
        //   光标高度仍然只有"一行字"那么高，于是方框很大、光标很短，看着就对不上。
        //
        //   ★ 在 TextBox 上设 MinHeight=0 未必管得住它：那 32 像素可能是写在控件
        //     模板内部的 Border 上、直接读主题资源的，必须把资源本身也覆盖掉
        //     （见下面那两行 Resources）。
        //   ★ 再把输入框的高度**钉成格子里那行文字的实际高度**（见下面的 Height）：
        //     两道闸一起上，哪一道万一在这台机器上不生效，另一道还兜着。
        //     ★ 量 ActualHeight 必须**在换掉 Child 之前**做 —— 那一刻格里还是那行文字。
        var lineHeight = (cell.Child as FrameworkElement)?.ActualHeight ?? 0;
        if (lineHeight <= 0) lineHeight = CellFontSize * _zoom * 4 / 3;   // 还没布局量不到：按字号估一个

        // ★ 目标是"这一格本身变成编辑框"，而不是格里再冒一个小框：
        //   所以输入框自己不带边框、不带底色、不设最小高度，
        //   并且把它聚焦/悬停时会画的底色与 2px 底边线（WinUI 的
        //   TextControlBackgroundFocused / TextControlBorderThemeThicknessFocused）
        //   一起覆盖成"什么都没有"。
        var box = new TextBox
        {
            Text = oldText,
            // 和格子里显示的字号一致，进入编辑时不会突然变小
            FontSize = CellFontSize * _zoom,   // ★ 跟表格缩放走（这一处是内联设字号，没走 MakeText）
            // ★ 高度 = 格子里那行文字的高度：
            //   输入框不会再把格子撑高，而光标本来就有一行字那么高 ——
            //   于是光标"填满"这个方框，方格大小与光标高度就对上了。
            //   ★ 不能用 LineHeight：TextBox / Control 上没有这个属性（只有 TextBlock 有），
            //     写上去直接编译不过。字号与格子一致，行高自然就一致。
            Height = lineHeight,
            TextAlignment = isTextColumn ? TextAlignment.Left : TextAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            Background = Clear,
            MinWidth = 0,
            MinHeight = 0,
        };

        // ★ 模板内部那个 Border 读的是**这两个主题资源**（不是控件上的 MinWidth/MinHeight），
        //   所以要在这一支输入框自己的资源里把它们一起覆盖成 0 ——
        //   不然格子照样会被那 32 像素顶高（和下面那几支 TextControl* 是同一个做法，
        //   它们本来就写在这里，只是当时没管最小尺寸这一支）。
        box.Resources["TextControlThemeMinHeight"] = 0d;
        box.Resources["TextControlThemeMinWidth"] = 0d;

        box.Resources["TextControlBackground"] = Clear;
        box.Resources["TextControlBackgroundFocused"] = Clear;
        box.Resources["TextControlBackgroundPointerOver"] = Clear;
        box.Resources["TextControlBorderBrushFocused"] = Clear;
        box.Resources["TextControlBorderBrushPointerOver"] = Clear;
        box.Resources["TextControlBorderThemeThickness"] = new Thickness(0);
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);

        // 方框本身进入编辑态：只换边线颜色（不改厚度，免得内容跳一下）
        // ★ 直接用系统那支强调色画刷：Brand.xaml 里不再做 HyAccentBrush 别名了 ——
        //   AccentFillColor* 只有画刷键、没有"颜色"键，做别名反而会在换强调色后
        //   继续指着旧的那一支。这里每次取的就是 Appearance 维护的那支。
        cell.BorderBrush = ThemeBrush("AccentFillColorDefaultBrush", 0xFF, 0x0F, 0x6C, 0xBD);
        cell.Child = box;

        box.Focus(FocusState.Programmatic);
        box.SelectAll();

        var finished = false;

        void Finish(bool commit)
        {
            if (finished) return;
            finished = true;
            _commitInlineEdit = null;

            if (commit)
            {
                var raw = box.Text.Trim();
                var changed = false;

                if (isTextColumn)
                {
                    if (!string.Equals(raw, oldText, StringComparison.Ordinal))
                    {
                        student[colKey] = raw;
                        changed = true;
                    }
                }
                else
                {
                    // 与网页端一致：剥掉非数字字符后解析，NaN 记 0
                    var cleaned = new string(raw.Where(c => char.IsAsciiDigit(c) || c == '.' || c == '-').ToArray());
                    var value = double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed
                        : 0;

                    var oldValue = ClassQuant.ParseFloatLike(student[colKey]);
                    if (double.IsNaN(oldValue)) oldValue = 0;

                    if (Math.Abs(value - oldValue) > 1e-9)
                    {
                        student[colKey] = JsonValue.Create(value);
                        changed = true;
                    }
                }

                if (changed) MarkDirty();
            }

            EndInlineEdit(cell, student, colKey, isTextColumn);
        }

        _commitInlineEdit = () => Finish(true);

        box.LostFocus += (_, _) => Finish(true);
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Finish(true); }
            else if (e.Key == Windows.System.VirtualKey.Escape) { e.Handled = true; Finish(false); }
        };
    }

    /// <summary>把上一格正在编辑的内容提交掉（点新格子时先调它）。</summary>
    private void CommitPendingInlineEdit()
    {
        var pending = _commitInlineEdit;
        _commitInlineEdit = null;
        if (pending is null) return;

        try { pending(); } catch { }
    }

    /// <summary>
    /// 结束行内编辑：把这一格换回文字，只刷新受影响的总分 / 排名两列。
    ///
    /// ★ 绝不整表 RenderTable()：
    ///   ① 那会重建上千个元素（几十行 × 十几列），本身就卡；
    ///   ② 更糟的是"点完一格马上点下一格"时，会把刚按下的那一格也重建掉，
    ///      于是那次点击落到旧元素上、Tapped 不再触发 —— 表现为"点了没反应，得再点一次"。
    ///   这正是"编辑要顺畅"要解决的根因。
    /// </summary>
    private void EndInlineEdit(Border cell, JsonObject student, string colKey, bool isTextColumn)
    {
        if (_sheet is null) return;

        cell.BorderBrush = TableLine;

        if (HasQuickAdjust(colKey))
        {
            // 带「−／＋」的常量列：编辑完必须把按钮装回来，否则点一次就没了
            cell.Child = BuildQuickAdjustCell(student, colKey, isTextColumn);
        }
        else
        {
            var text = MakeText(QuantSheet.Cell(student, colKey), center: !isTextColumn);
            if (!isTextColumn) text.HorizontalAlignment = HorizontalAlignment.Center;
            cell.Child = text;
        }

        // ★ 贴纸：编辑把格子内容整个换掉了，角标要装回来（没贴纸时原样不动）
        var sticker = _sheet.GetCellSticker(QuantSheet.AsLong(student["id"]), colKey);
        if (sticker.Length > 0) DressSticker(cell, sticker, topLeft: false);

        // ★ 手绘：同上 —— 编辑把托架整个换掉了，笔迹要画回来
        var inkStrokes = _sheet.GetCellInk(QuantSheet.AsLong(student["id"]), colKey);
        if (inkStrokes is not null) DressInk(cell, inkStrokes);

        // 改一个分数会影响所有人的排名，所以整表重算 —— 但只更新总分/排名两列的显示
        ClassQuant.RecalcAll(_sheet.Students, _sheet.Columns);
        RefreshComputedColumns();
        UpdateSummary();
    }

    /// <summary>只刷新"总分 / 排名"两列的显示（列被删或隐藏时自动跳过）。</summary>
    private void RefreshComputedColumns()
    {
        RefreshComputedColumn(_columnSlots.FindIndex(slot => slot.Key == ClassQuant.KeyTotal), isRank: false);
        RefreshComputedColumn(_columnSlots.FindIndex(slot => slot.Key == ClassQuant.KeyRank), isRank: true);
    }

    private void RefreshComputedColumn(int index, bool isRank)
    {
        if (_sheet is null || index < 0 || index >= _bodyCellsByColumn.Count) return;

        var cells = _bodyCellsByColumn[index];
        var students = _sheet.Students;
        var count = Math.Min(cells.Count, students.Count);

        for (var i = 0; i < count; i++)
        {
            string value;
            if (isRank)
            {
                var rank = QuantSheet.AsLong(students[i][ClassQuant.KeyRank]);
                value = rank > 0 ? rank.ToString() : "-";
            }
            else
            {
                value = FormatNumber(QuantSheet.CellNumber(students[i], ClassQuant.KeyTotal));
            }

            // ★ 用 CellText 取文字：格子被贴纸托架包住时，文字在里面那一个 TextBlock 上
            if (CellText(cells[i]) is { } block) block.Text = value;
        }
    }
    // ============================================================
    //  学生行操作
    // ============================================================
    /// <summary>添加学生表单的列间距（与裁剪面板同一取向：尽量紧凑）。</summary>
    private const double AddFormGap = 8;

    /// <summary>
    /// 右侧窗口里的「添加学生」表单。
    ///
    /// ★ 为什么改成"填一张表"而不是"点一下多一行"：
    ///   点一下加出来的行是空的，老师还得回到表格里逐个格子补学号、姓名、宿舍……
    ///   这张表单的列跟表格里的**常量列**一一对应（学号 / 姓名 / 宿舍 / 日常 / 缘由），
    ///   填完点一下就有了一整行 —— 相当于"先把这一行填好，再交进表格"。
    /// ★ 交进去走的是与手工加一行**完全同一条路**（AddStudent + RecalcAll + MarkDirty
    ///   + RenderTable + UpdateSummary），所以总分、名次、汇总、保存行为全都一致。
    /// </summary>
    private UIElement BuildAddStudentPanel()
    {
        // ★ 列取自**表格当前真正在显示的那一份**（见 TrimColumns）：
        //   种类 / 列名 / 顺序 / 自定义考核项 / 总分与排名，全都跟表格一模一样 ——
        //   与「裁剪操作」面板用的是同一个来源，两处永远一致。
        var columns = TrimColumns();

        var inputs = new Dictionary<string, TextBox>();   // 可填的列（key → 输入框）
        var textKeys = new HashSet<string>();             // 其中哪些是"文本列"（不按数字解析）

        // 面板宽度跟着列数走（与裁剪面板同一算法，两个窗口才像一对）
        var fixedWidth = columns.Sum(c => c.Width)
                         + Math.Max(0, columns.Count - 1) * AddFormGap;

        var panel = new StackPanel { Spacing = 8, Width = PanelWidthFor(fixedWidth) };

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("sheet.addStudent"),
            FontSize = 15,
        });

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("sheet.addStudent.hint"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Hint(),
        });

        // 表头与输入行各一个 Grid，列定义一模一样，两边的列才对得齐
        // （「缘由」那一列宽度是 0 → 用 * 撑满剩余空间）
        var head = new Grid { ColumnSpacing = AddFormGap };
        var row = new Grid { ColumnSpacing = AddFormGap };

        foreach (var (_, _, width) in columns)
        {
            var length = width > 0
                ? new GridLength(width)
                : new GridLength(1, GridUnitType.Star);

            head.ColumnDefinitions.Add(new ColumnDefinition { Width = length });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = length });
        }

        var index = 0;

        foreach (var (key, label, _) in columns)
        {
            var caption = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = Hint(),
            };
            Grid.SetColumn(caption, index);
            head.Children.Add(caption);

            // ★ 总分 / 排名是**算出来的**，不给输入框 —— 放一句小灰字，
            //   让人一眼看出"这两列会在添加之后自动算好"，而不是以为漏掉了。
            if (key == ClassQuant.KeyTotal || key == ClassQuant.KeyRank)
            {
                var auto = new TextBlock
                {
                    Text = Loc.T("sheet.addStudent.auto"),
                    FontSize = 12,
                    Foreground = Hint(),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(auto, index);
                row.Children.Add(auto);

                index++;
                continue;
            }

            var box = new TextBox
            {
                PlaceholderText = label,
                MinWidth = 0,
                Padding = new Thickness(6, 3, 6, 3),
            };
            Grid.SetColumn(box, index);
            inputs[key] = box;

            if (IsPanelTextColumn(key, label)) textKeys.Add(key);

            row.Children.Add(box);

            index++;
        }

        panel.Children.Add(head);
        panel.Children.Add(row);

        var status = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Hint(),
        };
        panel.Children.Add(status);

        var addButton = new Button { Content = Loc.T("sheet.addStudent.add") };
        addButton.Click += (_, _) => AddStudentFromPanel(inputs, textKeys, status);

        var closeButton = new Button { Content = Loc.T("common.close") };
        closeButton.Click += (_, _) => CloseAdvanced();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(addButton);
        buttons.Children.Add(closeButton);
        panel.Children.Add(buttons);

        // 输入框里按回车 = 点「添加」：填一行、回车、接着填下一行，不用来回摸鼠标
        foreach (var box in inputs.Values)
        {
            box.KeyDown += (_, e) =>
            {
                if (e.Key != Windows.System.VirtualKey.Enter) return;

                e.Handled = true;
                AddStudentFromPanel(inputs, textKeys, status);
            };
        }

        return panel;
    }

    /// <summary>
    /// 把表单里填的内容变成一个学生行：立刻进表格、立刻重算、立刻保存。
    ///
    /// ★ 列是**跟着表格走**的，所以这里不写死字段名 ——
    ///   固定列、自定义考核项一视同仁：
    ///     · 文本列（学号 / 姓名 / 宿舍 / 自定义的「*」列）→ 原样存
    ///     · 计分列（日常 / 自定义的计分项）→ 填不出数字就当 0
    ///     · 总分 / 排名根本没有输入框（自动算），自然也不会被写进去
    /// ★「姓名」是唯一必填项 —— 一行没有名字，后面根本认不出是谁。
    /// </summary>
    private void AddStudentFromPanel(
        Dictionary<string, TextBox> inputs, HashSet<string> textKeys, TextBlock status)
    {
        if (_sheet is null) return;

        try
        {
            string Value(string key) => inputs.TryGetValue(key, out var box) ? (box.Text ?? "").Trim() : "";

            var name = Value("name");

            // 「姓名」是唯一必填项 —— 但只在这张表单里**确实有姓名这一列**时才要求
            // （用户可能把「姓名」列删掉不显示了，那表单里就没有可填的地方）
            if (inputs.ContainsKey("name") && name.Length == 0)
            {
                status.Foreground = Alert();
                status.Text = Loc.T("sheet.addStudent.needName");

                inputs["name"].Focus(FocusState.Programmatic);
                return;
            }

            var student = _sheet.AddStudent();

            foreach (var (key, box) in inputs)
            {
                var raw = (box.Text ?? "").Trim();

                student[key] = textKeys.Contains(key)
                    ? raw
                    : (double.TryParse(raw, out var number) ? number : 0);
            }

            ClassQuant.RecalcAll(_sheet.Students, _sheet.Columns);
            MarkDirty();
            RenderTable();
            UpdateSummary();

            status.Foreground = Hint();
            status.Text = Loc.T("sheet.addStudent.done", name);

            // 接着填下一个：清空输入框，光标回到「姓名」
            foreach (var box in inputs.Values) box.Text = "";
            if (inputs.TryGetValue("name", out var next)) next.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            status.Foreground = Alert();
            status.Text = ex.Message;
        }
    }

    private async Task DeleteStudentAsync(JsonObject student)
    {
        if (_sheet is null) return;

        // ★ 学生端不能删学生（操作列在学生端根本不生成，这里再挡一道，
        //   免得以后哪条路径又给它接上一个删除按钮）
        if (StudentMode) return;

        var name = QuantSheet.Cell(student, "name");
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "删除学生",
            Content = "确定删除「" + (name.Length > 0 ? name : "（未填姓名）") + "」吗？此操作不可撤销。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        _sheet.RemoveStudent(student);
        ClassQuant.RecalcAll(_sheet.Students, _sheet.Columns);
        MarkDirty();
        RenderTable();
        UpdateSummary();
    }

    // ============================================================
    //  「高定操作」右列的悬停展开
    // ============================================================
    // 「高定操作」那 9 项的触发器（AttachDetailTrigger）与自绘列表一起删掉了：
    // 现在列表是原生 MenuFlyout，每一项的点击统一走 AdvancedFunc_Click（见那里）。

    // ============================================================
    //  学生面板：表格上方那两个按钮
    // ------------------------------------------------------------
    //  ★ 学生面板跑在教室一体机上，是**触摸**操作，所以这里和「高定操作」那套刻意不同：
    //    · 不用"鼠标悬停展开"（触摸屏没有悬停，等于点不开）—— **点一下就开**；
    //    · 面板开在这个按钮的**正下方**（下拉菜单的位置习惯），手指够得着；
    //    · 开关方式：同一个按钮再点一次收起，点另一个按钮直接换内容，
    //      点面板以外任何地方也收起（复用原来那层遮罩）。
    // ============================================================

    /// <summary>当前是哪个学生按钮把面板打开的（用来实现"再点一次 = 收起"）。</summary>
    private Button? _studentPanelAnchor;

    /// <summary>
    /// 回学生端首页（中间两个圆按钮那一屏，见 Views/StudentHubPage）。
    /// ★ 学生端没有左侧栏，这是从表格回去的唯一路径。
    /// ★ 页面切走时没保存的改动由 OnUnloaded 负责写回，这里不用补一次 flush。
    /// </summary>
    private void StudentHome_Click(object sender, RoutedEventArgs e) => App.Main?.ShowStudentHome();

    /// <summary>
    /// 学生端：点「DeepSeekAI」→ 悬浮窗里显示周报 / 对话面板。
    /// ★ 它原来占着表格右边一列，现在与「每日整理」并排在这儿，走的还是同一套悬浮窗机制。
    /// </summary>
    private void StudentAi_Click(object sender, RoutedEventArgs e)
        => ToggleStudentPanel(BuildReportPanel, StudentAiButton);

    /// <summary>
    /// 开 / 关学生面板。
    /// ★ 先无条件收起：这样"同一个按钮再点一次"就是关，"点了另一个按钮"就是换内容，
    ///   两种意图用同一段代码就都对了（也不会出现两个面板叠在一起）。
    /// </summary>
    private void ToggleStudentPanel(Func<UIElement> build, Button anchor)
    {
        var sameAnchor = ReferenceEquals(_studentPanelAnchor, anchor);

        CloseAdvanced();

        if (sameAnchor) return;      // 再点一次 = 收起

        try
        {
            DetailContent.Content = build();
            DetailPopup.XamlRoot = XamlRoot;

            // ★ 紧贴按钮下方。坐标口径与 Popup 的 HorizontalOffset / VerticalOffset 一致
            //   （TransformToVisual(null) 给的就是相对 XamlRoot 的位置）。
            var point = anchor.TransformToVisual(null)
                .TransformPoint(new Windows.Foundation.Point(0, anchor.ActualHeight + PanelGap));

            // ★ 位置要夹回窗口里：窗口比原来大了不少（见 PanelSize），
            //   像 1366 宽的教室一体机上，"缘由记录"这个按钮靠左而窗口很宽，
            //   不夹的话右侧会顶出窗口、被裁掉一角。
            var size = PanelSize();
            var rootWidth = XamlRoot?.Size.Width ?? 1360;
            var rootHeight = XamlRoot?.Size.Height ?? 900;

            // 外框自己还占尺寸：一圈内边距 + 一圈边框（边框 2 像素是为了让窗口边缘看得见）
            var chrome = (PanelBorderPadding + PanelBorderThickness) * 2;
            var popupWidth = size.Width + chrome;
            var popupHeight = size.Height + chrome;

            DetailPopup.HorizontalOffset = Math.Clamp(point.X, 8, Math.Max(8, rootWidth - popupWidth - 8));
            DetailPopup.VerticalOffset = Math.Clamp(point.Y, 8, Math.Max(8, rootHeight - popupHeight - 8));
            DetailPopup.IsOpen = true;

            UpdateDismissLayer();
            _studentPanelAnchor = anchor;
        }
        catch
        {
            // 打不开就把遮罩收回去，免得它挡住整个界面
            UpdateDismissLayer();
        }
    }

    // ============================================================
    //  「高定操作」功能列表（**自绘**，2026-10 按用户要求）
    // ------------------------------------------------------------
    //  ★ 一句话：列表就是一个 IsLightDismissEnabled=False 的 Popup
    //    （见 ClassQuantPage.xaml 的 AdvancedListPopup / AdvancedListFrame）。
    //    系统**没有任何机制能让它自己关掉** —— 所以"展开后始终显示"这件事
    //    在这里天然成立，不需要任何判定代码（这一段原来那堆判定全删了）。
    //
    //  ★ 它收起只有两条路：
    //      ① 点遮罩（= 软件空白处）→ PanelDismissLayer_PointerPressed → HideAdvancedList；
    //      ② 再点一次「高定操作」按钮 → ToggleAdvancedList。
    //
    //  ★ 右侧那个窗口（DetailPopup）**紧贴列表右边缘**展开 —— 列表的宽度是我们自己量的
    //    （见 ApplyDetailGeometry），所以贴得住（系统菜单那会儿量不到，只能估）。
    // ============================================================

    /// <summary>再点一次「高定操作」按钮 = 收起（同一个按钮开关）。</summary>
    private void ToggleAdvancedList()
    {
        if (AdvancedListPopup.IsOpen)
        {
            HideAdvancedList();
            return;
        }

        ShowAdvancedList();
    }

    /// <summary>
    /// 展开功能列表（开在按钮正下方、左边缘对齐 —— 与原来那个下拉菜单的位置习惯一致）。
    /// ★ 学生端没有这个入口（按钮本身也藏着），直接不进。
    /// ★ 展开之后**不再动它**：鼠标移开、点里面某一项、右侧窗口开关……它都保持展开。
    /// </summary>
    private void ShowAdvancedList()
    {
        try
        {
            if (StudentMode) return;

            // ★★ 摆位置（2026-10 修"列表离按钮太远"）：想去的地方 = 按钮正下方。
            var want = AdvancedButton.TransformToVisual(null)
                .TransformPoint(new Windows.Foundation.Point(0, AdvancedButton.ActualHeight + PanelGap));

            // ★ 换算：Popup 的 offset 是**相对它所在那棵树**算的，而 TransformToVisual(null)
            //   给的是**窗口坐标** —— 两者差的就是"根元素原点在窗口里的位置"
            //   （本窗口标题栏并进了内容区，见 MainWindow 的 ExtendsContentIntoTitleBar，
            //     所以这一段并不为 0；这就是原来列表整体偏下一段的原因）。
            //   减掉它就对了：第一次打开就落在按钮下方，不用等校正。
            var origin = PageRoot.TransformToVisual(null)
                .TransformPoint(new Windows.Foundation.Point(0, 0));

            // ★ 上一次实测校出来的差值再带一份（见 _advancedListLearned*）：
            //   万一某些机器上这套换算还差一点，第 2 次起也一次到位、没有那一小跳。
            // ★ 夹一道：窗口窄的时候别把列表顶出右边（宽度这会儿还不知道，先按最小宽度估；
            //   真正的夹在 AlignAdvancedListToButton 里按实测宽度做）。
            var rootWidth = XamlRoot?.Size.Width ?? 1360;
            var rootHeight = XamlRoot?.Size.Height ?? 900;

            AdvancedListPopup.XamlRoot = XamlRoot;

            AdvancedListPopup.HorizontalOffset = Math.Clamp(
                want.X - origin.X + _advancedListLearnedDx,
                8,
                Math.Max(8, rootWidth - origin.X - PanelMinWidth - 8));

            AdvancedListPopup.VerticalOffset = Math.Clamp(
                want.Y - origin.Y + _advancedListLearnedDy,
                8,
                Math.Max(8, rootHeight - origin.Y - 360 - 8));

            AdvancedListPopup.IsOpen = true;

            // ★ 先把这一块布局跑完（同步、不额外占一帧）：展开动画要按外框的**实际尺寸**
            //   挂裁剪框，而刚打开的这一瞬间尺寸还是 0 —— 量不出来就播不了动画。
            AdvancedListFrame.UpdateLayout();

            // ★ 展开动画：上沿钉在按钮下沿、往下揭出来（见 PlayAdvancedListIntro）
            PlayAdvancedListIntro();

            // 遮罩：点软件空白处 → 一起收起（列表与右侧窗口）
            UpdateDismissLayer();

            // ★ 兜底校正：等展开动画放完再量一次（见 SettleAdvancedListAsync）——
            //   上面那套换算通常已经一次到位（校出来是 0），这一步是"万一还差"的保险。
            _ = SettleAdvancedListAsync();
        }
        catch (Exception ex)
        {
            Services.StartupLog.WriteException("高定操作：列表没展开（不影响别的功能）", ex);
        }
    }

    /// <summary>
    /// 收起列表 —— **连同右侧那个窗口**一起（它本来就是列表的附属，
    /// 列表没了它孤零零挂着没有意义）。
    /// ★ 这是"整套收起"的入口：按钮再点一次、点软件空白处，走的都是它。
    /// ★ 注意别把普通的 CloseAdvanced 也改成这个：那一位是"只收起右侧窗口"
    ///   （加完学生、切标记模式之类都会调它），**列表必须留着**。
    /// </summary>
    private void HideAdvancedList()
    {
        try
        {
            // ★ 展开动画那块裁剪框一并摘掉（见 PlayAdvancedListIntro）：
            //   下一次打开会按新的尺寸重新挂，留着旧尺寸的框就是"以后会切掉一块"。
            AdvancedListFrame.Clip = null;

            AdvancedListPopup.IsOpen = false;
        }
        catch
        {
            // 关不上不影响下面那步
        }

        CloseAdvanced();
    }

    /// <summary>
    /// 列表的展开动画：**上沿钉在按钮下沿，往下揭出来**（2026-10 按用户要求）。
    ///
    /// ★★ 为什么是"裁剪"而不是"缩放"（这一版改过两次，说清楚省得再来回折腾）：
    ///   · 原生那两个过渡只有"整体位移 / 整体缩放"：整体往下滑 = 看着像**从上方**来的
    ///     （用户第 1 次反馈）；
    ///   · 那就改成"顶边为原点、纵向压扁到长开"（ScaleY 0.05 → 1）—— 方向是对的，
    ///     但把九行文字图标压成一条很扁的带子，那几帧本来就是**糊的**
    ///     （用户第 2 次反馈"有黑色的模糊"）；
    ///   · 现在换成**裁剪**：内容一像素都不缩放，只让"能看见的那块"从上沿往下长 ——
    ///     既是从按钮下沿往下展开，又完全没有变形与糊。
    ///
    /// ★ 怎么做到的：给外框挂一块裁剪矩形（大小 = 外框实际尺寸），
    ///   再让它带一个**以 (0,0) 为原点的 ScaleY** —— 矩形纵向缩到 2% 时，
    ///   只剩顶上一条线可见；把这个 ScaleY 动画到 1，可见区域就一路长到整块。
    ///   ★ 缩放的是**裁剪框**，不是内容 —— 所以字与图标始终是原样大小，不会糊。
    ///
    /// ★ 裁剪框的尺寸必须等于外框**实际**尺寸（还随语言 / 字体变），所以只能运行期给；
    ///   动画放完立刻把裁剪**摘掉**（见 ClearAdvancedListClip）——平时它没有裁剪，
    ///   因此永远不可能切到内容。
    /// ★ 位置与尺寸都不参与布局，右侧窗口该贴哪儿也不受影响；
    ///   位置校正仍然等动画放完再做（见 SettleAdvancedListAsync：动画期间量到的位置不作数）。
    /// </summary>
    private void PlayAdvancedListIntro()
    {
        try
        {
            var width = AdvancedListFrame.ActualWidth;
            var height = AdvancedListFrame.ActualHeight;

            // 还没量到尺寸（理论上不会：调用前刚 UpdateLayout 过）→ 不播，
            // 列表直接以完整的样子出现（宁可不播动画，也不能挂一块尺寸不对的裁剪）
            if (width < 1 || height < 1) return;

            var scale = new ScaleTransform { ScaleY = 0.02 };

            var clip = new RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, width, height),
                Transform = scale,
            };

            AdvancedListFrame.Clip = clip;

            var grow = new DoubleAnimation
            {
                From = 0.02,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(grow, scale);
            Storyboard.SetTargetProperty(grow, "ScaleY");

            var storyboard = new Storyboard();
            storyboard.Children.Add(grow);
            storyboard.Begin();

            // 放完摘掉裁剪（不摘的话：窗口一变 / 语言一换，旧裁剪框就会真的切掉一块内容）
            _ = ClearAdvancedListClipAsync(clip);
        }
        catch
        {
            // 动画放不出来不影响列表本身（最多是"直接就位"，没有那一下展开）
        }
    }

    /// <summary>
    /// 展开动画放完，把裁剪摘掉（<paramref name="clip"/> 对得上才摘 ——
    /// 万一这期间列表被关掉又打开、挂了新的一块，就不要动它）。
    /// </summary>
    private async Task ClearAdvancedListClipAsync(RectangleGeometry clip)
    {
        try
        {
            await Task.Delay(260);      // 比动画（200ms）长一点，确保它已经跑完

            if (ReferenceEquals(AdvancedListFrame.Clip, clip)) AdvancedListFrame.Clip = null;
        }
        catch
        {
            // 摘不掉也不影响（下一次打开会挂新的）
        }
    }

    /// <summary>
    /// 把列表**校正到「高定操作」按钮正下方**（左边缘对齐）—— 差多少补多少的自校正。
    /// ★ 位置本来已经在 ShowAdvancedList 里按"根元素原点"换算好了（第一次打开就到位）；
    ///   这一位是**兜底**：万一哪台机器上那套换算还差一点，这里量一次就把它补齐。
    ///
    /// ★★ 为什么不能用"算出来的坐标"直接定（2026-10 修"列表离按钮太远"）：
    ///   `TransformToVisual(null)` 给的是**窗口坐标**，而 Popup 的
    ///   HorizontalOffset / VerticalOffset 是**相对 Popup 所在的那棵树**算的
    ///   （本窗口的标题栏是并进内容区的，见 MainWindow 的 ExtendsContentIntoTitleBar）
    ///   —— 两套坐标系之间差着一段，于是"按钮下沿 + 8"算得好好的，画出来却整体偏下
    ///   （本文件里另一处摆 Popup 用的是 `TransformToVisual(XamlRoot.Content)`，
    ///     就是这个道理）。
    ///
    /// ★ 这里的做法**不假设两套坐标一致**：
    ///     ① 量出列表**实际**落在窗口的哪个位置；
    ///     ② 与"想去的位置"求差；
    ///     ③ 把差值补进 offset —— 下一次布局后它的实际位置就等于想去的那个位置。
    ///   差多少补多少，任何机器、任何 DPI 上都贴准，不需要事先知道差在哪里。
    /// ★ 幂等：已经贴好了再量一次差值是 0（补 0 次）。
    /// </summary>
    private void AlignAdvancedListToButton()
    {
        try
        {
            // 没布局完（宽高还是 0）就别量：那会儿的落点不作数
            if (AdvancedListFrame.ActualWidth < 1 || AdvancedListFrame.ActualHeight < 1) return;

            var rootWidth = XamlRoot?.Size.Width ?? 1360;
            var rootHeight = XamlRoot?.Size.Height ?? 900;

            // ★ 想去的地方：按钮正下方、左边缘对齐（与原生下拉菜单的位置习惯一致）
            var want = AdvancedButton.TransformToVisual(null)
                .TransformPoint(new Windows.Foundation.Point(0, AdvancedButton.ActualHeight + PanelGap));

            // ★ 先把它夹回窗口里 —— 窗口很窄 / 很矮时，宁可贴着右边或往下转，也不许顶出去
            var wantX = Math.Clamp(want.X, 8, Math.Max(8, rootWidth - AdvancedListFrame.ActualWidth - 8));
            var wantY = Math.Clamp(want.Y, 8, Math.Max(8, rootHeight - AdvancedListFrame.ActualHeight - 8));

            // ★ 它现在**实际**在哪儿（同一个坐标系量出来的，所以两边的差就是该补的量）
            var actual = AdvancedListFrame.TransformToVisual(null)
                .TransformPoint(new Windows.Foundation.Point(0, 0));

            var dx = wantX - actual.X;
            var dy = wantY - actual.Y;

            // 已经到位（或量出来的数不靠谱）→ 什么都不做
            if (double.IsNaN(dx) || double.IsNaN(dy)) return;
            if (Math.Abs(dx) > 600 || Math.Abs(dy) > 600) return;   // 离谱的量法直接不认
            if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5) return;

            // ★ 保险丝：量出来的落点必须与当前 offset 大致对得上（两套坐标之间只差一点
            //   原点偏移，不该差一个数量级）。要是量出来永远是 (0,0)（说明拿到的是
            //   "相对 Popup 自己"的坐标），这个差值就不是"该补多少"，
            //   补下去只会越跑越远 —— 那种情况宁可不补。
            if (Math.Abs(actual.X) < 1 && Math.Abs(actual.Y) < 1
                && (Math.Abs(AdvancedListPopup.HorizontalOffset) > 40
                    || Math.Abs(AdvancedListPopup.VerticalOffset) > 40))
            {
                return;
            }

            AdvancedListPopup.HorizontalOffset += dx;
            AdvancedListPopup.VerticalOffset += dy;

            // ★ 把这个差**记下来**（见 _advancedListLearned*）：下一次打开时直接带进换算，
            //   于是"这个窗口上还差多少"是一次比一次准的 —— 换算本来就对时它是 0（不会有副作用），
            //   换算差一点时它正好把那一点补上，第 2 次打开连那一小跳都没有。
            _advancedListLearnedDx += dx;
            _advancedListLearnedDy += dy;

            // 差值写一行日志（只在变化时写）：万一还有哪种机器上贴不准，这一行能直接看出差多少
            var note = string.Format("高定操作列表：对齐到按钮下方（补 Δ {0:0} × {1:0}）", dx, dy);
            if (note != _advancedListAlignLogged)
            {
                _advancedListAlignLogged = note;
                Services.StartupLog.Write(note);
            }
        }
        catch
        {
            // 量不到就维持初值（不影响使用，最多位置差一点）
        }
    }

    /// <summary>上一次写进日志的"对齐补了多少"（只在变化时写一行，别反复灌日志）。</summary>
    private string _advancedListAlignLogged = "";

    /// <summary>
    /// 已经实测出来的"还差多少"（横向 / 纵向）—— 摆位置时直接带上（见 ShowAdvancedList）。
    /// ★ 正常情况下它是 0（那套坐标换算本身就对）；只要量出来不为 0，就说明这台机器上
    ///   还差那么一点，带上之后就一次到位了。
    /// </summary>
    private double _advancedListLearnedDx;
    private double _advancedListLearnedDy;

    /// <summary>
    /// 打开之后**等展开动画放完**再量一遍，把列表校到按钮正下方（兜底）。
    ///
    /// ★★ 为什么是"等动画放完"，而不是一打开就量：
    ///   展开动画（EntranceThemeTransition）是**渲染变换**做的 —— 它滑下来的过程中，
    ///   `TransformToVisual` 量到的是"动画中的位置"（会比最终位置高一大截），
    ///   拿它去补差只会补出一个荒唐的偏移。等它落定再量，量到的才是真位置。
    ///   （所以**不放**"打开瞬间"那一拍：那一拍一量一个错。）
    /// ★ 两拍：第一拍是正经校正，第二拍是"万一窗口这会儿正被拖动 / 布局还在追"的保险。
    ///   两拍都是幂等的：已经贴好时差值是 0。
    /// ★ 每一拍都做两件事：把列表校到按钮下方；右侧窗口若开着，就按列表的新位置重新贴一次。
    /// </summary>
    private async Task SettleAdvancedListAsync()
    {
        foreach (var delay in new[] { 480, 1000 })
        {
            try
            {
                await Task.Delay(delay);
                if (!AdvancedListPopup.IsOpen) return;

                AlignAdvancedListToButton();
                if (DetailPopup.IsOpen) ApplyDetailGeometry();
            }
            catch
            {
                // 校不动就维持现状
            }
        }
    }

    /// <summary>
    /// 原「鼠标划过即展开」预选已关闭（2026-12 按用户要求：学生端一体机不要鼠标预选）。
    /// ★ 打开功能只走 <see cref="AdvancedFunc_Click"/>（点按 / 触碰一次）。
    /// </summary>
    private void AdvancedItem_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        // 故意留空：保留 XAML 绑定，避免再触发悬停预选
    }

    /// <summary>当前在右侧展开的是哪一项（功能的键；空串 = 没有）。</summary>
    private string _advancedShownKey = "";

    /// <summary>
    /// 打开某一项功能：点亮它那一项的对勾、并把界面在**列表右侧**展开
    /// （位置与尺寸见 <see cref="ApplyDetailGeometry"/>）。
    /// ★ 悬停（鼠标）与点击（触摸）**共用这一处** —— 两条路不会各写一套。
    /// </summary>
    private void ShowAdvancedFunc(string key)
    {
        Func<UIElement>? build = key switch
        {
            "reason" => BuildReasonPanel,
            "daily" => BuildDailyPanel,
            "ai" => BuildReportPanel,
            "addStudent" => BuildAddStudentPanel,
            "addColumn" => BuildAddColumnPanel,
            "import" => BuildImportPanel,
            "trim" => BuildTrimPanel,
            "export" => BuildExportPanel,
            "mark" => BuildMarkPanel,
            _ => null,
        };

        if (build is null) return;

        // 不再点亮行尾对勾（2026-12：移除选中态指示）
        CheckAdvancedMenu("");
        _advancedShownKey = key;
        ShowDetailPanel(build());
    }

    /// <summary>
    /// 「高定操作」列表里某一项的点击（自绘列表，见 ClassQuantPage.xaml 的 AdvancedListPopup）。
    ///
    /// ★ 每一项的 Tag 就是功能的键（reason / daily / ai / addStudent / addColumn /
    ///   import / trim / export / mark），具体见 ShowAdvancedFunc。
    /// ★ 点击这条主要是给**触摸屏**用的（鼠标移上去就已经开了，见 AdvancedItem_PointerEntered）。
    /// ★ 点完之后列表**不会收**（自绘的，没人能收它），右侧界面照旧贴着它展开 ——
    ///   这就是用户要的"展开后始终显示"。
    /// </summary>
    private void AdvancedFunc_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string key }) ShowAdvancedFunc(key);
    }

    /// <summary>
    /// 把"正在右边展开"的那个对勾挪到 <paramref name="key"/> 这一项上。
    ///
    /// ★ 对勾是**手绘**的：每一项的结尾都有一个透明的 FontIcon（见 XAML 里的 glyph &#xE73E;），
    ///   这里只负责把当前那一项点亮、其余熄掉（替代原来 ToggleMenuFlyoutItem 的系统的勾）。
    /// ★ 传空串 = 全部熄掉（右侧没有界面在展开时用，见 CloseAdvanced）。
    /// ★ 具体是"遍历列表里每一个 Button → 把里面那个 FontIcon 的透明度设一下"，
    ///   不再依赖菜单项那种系统类型，所以也没有类型判断的绕法。
    /// </summary>
    private void CheckAdvancedMenu(string key)
    {
        try
        {
            foreach (var child in AdvancedListItems.Children)
            {
                if (child is not Button button || button.Tag is not string tag) continue;
                if (button.Content is not Panel content) continue;

                var on = key.Length > 0 && string.Equals(tag, key, StringComparison.OrdinalIgnoreCase);

                foreach (var inner in content.Children)
                {
                    // ★ 只认 FontIcon：那一行里另外两个是 SymbolIcon 与 TextBlock，不会被误改
                    if (inner is FontIcon mark) mark.Opacity = on ? 1 : 0;
                }
            }
        }
        catch
        {
            // 勾不上只是少了指示，不影响功能
        }
    }

    /// <summary>
    /// 点遮罩（= 软件空白处）→ **整套**收起：列表 + 右侧窗口。
    /// ★ 这是"用户点空白处才关"那条规矩的落点 —— 列表与右侧窗口都是独立的小岛，
    ///   点它们不会走到这一层，所以到这里就一定是点了软件别处。
    /// </summary>
    private void PanelDismissLayer_PointerPressed(object sender, PointerRoutedEventArgs e)
        => HideAdvancedList();

    /// <summary>右侧窗口的宽度下限（窗口实在太窄时保底；允许压在主面板上，总比看不全强）。</summary>
    private const double DetailMinWidth = 320;

    /// <summary>右侧窗口的高度下限（同上：保底值，保证标题 + 一两行一定看得见）。</summary>
    private const double DetailMinHeight = 220;

    /// <summary>右侧窗口离软件窗口边缘留的白（右 / 下各留一点，别贴着边）。</summary>
    private const double DetailEdge = 8;

    /// <summary>
    /// 上一次写进日志的"右侧窗口几何"（用来避免鼠标每划过一个按钮就往日志里灌一行）。
    /// ★ 排查用：数值变了才写一行 —— 一眼能看出窗口小的时候到底算出了多大的窗口。
    /// </summary>
    private string _detailGeomLogged = "";

    /// <summary>
    /// 这块内容是不是"**按软件窗口的比例显示**"的那三块
    /// （缘由记录 <see cref="ReasonLogPage"/> / 每日整理 <see cref="DailyViewPage"/> /
    ///  DeepSeekAI 的 <see cref="ReportPanel"/>）。
    ///
    /// ★ 它们的共同点：本来就是"按窗口算尺寸"建出来的（见那三个 Build 方法里的 PanelSize）——
    ///   所以窗口一变，就该由 <see cref="ApplyDetailGeometry"/> 按当前窗口重算尺寸，
    ///   而不是停在打开那一刻的尺寸上。
    /// ★ 其余几块是表单，有自己的合适大小，不跟着窗口走（只受 MaxWidth / MaxHeight 约束）。
    /// </summary>
    private bool FillsWindow(UIElement content)
        => content is ReasonLogPage || content is DailyViewPage || ReferenceEquals(content, ReportPanel);

    /// <summary>
    /// 这三块浮动窗口占**软件窗口**的比例：2/4（= 一半）。
    /// ★ 用户要的就是"4 分之 2"：宽 = 窗口宽 × 2/4，高 = 窗口高 × 2/4。
    ///   ★ 想改成别的比例就改这一个数：例如 3/4 → `3.0 / 4.0`，三分之一 → `1.0 / 3.0`。
    /// ★ 比例算出来的尺寸不是最终值：还要被"不小于 320×220"与"不超出右边/下面剩余空间"
    ///   两道底线夹一道（见 ApplyDetailGeometry 里那两行 FitToRange）。
    /// </summary>
    private const double DetailWindowFraction = 2.0 / 4.0;

    /// <summary>
    /// 把 <paramref name="value"/> 夹进 [<paramref name="min"/>, <paramref name="max"/>]。
    /// ★ 特意不用 <c>Math.Clamp</c>：窗口窄到"最小值比最大值还大"时，Math.Clamp 会**抛异常**
    ///   （要求 min ≤ max）—— 那种情况下这里按最小值给，宁可压在别的东西上也要看得见内容。
    /// </summary>
    private static double FitToRange(double value, double min, double max)
        => Math.Min(Math.Max(value, min), Math.Max(min, max));

    /// <summary>
    /// 在操作面板**右侧紧贴**展开第二个窗口，显示该功能的完整界面。
    ///
    /// ★ 位置 = 主面板右边缘 + 一条缝，上边缘对齐 —— 看上去就是两个并排的窗口。
    ///
    /// ★★ 尺寸**跟着软件窗口走**（2026-10 按用户要求：窗口模式 / 任意窗口大小下
    ///   都要能看全，不许被遮挡或顶出窗口）：
    ///   · 宽度 = 窗口右边缘减去"主面板 + 缝 + 窗口留白 + 外框那一圈"，
    ///     用 MaxWidth 压在内容上（**MaxWidth 会压过内容自己写的固定 Width**）——
    ///     于是"裁剪操作"那种按列数算得很宽的表会自动收窄，而不是顶出去；
    ///   · 高度同理（用 MaxHeight）。内容太长由外框里的 ScrollViewer 出滚动条，
    ///     不会丢内容（见 ClassQuantPage.xaml 的 DetailPopup）。
    ///   ★ 位置本身不用夹：只要尺寸按"右边还剩下多少"算，右边缘就永远不会越过窗口 ——
    ///     也就不必把窗口往左挪、压到主面板上（那是下策）。
    ///   ★ 窗口窄到连下限都放不下时（DetailMinWidth/Height）才保底，那时允许压在主面板上。
    /// </summary>
    private void ShowDetailPanel(UIElement content)
    {
        // ★ 换内容时先把 DeepSeekAI 面板收起来：它是常驻元素（不像另外两块每次新建），
        //   不收的话会跟新内容叠着一起画。
        //   ★ 必须排除"这次显示的就是它自己"——否则刚设好的 Visible 会被自己按回去。
        if (!ReferenceEquals(content, ReportPanel)) CollapseReportPanel();

        DetailContent.Content = content;
        DetailPopup.XamlRoot = XamlRoot;

        // 位置与尺寸按**当前**窗口算（按钮正下方、往外铺满）——它同时负责
        // "窗口刚刚被改过大小"那一种情况（见 OnHostSizeChanged / RelayoutFloatingPanels）。
        ApplyDetailGeometry();

        DetailPopup.IsOpen = true;

        // 遮罩：点界面以外的任何地方 → 收起（Popup 自己没有这个行为，见 PanelDismissLayer）
        UpdateDismissLayer();
    }

    /// <summary>
    /// 按"现在有没有什么浮着的东西"决定那层遮罩露不露 —— 有（列表或右侧窗口）
    /// 就露出来接"点软件空白处"那一下，都没有就收起来（别挡着整个界面）。
    ///
    /// ★ 为什么每次都要重算、而不是"打开时显示、关闭时隐藏"：
    ///   列表与右侧窗口是**各自独立**开关的（右侧窗口会被加完学生、切标记模式等
    ///   顺手关掉，而列表要留着），写死两处迟早对不上 —— 这里就一个口径。
    /// ★ 遮罩以前还有个"压在系统菜单底下会让菜单自己消失"的坑，换成自绘列表后
    ///   这个问题不存在了（列表是我们的 Popup，遮罩压不着它）。
    /// </summary>
    private void UpdateDismissLayer()
    {
        try
        {
            PanelDismissLayer.Visibility = AdvancedListPopup.IsOpen || DetailPopup.IsOpen
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        catch
        {
            // 显示不出来最多是"点别处不收起"，不该影响别的
        }
    }

    /// <summary>
    /// **窗口大小变了**：把已经开着的两个浮动窗口就地重新摆一遍。
    ///
    /// ★★ 这是"还是会超过软件窗口"的真正原因（2026-10 修）：
    ///   几何只在**打开那一刻**算过一次。窗口随后被拉小（或者用户先把窗口改小、面板早就开着），
    ///   浮动窗口还停在上一次算出来的位置与尺寸上 —— 于是右边缘就顶出窗口了。
    ///   日志里那行"软件窗口 1344×891 …"算得没错，可屏幕上的窗口已经不是那个尺寸了。
    /// ★ 只重摆、不重开：不需要用户再划一遍鼠标。
    /// </summary>
    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // ★ 走合帧（见 _resizeSettle）：拖动窗口时这个事件每帧都来，
        //   而重摆浮动窗口要量实际尺寸、算几何，展开着的时候还要多跑一轮布局 ——
        //   直接干就是"拖一下卡一下"。
        _resizeSettle?.Bump();
    }

    /// <summary>
    /// 合帧器真正干的那件事：**把跟尺寸有关的两件重活一次干完**
    /// （重算列宽 + 重摆浮动窗口）。
    ///
    /// ★ 两件事合在一个尾单里：一次 <c>SizeChanged</c> 往往会连着触发好几轮
    ///   （表体、页面、表头各报一次），分开排队会变成"同一帧里同一件事干两遍"。
    /// </summary>
    private void OnResizeSettled()
    {
        var viewportWidth = BodyScroll.ViewportWidth;
        var bodyHeight = BodyScroll.ActualHeight;
        var prevViewport = _lastSettledViewportWidth;
        var prevHeight = _lastSettledBodyHeight;
        _lastSettledViewportWidth = viewportWidth;
        _lastSettledBodyHeight = bodyHeight;

        // 仅宽度小幅变化（<20px）且高度未变：典型是纵向滚动条出现/消失造成的视口抖动，
        // 不必重摆浮动面板（列宽 RefitTable 本身也有 20px 阈值）。
        if (!double.IsNaN(prevViewport) && !double.IsNaN(prevHeight))
        {
            var dw = Math.Abs(viewportWidth - prevViewport);
            var dh = Math.Abs(bodyHeight - prevHeight);
            if (dw > 0.5 && dw < 20 && dh < 0.5) return;
        }

        RefitTable();
        RelayoutFloatingPanels();
    }

    /// <summary>
    /// 重摆两个浮动窗口（**唯一入口是 <see cref="OnResizeSettled"/>**：
    /// 这一页 SizeChanged 与表体 BodyScroll.SizeChanged 现在都只是给合帧器递个信号，
    /// 由它合并成"停手后摆一次"——见 <see cref="_resizeSettle"/>）。
    ///
    /// ★ 两个信号重复触发也无害：重摆是幂等的（算出来一样就不动）。
    /// ★ 只有"浮层真的开着"的时候才花钱：没开的话这两个 if 都不进去，几乎零成本。
    /// </summary>
    private void RelayoutFloatingPanels()
    {
        try
        {
            // ★ 列表也要跟着重摆：它挂在按钮正下方，窗口一改大小按钮就动了 ——
            //   而且**必须先摆它**，右侧窗口才贴得到它的新位置。
            //   ★ 用自校正那套（量实际落点 + 补差）：它本身就是"让实际位置等于想去的位置"，
            //     所以窗口改大小后照样一次摆准（见 AlignAdvancedListToButton）。
            if (AdvancedListPopup.IsOpen) AlignAdvancedListToButton();

            if (DetailPopup.IsOpen) ApplyDetailGeometry();
        }
        catch
        {
            // 重摆失败不影响已经显示的内容（最多位置不理想）
        }
    }

    /// <summary>
    /// 把展开的那块界面按**当前**窗口摆好（尺寸夹 + 位置夹 + 几何日志）。
    /// ★ 打开内容时调一次（见 ShowDetailPanel），窗口尺寸变化时再调一次
    ///   （见 OnHostSizeChanged / RelayoutFloatingPanels）—— 共用同一段，不会有两套算法。
    /// </summary>
    private void ApplyDetailGeometry()
    {
        // ★ 先把上一次可能留下的"硬夹"解除（见方法末尾那段）：
        //   不解除的话，换成内容更窄的面板时，外框会一直卡在上一次的宽度上。
        try
        {
            DetailFrame.Width = double.NaN;
            DetailFrame.Height = double.NaN;
        }
        catch
        {
            // 解不开就维持原样
        }

        // ★★ 展开位置：**紧贴列表右侧**（2026-10 按用户要求）——
        //    上边缘与列表齐平，往右铺满、往下铺满（尺寸见下面那两行"可用"的计算）。
        //    ★ 列表是我们自己的 Popup，位置与宽度都是**已知的**（不像系统菜单量不到）：
        //        列表左边缘 = AdvancedListPopup.HorizontalOffset
        //        列表右边缘 = 左边缘 + 外框的实际宽度
        //      所以"紧贴"能做得很准 —— 一个像素的缝都不留（用户要的就是这个）。
        //    ★ 位置本身不用夹：只要尺寸按"右边还剩下多少"算，右边缘就永远不会越过窗口。
        var listLeft = AdvancedListPopup.HorizontalOffset;
        var listWidth = AdvancedListFrame.ActualWidth;
        if (listWidth < 1) listWidth = PanelMinWidth;      // 还没量到（理论上不会：先摆列表再开窗口）

        var wantX = listLeft + listWidth;
        var wantY = AdvancedListPopup.VerticalOffset;

        // ★ 列表**没开**的时候就别用它的坐标（那是不作数的旧值）：
        //   位置退回"按钮正下方 + 一个最小宽度"——这是这条路径原来那套算法，
        //   学生端那两个按钮（也走这个重摆）在窗口改大小时的位置因此与以前一模一样。
        if (!AdvancedListPopup.IsOpen)
        {
            var buttonTopLeft = AdvancedButton.TransformToVisual(null)
                .TransformPoint(new Windows.Foundation.Point(0, 0));

            wantX = buttonTopLeft.X + PanelMinWidth;
            wantY = buttonTopLeft.Y + AdvancedButton.ActualHeight + PanelGap;
        }

        // ★ 当前软件窗口有多大（XamlRoot 就是整个窗口的坐标范围）
        var rootWidth = XamlRoot?.Size.Width ?? 1360;
        var rootHeight = XamlRoot?.Size.Height ?? 900;

        // 外框自己还占一圈内边距 + 一圈边框（与 XAML 里的数一致，改一处要同步另一处）
        var chrome = (PanelBorderPadding + PanelBorderThickness) * 2;

        var roomWidth = rootWidth - wantX - DetailEdge - chrome;
        var roomHeight = rootHeight - wantY - DetailEdge - chrome;

        var limitWidth = Math.Max(DetailMinWidth, roomWidth);
        var limitHeight = Math.Max(DetailMinHeight, roomHeight);

        // ★★ 位置也夹一道（2026-10 再修）：上面按"右边还剩多少"算尺寸，
        //    正常情况下右边缘正好贴到窗口留白处（不用挪）。
        //    但窗口窄到连下限（DetailMinWidth/Height）都放不下时，尺寸就大于可用空间了 ——
        //    这时**宁可把窗口往左 / 往上挪**（可能压到主面板上），也绝不许它顶出软件窗口。
        var popupWidth = limitWidth + chrome;
        var popupHeight = limitHeight + chrome;

        wantX = Math.Clamp(wantX, DetailEdge, Math.Max(DetailEdge, rootWidth - popupWidth - DetailEdge));
        wantY = Math.Clamp(wantY, DetailEdge, Math.Max(DetailEdge, rootHeight - popupHeight - DetailEdge));

        // ★★ 尺寸压在外框上 —— 而不是只压在内容上（2026-10 修：光压内容还夹不住）：
        //    外框（DetailFrame）才是 Popup 的直接子元素，**它的尺寸就是这个浮动窗口的尺寸**；
        //    内容是它的孩子，各种内容（页面 / 表格 / 常驻面板）自己怎么写宽度都跑不出这一圈。
        //    ★ + chrome：上面算的是"内容能有多大"，外框自己还要占一圈内边距与边框。
        DetailFrame.MaxWidth = limitWidth + chrome;
        DetailFrame.MaxHeight = limitHeight + chrome;

        // ★★ 内容尺寸（2026-10 按用户要求：缘由记录 / 每日整理 / DeepSeekAI 这三块
        //    **始终按当前软件窗口的 2/4 显示**）：
        //    这三块本来就是"按窗口算尺寸"建出来的（见 BuildReasonPanel / BuildDailyPanel /
        //    BuildReportPanel 里那三处 PanelSize()）—— 可那**只在打开那一刻**算了一次：
        //    窗口随后一变，它就停在老尺寸上，既不是"跟着窗口走"，更不是固定的比例。
        //    现在每次重算几何时都按**当前窗口的 2/4**给尺寸：
        //      宽 = 窗口宽 × 2/4，高 = 窗口高 × 2/4（比例见 DetailWindowFraction）
        //    —— 窗口一大它就跟着大、一小就跟着小，比例恒定（几何在窗口每次变化时都会重算，
        //       见 OnHostSizeChanged / RelayoutFloatingPanels）。
        //    ★ 两道底线压着它：不小于 DetailMinWidth/Height（320×220，否则装不下一行内容），
        //      不超过"右边 / 下面还剩多少"（limitWidth/limitHeight，绝不许顶出软件窗口）。
        //    ★ 其它几块（添加学生 / 加列 / 导入 / 裁剪 / 导出 / 标记）**不动它们的尺寸**：
        //      那些是"表单"，自己有合适的大小，硬撑到满屏反而难看 —— 它们只受下面那两行
        //      MaxWidth / MaxHeight 约束（顶不出去就行）。
        if (DetailContent.Content is FrameworkElement sized)
        {
            if (FillsWindow(sized))
            {
                sized.Width = FitToRange(rootWidth * DetailWindowFraction, DetailMinWidth, limitWidth);
                sized.Height = FitToRange(rootHeight * DetailWindowFraction, DetailMinHeight, limitHeight);
            }

            // 内容自己也夹一次（保险）：主要是让"按列数算得很宽"的那种表在布局阶段就收窄
            sized.MaxWidth = limitWidth;
            sized.MaxHeight = limitHeight;
        }

        DetailPopup.HorizontalOffset = wantX;
        DetailPopup.VerticalOffset = wantY;

        // ★ 几何写进启动日志（只在数值变化时写一行）：
        //   万一还有"顶出窗口"的情况，这一行能直接看出是"算错了可用空间"
        //   还是"算对了但没夹住"。
        try
        {
            var geom = string.Format(
                "展开窗口（列表下方）：软件窗口 {0:0}×{1:0}，偏移 ({2:0},{3:0})，"
                + "可用 {4:0}×{5:0}，实际限制 {6:0}×{7:0}（外框含 {8:0}）",
                rootWidth, rootHeight, wantX, wantY,
                roomWidth, roomHeight, limitWidth, limitHeight, chrome);

            if (geom != _detailGeomLogged)
            {
                _detailGeomLogged = geom;
                Services.StartupLog.Write(geom);
            }
        }
        catch
        {
            // 日志写不上不影响打开窗口
        }

        // ★★ 兜底硬夹 —— 这是"还是超过软件窗口"的最后一步（2026-10）：
        //
        //    日志已经证明**算得没错**（每次拖动窗口，可用宽度都跟着变、偏移也对），
        //    可屏幕上那块窗口就是不缩 —— 实测下来是：**Popup 已经打开的时候，
        //    改 MaxWidth / MaxHeight 不一定让它当场重新量一遍**。
        //    所以这里等这一轮布局跑完，再看一眼**实际**尺寸：
        //    超出上限就直接把外框的 Width / Height 定到上限 ——
        //    显式宽高是布局的硬约束，这一下必定生效。
        //
        //    ★ 因为是"先量、后夹"，不会把内容本来就窄的面板撑大（那种情况下实际 ≤ 上限，
        //      这一段整个不动）。
        //    ★ 下次换内容时开头会先把这两个值解除（见方法开头），免得卡在旧宽度上。
        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    var maxW = DetailFrame.MaxWidth;
                    var maxH = DetailFrame.MaxHeight;

                    var actualW = DetailFrame.ActualWidth;
                    var actualH = DetailFrame.ActualHeight;

                    var overW = !double.IsNaN(maxW) && actualW > maxW + 0.5;
                    var overH = !double.IsNaN(maxH) && actualH > maxH + 0.5;

                    if (!overW && !overH) return;      // 正常情况：什么也不用做

                    if (overW) DetailFrame.Width = maxW;
                    if (overH) DetailFrame.Height = maxH;

                    Services.StartupLog.Write(string.Format(
                        "右侧窗口（兜底硬夹）：布局后实际 {0:0}×{1:0} 超过上限 {2:0}×{3:0} → 已定死宽高",
                        actualW, actualH, maxW, maxH));
                }
                catch
                {
                    // 夹不住最多是位置不理想，不该影响别的
                }
            });
        }
        catch
        {
            // 排不进队列也无所谓：上面的 Max 已经尽力了
        }
    }

    /// <summary>收起展开的界面（连同遮罩与里面挂着的界面）。</summary>
    private void CloseAdvanced()
    {
        try
        {
            // ★ 面板一关就让扫描停下、监听撤掉：不能让它在后台一直转硬盘
            _scanner?.Stop();
            _importList = null;
            _importStatus = null;

            CheckAdvancedMenu("");   // 列表上的对勾一起取消（没有界面在展开了）
            _advancedShownKey = "";  // "现在展开的是哪一项"也一起忘掉

            _studentPanelAnchor = null;   // 学生面板那套的"记住是谁开的"一起清掉

            DetailPopup.IsOpen = false;
            DetailContent.Content = null;

            // ★ 关窗就把它收起来：DeepSeekAI 面板是**常驻元素**（不像另外两块每次新建），
            //   不收的话下次打开会跟别的面板叠着一起画出来。
            CollapseReportPanel();

            // ★ 这里**只关右侧那个窗口**（列表要留着，见 HideAdvancedList 的说明）：
            //   遮罩该不该露由 UpdateDismissLayer 统一决定 —— 列表还开着就继续留着，
            //   否则"点软件空白处"那一下没人接。
            UpdateDismissLayer();
        }
        catch
        {
            // 收不起来不影响下一步
        }
    }

    /// <summary>操作面板的最小宽度（拿不到实际宽度时的兜底，与 XAML 里的 MinWidth 一致）。</summary>
    private const double PanelMinWidth = 246;

    /// <summary>两个面板之间留的缝：看得出是两个窗口，而不是一整块板子。</summary>
    private const double PanelGap = 8;

    /// <summary>面板里那几行小灰字用的画刷。</summary>
    private static SolidColorBrush Hint() => new(Color.FromArgb(0x99, 0x80, 0x80, 0x80));

    /// <summary>校验不通过时的红字。</summary>
    private static SolidColorBrush Alert() => new(Color.FromArgb(0xFF, 0xD1, 0x34, 0x38));

    /// <summary>
    /// 右侧窗口里的「裁剪操作」界面。
    ///
    /// ★ 它就是原来那个「清空」按钮的扩展：以前只能"整班一次清光"，
    ///   现在既能勾选几个批量删，也没丢清空 —— 两个都在这里。
    /// ★ 顺带补上了表格里"操作"列被移除后空出来的入口：
    ///   想删某一行，就在这个列表里勾它、点「删除选中」。
    /// </summary>
    private UIElement BuildTrimPanel()
    {
        // 列 = 表格当前可见的**全部列**（含自定义考核项与总分、排名），顺序也一样
        var columns = TrimColumns();

        // 面板宽度跟着列数走（并且不会超出屏幕，见 PanelWidthFor）
        var fixedWidth = TrimBoxSize + TrimLeft + 24
                         + columns.Sum(c => c.Width)
                         + Math.Max(0, columns.Count - 1) * TrimGap;

        // ★ 间距一律收紧：这个窗口要塞进更多人。
        var panel = new StackPanel { Spacing = 6, Width = PanelWidthFor(fixedWidth) };

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("trim.title"),
            FontSize = 15,
            Foreground = new SolidColorBrush(TrimInk()),
        });

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("trim.hint"),
            FontSize = 12,
            Foreground = new SolidColorBrush(TrimInk()),
            TextWrapping = TextWrapping.Wrap,
        });

        // 表头：与每一行共用同一套列宽、间距、左边距 —— 两边的列才对得齐
        // （之前错位就是因为表头自己写死了一个宽度）
        var headRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = TrimGap,
            Padding = new Thickness(TrimLeft, 0, 0, 0),
        };
        headRow.Children.Add(new Border { Width = TrimBoxSize });   // 让出勾选框那一格

        foreach (var (_, label, width) in columns)
        {
            var cell = BuildTrimCell(label, width);
            cell.Foreground = new SolidColorBrush(TrimInk());
            headRow.Children.Add(cell);
        }

        // 表头下面那条线比行线重一点：一眼分得出哪里是表头、哪里是数据
        var head = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = new SolidColorBrush(TrimHeadLine()),
            Padding = new Thickness(0, 0, 0, 5),
            Child = headRow,
        };
        panel.Children.Add(head);

        // ---- 列表 ----
        // ★ 这里**不用 ListView**，每一行自己拼：
        //   1) ListView 的选中态会刷一整条纯色背景（就是那个"长条"）；
        //   2) 行内缩由模板决定，表头和行总是差几个像素对不齐；
        //   3) 多选打勾的颜色走系统主题资源，按"浅色配深勾"改不动。
        //   自己拼：位置用同一组常量，颜色按当前主题算，全都精确可控。
        var rows = new List<(JsonObject Student, Border Box, FontIcon Tick)>();
        var picked = new HashSet<JsonObject>();

        var body = new StackPanel();

        var scroll = new ScrollViewer
        {
            Height = 356,
            Content = body,
            // ★ 去掉滚动条：它白占十几像素宽、还把每一行挤窄。滚轮照常能滚。
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        panel.Children.Add(scroll);

        var status = new TextBlock
        {
            Text = Loc.T("trim.selected", 0),
            FontSize = 12,
            Foreground = new SolidColorBrush(TrimInk()),
        };
        panel.Children.Add(status);

        // ---- 按钮 ----
        var selectAllButton = new Button { Content = Loc.T("trim.selectAll") };

        // ★ "取消全选"平时不出现，全选之后才顶掉"全选"按钮
        //   （手动一个个勾满也会自动切换，不必让用户去猜）
        var selectNoneButton = new Button
        {
            Content = Loc.T("trim.selectNone"),
            Visibility = Visibility.Collapsed,
        };

        var deleteButton = new Button
        {
            Content = Loc.T("trim.delete"),
            IsEnabled = false,
        };

        // 勾选外观：勾的深浅、方块的底色/边框都是**按当前主题算出来的**
        void Paint(bool on, Border box, FontIcon tick)
        {
            tick.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            box.Background = new SolidColorBrush(TrimBoxFill(on));
            box.BorderBrush = new SolidColorBrush(TrimBoxStroke(on));
        }

        void Refresh()
        {
            deleteButton.IsEnabled = picked.Count > 0;
            status.Text = Loc.T("trim.selected", picked.Count);

            var all = rows.Count > 0 && picked.Count == rows.Count;
            selectAllButton.Visibility = all ? Visibility.Collapsed : Visibility.Visible;
            selectNoneButton.Visibility = all ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_sheet is not null)
        {
            foreach (var student in _sheet.Students)
            {
                var (row, box, tick) = BuildTrimRow(student, columns);
                rows.Add((student, box, tick));

                // 整行可点：不必非得戳中那个小方块
                row.Tapped += (_, _) =>
                {
                    var on = !picked.Contains(student);
                    if (on) picked.Add(student); else picked.Remove(student);

                    Paint(on, box, tick);
                    Refresh();
                };

                body.Children.Add(row);
            }
        }

        Refresh();

        selectAllButton.Click += (_, _) =>
        {
            picked.Clear();
            foreach (var (student, box, tick) in rows)
            {
                picked.Add(student);
                Paint(true, box, tick);
            }
            Refresh();
        };

        selectNoneButton.Click += (_, _) =>
        {
            picked.Clear();
            foreach (var (_, box, tick) in rows)
            {
                Paint(false, box, tick);
            }
            Refresh();
        };

        // 删除选中：确认一次再动手 —— 删学生不可撤销
        deleteButton.Click += async (_, _) =>
        {
            if (_sheet is null || picked.Count == 0) return;

            var count = picked.Count;
            var targets = picked.ToList();

            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = Loc.T("trim.confirmDelete"),
                Content = Loc.T("trim.confirmDeleteBody", count),
                PrimaryButtonText = Loc.T("trim.delete"),
                CloseButtonText = Loc.T("common.cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

            foreach (var student in targets) _sheet.RemoveStudent(student);

            ClassQuant.RecalcAll(_sheet.Students, _sheet.Columns);
            MarkDirty();
            RenderTable();
            UpdateSummary();

            ShowInfo(InfoBarSeverity.Success, Loc.T("trim.deleted", count));
            CloseAdvanced();
        };

        // 清空全班：原来的「清空」功能，一个字都没丢
        var clearButton = new Button { Content = Loc.T("trim.clearAll") };
        clearButton.Click += async (_, _) =>
        {
            if (_sheet is null) return;

            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = Loc.T("sheet.clearDialogTitle"),
                Content = Loc.T("sheet.clearDialogBody"),
                PrimaryButtonText = Loc.T("sheet.clearDialogOk"),
                CloseButtonText = Loc.T("common.cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

            _sheet.ClearStudents();
            _rowOrder.Clear();
            MarkDirty();
            RenderTable();
            UpdateSummary();
            CloseAdvanced();
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(selectAllButton);
        buttons.Children.Add(selectNoneButton);
        buttons.Children.Add(deleteButton);
        buttons.Children.Add(clearButton);
        panel.Children.Add(buttons);

        return panel;
    }

    /// <summary>裁剪列表的固定量：勾选框边长、左边距、列间距（表头与每一行共用，才能对齐）。</summary>
    private const double TrimBoxSize = 16;
    private const double TrimLeft = 6;
    private const double TrimGap = 10;

    /// <summary>
    /// 右侧面板要显示的列 = 表格里**当前可见的全部列**，
    /// 种类、名字、顺序都跟表格一模一样（含自定义考核项与总分、排名）。
    /// 「裁剪操作」与「添加学生」共用这一份。
    ///
    /// ★ 为什么直接取 VisibleColumns()：那正是表格构建时用的那一份，
    ///   已经过改名 / 拖过的顺序 / 删掉的列三道处理 ——
    ///   所以用户改完表格再展开面板，看到的就是最新的（"实时同步"就是这么来的）。
    /// ★ 宽度另给一套更紧凑的：表格里有些列要给「−／＋」按钮留位置（比如「日常」132），
    ///   面板里只要装得下文字，没必要那么宽。
    /// ★ 宽 0 = 自动占满剩余（「缘由」内容长短不定，让它自己伸缩）。
    /// </summary>
    private List<(string Key, string Label, double Width)> TrimColumns()
    {
        var list = new List<(string, string, double)>();

        foreach (var (key, label, type, _) in VisibleColumns())
        {
            list.Add((key, label, PanelColumnWidth(key, type, label)));
        }

        return list;
    }

    /// <summary>
    /// 面板里的列宽：比表格紧凑，够放文字即可（0 = 占满剩余）。
    /// ★ 跟着列的种类走：文本类（自定义的「*」列）宽一点，数字类窄一点。
    /// </summary>
    private static double PanelColumnWidth(string key, string type, string label) => key switch
    {
        "no" => 52,
        "name" => 68,
        "dorm" => 60,
        "daily" => 46,
        ClassQuant.KeyReason => 0,      // 缘由：内容长短不定，占满剩余
        _ => type == ClassQuant.CustomType
            ? (label.StartsWith("*", StringComparison.Ordinal) ? 64 : 52)
            : 48,                        // 总分 / 排名
    };

    /// <summary>
    /// 这一列在「添加学生」表单里是不是"文本"（原样存，不按数字解析）。
    /// ★ 固定列里 学号/姓名/宿舍 是文本、「日常」是分数；
    ///   自定义列沿用表格那套判据：标签以 '*' 开头的算文本列。
    /// </summary>
    private static bool IsPanelTextColumn(string key, string label)
    {
        if (key is "no" or "name" or "dorm") return true;
        if (key == ClassQuant.KeyDaily) return false;

        return label.StartsWith("*", StringComparison.Ordinal);
    }

    /// <summary>
    /// 面板宽度：跟着列数走（列多就宽一点），但**不超过屏幕放得下的范围** ——
    /// 这个面板浮在主面板右侧，太宽会被挤出屏幕外，反而看不全。
    /// </summary>
    private double PanelWidthFor(double fixedWidth)
    {
        var screen = 1280d;

        try
        {
            if (XamlRoot is not null && XamlRoot.Size.Width > 1) screen = XamlRoot.Size.Width;
        }
        catch
        {
            // 拿不到就按兜底值算
        }

        // 右侧还剩多少：屏幕宽 - 主面板 - 中间那条缝 - 右边留一点
        var room = Math.Max(560, screen - PanelMinWidth - PanelGap - 60);

        return Math.Clamp(fixedWidth + 120, 560, Math.Min(900, room));
    }

    /// <summary>
    /// 当前是不是深色主题。
    /// ★ 用 ActualTheme（**实际生效**的那个），"跟随系统"那一档也算得对。
    /// </summary>
    private bool TrimIsDark => ActualTheme == ElementTheme.Dark;

    /// <summary>
    /// 文字颜色：**浅色模式用深色字，深色模式用浅色字**。
    /// ★ 不再用那种半透明的灰 —— 表头在浅色下太淡、深色下发灰，两种主题都看不清。
    /// </summary>
    private Color TrimInk() => TrimIsDark
        ? Color.FromArgb(0xFF, 0xE8, 0xE8, 0xE8)
        : Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B);

    /// <summary>
    /// 对勾的颜色：**浅色模式深色勾、深色模式浅色勾**（与方块的底色正好相反，对比拉满）。
    /// </summary>
    private Color TrimTickColor() => TrimIsDark
        ? Color.FromArgb(0xFF, 0xF2, 0xF2, 0xF2)
        : Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1B);

    /// <summary>勾选方块的底色：未选中透明；选中时浅色模式配白底、深色模式配深底。</summary>
    private Color TrimBoxFill(bool on)
    {
        if (!on) return Microsoft.UI.Colors.Transparent;

        return TrimIsDark
            ? Color.FromArgb(0xFF, 0x3A, 0x3A, 0x3A)
            : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
    }

    /// <summary>勾选方块的边框色（跟着勾走，保证两种主题下都看得见）。</summary>
    private Color TrimBoxStroke(bool on) => TrimIsDark
        ? (on ? Color.FromArgb(0xFF, 0xE0, 0xE0, 0xE0) : Color.FromArgb(0xFF, 0x7A, 0x7A, 0x7A))
        : (on ? Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1B) : Color.FromArgb(0xFF, 0x7A, 0x7A, 0x7A));

    /// <summary>
    /// 表格分隔线（每一行下面那条）：浅色主题用浅灰、深色主题用深灰。
    /// ★ 不跟着强调色走 —— 它是"划分行"的辅助线，颜色一艳反而抢内容的注意力。
    /// </summary>
    private Color TrimLine() => TrimIsDark
        ? Color.FromArgb(0xFF, 0x3D, 0x3D, 0x3D)
        : Color.FromArgb(0xFF, 0xDE, 0xDE, 0xDE);

    /// <summary>表头下面那条线：比行线重一点，把表头和数据分开。</summary>
    private Color TrimHeadLine() => TrimIsDark
        ? Color.FromArgb(0xFF, 0x5C, 0x5C, 0x5C)
        : Color.FromArgb(0xFF, 0xB8, 0xB8, 0xB8);

    /// <summary>裁剪列表里的一格（宽度 &gt; 0 才固定列宽，0 表示自动伸缩）。</summary>
    private static TextBlock BuildTrimCell(string text, double width)
    {
        var cell = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (width > 0) cell.Width = width;

        return cell;
    }

    /// <summary>一行学生：勾选框 + 各个常量列的值（外层 Border 负责画行分隔线）。</summary>
    private (Border Row, Border Box, FontIcon Tick) BuildTrimRow(
        JsonObject student, List<(string Key, string Label, double Width)> columns)
    {
        var tick = new FontIcon
        {
            Glyph = "\uE73E",                       // Segoe Fluent / MDL2 的对勾
            FontSize = 9,
            Foreground = new SolidColorBrush(TrimTickColor()),
            Visibility = Visibility.Collapsed,
        };

        var box = new Border
        {
            Width = TrimBoxSize,
            Height = TrimBoxSize,
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(TrimBoxStroke(false)),
            Background = new SolidColorBrush(TrimBoxFill(false)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = tick,
        };

        var cells = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = TrimGap,
            Padding = new Thickness(TrimLeft, 4, 0, 4),
            // ★ 透明底也是必要的：不铺底色的话，空白处接不到点击，"整行可点"就落空了
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };

        cells.Children.Add(box);

        foreach (var (key, _, width) in columns)
        {
            var cell = BuildTrimCell(QuantSheet.Cell(student, key), width);
            cell.Foreground = new SolidColorBrush(TrimInk());
            cells.Children.Add(cell);
        }

        // 每一行下面一条细线 —— 与表头那条一起，就是"表格分隔线"
        var row = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = new SolidColorBrush(TrimLine()),
            Child = cells,
        };

        return (row, box, tick);
    }

    // ============================================================
    //  导入名单：右侧窗口 + 自动扫描
    // ============================================================
    /// <summary>扫描器整个页面共用一个（反复展开面板不会越积越多）。</summary>
    private NameFileScanner? _scanner;

    /// <summary>当前面板里的列表 / 状态行，以及已找到的数量（面板关掉后置空）。</summary>
    private ListView? _importList;
    private TextBlock? _importStatus;
    private int _importFound;

    /// <summary>
    /// 右侧窗口里的「导入名单」界面。
    ///
    /// ★ 打开就**自动开始扫描**本机上可能的名单文件，边扫边往列表里加
    ///   （先桌面 / 文档 / 下载，再接着扫其它磁盘），并盯着常用位置实时更新。
    /// ★ 扫描在后台线程跑、结果成批送到界面（见 NameFileScanner）；
    ///   面板一关就停下扫描、撤掉监听 —— 不能让它在后台一直转硬盘。
    /// </summary>
    private UIElement BuildImportPanel()
    {
        var panel = new StackPanel { Spacing = 10, Width = 460 };

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("import.title"),
            FontSize = 15,
        });

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("import.hint"),
            FontSize = 12,
            Foreground = Hint(),
            TextWrapping = TextWrapping.Wrap,
        });

        var status = new TextBlock
        {
            Text = Loc.T("import.scanning"),
            FontSize = 12,
            Foreground = Hint(),
            TextWrapping = TextWrapping.Wrap,
        };
        panel.Children.Add(status);

        var list = new ListView
        {
            Height = 290,
            SelectionMode = ListViewSelectionMode.Single,
        };
        panel.Children.Add(list);

        var importButton = new Button
        {
            Content = Loc.T("import.do"),
            IsEnabled = false,
        };

        list.SelectionChanged += (_, _) =>
        {
            importButton.IsEnabled = list.SelectedItem is ListViewItem { Tag: string };
        };

        importButton.Click += async (_, _) =>
        {
            if (list.SelectedItem is not ListViewItem { Tag: string path }) return;
            await ImportFileAsync(path, System.IO.Path.GetFileName(path));
        };

        var chooseButton = new Button { Content = Loc.T("import.choose") };
        chooseButton.Click += (_, _) => Import_Click(chooseButton, new RoutedEventArgs());

        var rescanButton = new Button { Content = Loc.T("import.rescan") };
        rescanButton.Click += (_, _) =>
        {
            list.Items.Clear();
            _importFound = 0;
            status.Text = Loc.T("import.scanning");
            _scanner?.Start();
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(chooseButton);
        buttons.Children.Add(rescanButton);
        buttons.Children.Add(importButton);
        panel.Children.Add(buttons);

        // ---- 接上扫描器：订阅只做一次，之后每次展开只是 Start ----
        if (_scanner is null)
        {
            _scanner = new NameFileScanner();
            _scanner.FoundBatch += OnScanFound;
            _scanner.Finished += OnScanFinished;
        }

        _importList = list;
        _importStatus = status;
        _importFound = 0;

        _scanner.Start();

        return panel;
    }

    /// <summary>扫描器发现了一批文件（**后台线程**）→ 切回 UI 线程填进列表。</summary>
    private void OnScanFound(IReadOnlyList<NameFileScanner.Found> files)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_importList is null) return;

            foreach (var file in files)
            {
                _importList.Items.Add(BuildImportRow(file));
            }

            _importFound += files.Count;

            if (_importStatus is not null)
            {
                _importStatus.Text = Loc.T("import.count", _importFound);
            }
        });
    }

    /// <summary>两级都扫完了（**后台线程**）。</summary>
    private void OnScanFinished()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_importStatus is null) return;

            _importStatus.Text = _importFound > 0
                ? Loc.T("import.scanDone", _importFound)
                : Loc.T("import.empty");
        });
    }

    /// <summary>列表里的一行：文件名 + 完整路径（太长就省略）。</summary>
    private static ListViewItem BuildImportRow(NameFileScanner.Found file) => new()
    {
        Tag = file.Path,
        Content = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock
                {
                    Text = file.Name,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
                new TextBlock
                {
                    Text = file.Path,
                    FontSize = 11,
                    Foreground = Hint(),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        },
    };

    // ============================================================
    //  自定义列（可增删改考核项）
    // ============================================================
    /// <summary>
    /// 常用列名，点一下就填进"列名"框（带 * 的是文字列）。
    /// ★ 这些是**插进去当列名用的数据**（列名是老师自己命名的），所以不随界面语言翻译。
    /// </summary>
    private static readonly string[] ColumnPresets =
    {
        "早读", "课间操", "午休",
        "晚自习", "课堂纪律", "作业",
        "卫生", "出勤", "*备注",
    };

    /// <summary>
    /// 右列里的「添加自定义列」界面（原来是一个居中弹窗）。
    ///
    /// ★ 与弹窗的两点差别：
    ///   1) 校验不过不再"关掉再重弹"，而是就在面板里提示一行红字 ——
    ///      已经填的内容不丢，也不用从头再点一遍；
    ///   2) 面板不会因为鼠标移开而消失（否则没法填），点别处才关。
    /// </summary>
    private UIElement BuildAddColumnPanel()
    {
        var box = new TextBox
        {
            Header = Loc.T("sheet.addColumn.name"),
            PlaceholderText = Loc.T("sheet.addColumn.nameHint"),
            MaxLength = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var panel = new StackPanel { Spacing = 10, Width = 372 };

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("sheet.addColumn.title"),
            FontSize = 15,
        });

        panel.Children.Add(box);

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("sheet.addColumn.presets"),
            FontSize = 12,
            Foreground = Hint(),
        });
        panel.Children.Add(BuildChipGrid(ColumnPresets, (name, _) =>
        {
            box.Text = name;
            box.SelectionStart = box.Text.Length;
            box.Focus(FocusState.Programmatic);
        }));

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("sheet.addColumn.note"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = Hint(),
        });

        // 之前删掉的列在这里一键恢复（数据一直在，只是没显示）
        if (_hiddenCols.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = Loc.T("sheet.addColumn.hidden"),
                FontSize = 12,
                Foreground = Hint(),
            });

            var restoreNames = _hiddenCols.Select(LabelOfColumn).ToList();
            panel.Children.Add(BuildChipGrid(restoreNames, (label, chip) =>
            {
                var key = _hiddenCols.FirstOrDefault(k => LabelOfColumn(k) == label);
                if (key is null) return;

                chip.IsEnabled = false;
                _hiddenCols.Remove(key);

                if (_sheet is not null) ClassQuant.RecalcAll(_sheet.Students, _sheet.Columns);
                RenderTable();
                UpdateSummary();
                _ = PersistOrderAsync();
                ShowInfo(InfoBarSeverity.Success, Loc.T("sheet.addColumn.restored", label));
            }));
        }

        // 校验提示：平时不占位置，出错才显示
        var error = new TextBlock
        {
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = Alert(),
        };
        panel.Children.Add(error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        var ok = new Button { Content = Loc.T("sheet.addColumn.ok") };
        ok.Click += async (_, _) =>
        {
            if (_sheet is null) return;

            var label = box.Text.Trim();

            // ★ 校验不过**不关面板**：提示一行红字，填过的内容原样留着
            if (label.Length == 0)
            {
                error.Text = Loc.T("sheet.addColumn.empty");
                error.Visibility = Visibility.Visible;
                box.Focus(FocusState.Programmatic);
                return;
            }

            if (_sheet.Columns.Any(c => ClassQuant.ColumnLabel(c) == label))
            {
                error.Text = Loc.T("sheet.addColumn.dup");
                error.Visibility = Visibility.Visible;
                box.Focus(FocusState.Programmatic);
                return;
            }

            _sheet.AddCustomColumn(label, label.StartsWith("*", StringComparison.Ordinal));
            _colOrder = _sheet.ColumnKeys();
            ClassQuant.RecalcAll(_sheet.Students, _sheet.Columns);
            MarkDirty();
            RenderTable();
            await PersistOrderAsync();

            CloseAdvanced();
        };

        var cancel = new Button { Content = Loc.T("common.cancel") };
        cancel.Click += (_, _) => CloseAdvanced();

        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        // 一展开就把光标放进输入框，可以直接打字
        panel.Loaded += (_, _) => box.Focus(FocusState.Programmatic);

        return panel;
    }

    /// <summary>把一串名字排成若干行的点选按钮（每行 3 个）。</summary>
    private static Grid BuildChipGrid(IReadOnlyList<string> items, Action<string, Button> onClick)
    {
        const int columns = 3;
        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };

        for (var i = 0; i < columns; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        var rows = (items.Count + columns - 1) / columns;
        for (var i = 0; i < rows; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (var i = 0; i < items.Count; i++)
        {
            var name = items[i];
            var chip = new Button
            {
                Content = name,
                FontSize = 12,
                Padding = new Thickness(6, 4, 6, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            chip.Click += (_, _) => onClick(name, chip);

            Grid.SetRow(chip, i / columns);
            Grid.SetColumn(chip, i % columns);
            grid.Children.Add(chip);
        }

        return grid;
    }

    /// <summary>
    /// 点列头弹出的操作选择。任何一列都能改名和删除（只有操作列除外）：
    ///  · 自定义列：改名会真的改这一列的标签（因此也决定它是计分列还是文本列）；
    ///  · 固定列与总分 / 排名：只改**显示名**，数据键（no/name/dorm/daily）一律不动，
    ///    所以历史数据与服务器上的 Excel 都不受影响；
    ///  · 删除：自定义列连数据一起删；固定列与总分 / 排名只是隐藏，随时能恢复。
    /// </summary>
    private async Task OpenColumnMenuAsync(string columnKey)
    {
        if (_columnDialogOpen) return;
        _columnDialogOpen = true;
        try
        {
            await OpenColumnMenuCoreAsync(columnKey);
        }
        finally
        {
            _columnDialogOpen = false;
        }
    }

    private async Task OpenColumnMenuCoreAsync(string columnKey)
    {
        var col = FindColumn(columnKey);
        var isCustom = col is not null;
        var name = LabelOfColumn(columnKey);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "列「" + name + "」",
            Content = isCustom
                ? "可以改名，或者删除这一列（删除会同时清掉所有学生在该列的数据）。"
                : "改名只影响显示：数据本身不变。"
                  + "删除只是不再显示，学生数据仍然保留，随时能在「添加自定义列…」里恢复。",
            PrimaryButtonText = "重命名",
            SecondaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        var result = await dialog.ShowAsync();

        if (result == ContentDialogResult.Primary)
        {
            await RenameColumnAsync(columnKey, name, isCustom);
            return;
        }

        if (result == ContentDialogResult.Secondary)
        {
            await DeleteColumnAsync(columnKey, name, isCustom);
        }
    }

    /// <summary>
    /// 改列名。
    /// ★ 固定列（学号 / 姓名 / 宿舍 / 日常）只改**显示名**（存进 prefs 的 col_labels），
    ///   数据的键一律不动 —— 否则历史数据和服务器上的表格文件会全部对不上。
    /// </summary>
    private async Task RenameColumnAsync(string columnKey, string name, bool isCustom)
    {
        var box = new TextBox
        {
            Header = "新列名",
            Text = name,
            MaxLength = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "重命名列",
            Content = box,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var newName = box.Text.Trim();
        if (newName.Length == 0 || newName == name) return;

        if (isCustom)
        {
            _sheet?.RenameCustomColumn(columnKey, newName);
            ClassQuant.RecalcAll(_sheet!.Students, _sheet.Columns);
            MarkDirty();
            RenderTable();
            await PersistOrderAsync();
            return;
        }

        _colLabels[columnKey] = newName;
        MarkDirty();
        RenderTable();
        await PersistOrderAsync();
        ShowInfo(InfoBarSeverity.Success, "已把这一列改名为「" + newName + "」，数据不受影响。");
    }

    /// <summary>列头右上角小叉：确认后删除这一列（外面套一层闸，避免同时弹两个对话框）。</summary>
    private async Task DeleteColumnFromHeaderAsync(string columnKey)
    {
        // ★ 学生端不能删列：常量列（学号/姓名/宿舍/日常/缘由）与考核项都不该由学生动
        //   （列头的小叉在学生端根本不生成，这里再挡一道）
        if (StudentMode) return;

        if (_columnDialogOpen) return;
        _columnDialogOpen = true;
        try
        {
            await DeleteColumnAsync(columnKey, LabelOfColumn(columnKey),
                                    FindColumn(columnKey) is not null);
        }
        finally
        {
            _columnDialogOpen = false;
        }
    }

    /// <summary>删除一列。自定义列连数据一起删；固定列 / 总分 / 排名只做隐藏。</summary>
    private async Task DeleteColumnAsync(string columnKey, string name, bool isCustom)
    {
        if (_sheet is null) return;

        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "删除列",
            Content = isCustom
                ? "确定删除列「" + name + "」吗？该列在所有学生上的数据都会一起删除，此操作不可撤销。"
                : "确定删除列「" + name + "」吗？它只是不再显示，数据会保留，之后可以恢复。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        if (isCustom)
        {
            _sheet.RemoveCustomColumn(columnKey);
            _colOrder = _sheet.ColumnKeys();
            ClassQuant.RecalcAll(_sheet.Students, _sheet.Columns);
        }
        else if (!_hiddenCols.Contains(columnKey))
        {
            _hiddenCols.Add(columnKey);
        }

        MarkDirty();
        RenderTable();
        await PersistOrderAsync();

        ShowInfo(InfoBarSeverity.Success, isCustom
            ? "已删除列「" + name + "」。"
            : "已删除列「" + name + "」：数据保留，可在「添加自定义列…」里点一下恢复。");
    }

    /// <summary>
    /// 列的显示名：用户改过名就用改过的，否则用默认的。
    /// ★ 只影响显示。数据键（no/name/dorm/daily）永远不变。
    /// </summary>
    private string DisplayLabel(string key, string fallback) =>
        _colLabels.TryGetValue(key, out var custom) && custom.Length > 0 ? custom : fallback;

    /// <summary>读"列 key → 自定义列名"（prefs 里的 JSON 对象）</summary>
    private static Dictionary<string, string> ReadLabelMap(JsonNode? node)
    {
        var map = new Dictionary<string, string>();
        if (node is not JsonObject obj) return map;

        foreach (var pair in obj)
        {
            var text = QuantSheet.AsString(pair.Value).Trim();
            if (pair.Key.Length > 0 && text.Length > 0) map[pair.Key] = text;
        }
        return map;
    }

    /// <summary>任意列 key → 显示名（固定列 / 自定义列 / 总分排名 / 操作）</summary>
    private string LabelOfColumn(string key)
    {
        // 改过名的以改过的为准（固定列也能改名，见 RenameColumnAsync）
        if (_colLabels.TryGetValue(key, out var renamed) && renamed.Length > 0) return renamed;

        foreach (var c in ClassQuant.FixedColumns)
        {
            if (c.Key == key) return c.Label;
        }
        foreach (var c in ClassQuant.AutoColumns)
        {
            if (c.Key == key) return c.Label;
        }
        if (_sheet is not null)
        {
            foreach (var col in _sheet.Columns)
            {
                if (ClassQuant.ColumnKey(col) == key) return ClassQuant.ColumnLabel(col);
            }
        }
        return key;
    }

    private async Task PersistOrderAsync()
    {
        if (_store is null) return;
        try
        {
            // ★★ 值没变就一个请求都不发（2026-10-15 修：用户报"从托盘退出要等很久"）。
            //    这里原来是**无条件五个 POST**，而 <see cref="SheetSession.FlushAsync"/>
            //    在**每一次**保存里都会调到它（含退出前那一次强制保存）——
            //    于是"顺序根本没动过"的那些保存也白发五个网络往返。
            //    改成先比签名：绝大多数调用只剩一次字符串比较。
            var signature = OrderSignature();
            if (signature == _orderSignature) return;

            _orderSignature = signature;

            await _store.SavePreferenceAsync(ClassSheetStore.KeyColOrder, _colOrder);
            await _store.SavePreferenceAsync(ClassSheetStore.KeyRowOrder, _rowOrder);
            // 整表列顺序（拖动表头改的就是这个）
            await _store.SavePreferenceAsync(ClassSheetStore.KeyViewOrder, _viewOrder);
            // 被删掉的列
            await _store.SavePreferenceAsync(ClassSheetStore.KeyHiddenCols, _hiddenCols);
            // 改过名的列
            await _store.SavePreferenceAsync(ClassSheetStore.KeyColLabels, _colLabels);
        }
        catch
        {
            // ★ 失败要把签名退回去：否则"这一次没推上去"会被记成"已推过"，
            //   下一次又被"值没变"挡掉 —— 顺序就永远上不了服务器
            //   （本机有缓存，界面上还看不出来）。
            _orderSignature = null;
        }
    }

    /// <summary>
    /// 把"列顺序 + 行顺序 + 整表列顺序 + 隐藏列 + 改名"拼成一个可比较的签名
    /// （只给 <see cref="PersistOrderAsync"/> 的"变没变"判断用）。
    /// ★ 改名的字典要**按 key 排序**再拼：字典的枚举顺序不保证稳定，
    ///   直接拼会得到"内容一样、签名不一样"的假阳性，白白多发一轮请求。
    /// </summary>
    private string OrderSignature()
    {
        var labels = string.Join(",",
            _colLabels.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                      .Select(pair => pair.Key + "=" + pair.Value));

        return string.Join("|",
            string.Join(",", _colOrder),
            string.Join(",", _rowOrder),
            string.Join(",", _viewOrder),
            string.Join(",", _hiddenCols),
            labels);
    }

    // ============================================================
    //  选班
    // ============================================================
    // ============================================================
    //  导入 / 导出
    // ============================================================
    /// <summary>
    /// 「选择文件…」：走系统文件选择器挑一个名单文件。
    ///
    /// ★ 这一步为什么保留成按钮：系统文件选择器**必须由用户主动点**才会打开，
    ///   悬停展开的面板里没法自动弹它 —— 所以窗口里既列自动扫到的文件，也给一个手动入口。
    /// </summary>
    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (_sheet is null) return;

        try
        {
            var picker = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Shell.MainWindowHandle);
            picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            picker.FileTypeFilter.Add(".xlsx");
            picker.FileTypeFilter.Add(".docx");
            picker.FileTypeFilter.Add(".csv");
            picker.FileTypeFilter.Add(".txt");

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            await ImportFileAsync(file.Path, file.Name);
        }
        catch (Exception ex)
        {
            Warn(Loc.T("import.fail") + ex.Message);
        }
    }

    /// <summary>
    /// 从一个文件导入名单 —— "选择文件…"和扫描列表两条入口共用。
    ///
    /// ★ 确认那一步仍然要问：导入是**追加**到现有学生后面，误点一次就要手工删一堆行。
    /// </summary>
    private async Task ImportFileAsync(string path, string name)
    {
        if (_sheet is null || path.Length == 0) return;

        byte[] data;
        try
        {
            data = await File.ReadAllBytesAsync(path);
        }
        catch (Exception ex)
        {
            Warn(Loc.T("import.readFail") + ex.Message);
            return;
        }

        var rows = DocumentReader.ParseStudents(data, name);
        if (rows.Count == 0)
        {
            Warn(Loc.T("import.noRows"));
            return;
        }

        var preview = string.Join("\n", rows.Take(8).Select(r => "　" + r.Display));
        if (rows.Count > 8) preview += "\n　… 共 " + rows.Count + " 条";

        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("import.confirmTitle"),
            Content = new ScrollViewer
            {
                MaxHeight = 320,
                Content = new TextBlock
                {
                    Text = Loc.T("import.confirmBody") + "\n\n" + preview,
                    TextWrapping = TextWrapping.Wrap,
                },
            },
            PrimaryButtonText = Loc.T("import.do"),
            CloseButtonText = Loc.T("common.cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        foreach (var row in rows)
        {
            var student = _sheet.AddStudent();
            if (row.No.Length > 0) student["no"] = row.No;
            if (row.Name.Length > 0) student["name"] = row.Name;
        }

        ClassQuant.RecalcAll(_sheet.Students, _sheet.Columns);
        MarkDirty();
        RenderTable();
        UpdateSummary();

        ShowInfo(InfoBarSeverity.Success, Loc.T("import.done", rows.Count));

        // 导入完把面板收起：用户下一步就是去看表格
        CloseAdvanced();
    }

    // ============================================================
    //  DeepSeekAI（班级周报）—— 表格上方的按钮 → 悬浮窗
    // ------------------------------------------------------------
    //  ★ 它原来占着表格右边一列（320 宽，能收成 40 的竖条）。现在：
    //    表格上方那一排按钮里多了一个「DeepSeekAI」（学生端排「每日整理」旁边，
    //    老师端在同一排的「高定操作」面板里），点它打开悬浮窗 ——
    //    与「缘由记录 / 每日整理」共用 DetailPopup、同一套尺寸、同一圈边框。
    //    → 右边那一列取消，表格铺满整宽（列定义只剩一个 *，
    //      列宽由 RefitTable / FitToWidth 按新视口重算）。
    //
    //  ★ 为什么这块界面是"常驻元素"、不像那两块那样每次新建一个页面：
    //    这块界面上挂着对话历史、打字机动画、历史列表这些**有状态**的东西，
    //    全都由本页字段引用着。搬进悬浮窗时只是把它交给 DetailContent 显示
    //    （见 BuildReportPanel），关掉时收回来 —— 逻辑一行都不用改。
    // ============================================================

    /// <summary>当前显示在周报面板里的正文（空串 = 没有可保存的内容）。</summary>
    private string _reportText = "";

    /// <summary>周报面板是不是正显示在悬浮窗里。</summary>
    private bool ReportPanelShown => ReferenceEquals(DetailContent.Content, ReportPanel);

    /// <summary>
    /// 把 DeepSeekAI 面板交给悬浮窗显示（两个入口最终都走这里）。
    ///
    /// ★ 尺寸取 <see cref="PanelSize"/>：原来是写死的手机宽 320，
    ///   现在跟另外两块一样是"跟着窗口走的大窗口"；边框由那个窗口统一提供
    ///   （DetailPopup 外框那 2 像素的描边）。
    /// ★ 顺手补一次"滚到底"：元素不在可视树里时 ChangeView 是不生效的，
    ///   所以这里排队，等它真正显示出来再滚一次。
    ///
    /// ★★ 2026-10-15：未激活时整块换成"要激活才能用"（见 Services/Activation）——
    ///   老师端与学生端**两条入口都经过这里**，所以拦一处就够。
    ///   ★ 连"后台自动去生成一份周报"这件事也一并推后（见 StartReportIfActivated）：
    ///     不推的话，没激活的用户一打开软件就在白烧 AI 额度。
    /// </summary>
    private UIElement BuildReportPanel()
    {
        // ★ 之前因为"没激活"而推迟的那套后台活（定时器 + 今天那份），
        //   到这一刻补上 —— 用户激活完回来点一下就能看到内容，不用重启软件。
        StartReportIfActivated();

        try
        {
            var size = PanelSize();
            ReportPanel.Width = size.Width;
            ReportPanel.Height = size.Height;
            ReportPanel.Visibility = Visibility.Visible;

            // ★ 先把它从原来的父级摘下来：一个元素同一时刻只能有一个父级，
            //   它还挂在页面那棵树里时直接塞给 ContentPresenter 会抛
            //   "已经是别的元素的子级"。第一次打开时父级就是它停靠的那个 Grid；
            //   之后它要么已经在这个窗口里（父级不是 Panel，跳过），要么是游离的。
            if (ReportPanel.Parent is Panel oldParent) oldParent.Children.Remove(ReportPanel);

            DispatcherQueue.TryEnqueue(ScrollReportToEnd);
        }
        catch
        {
            // 尺寸算不出来也照样交给悬浮窗：最多是尺寸不理想
        }

        return ReportPanel;
    }

    /// <summary>
    /// 把 DeepSeekAI 面板从悬浮窗里收回来（内容与对话历史都留着）。
    /// ★ 三处会调它：页面构造时、关闭面板时、切到别的面板时。
    /// </summary>
    private void CollapseReportPanel()
    {
        try { ReportPanel.Visibility = Visibility.Collapsed; } catch { }
    }

    /// <summary>标题栏那个「收起」：把整个悬浮窗关掉（和点面板外面是一回事）。</summary>
    private void CloseReport_Click(object sender, RoutedEventArgs e) => CloseAdvanced();

    /// <summary>
    /// 复制周报（Astra）：把当前正文整段复制到剪贴板 ——
    /// 一键粘贴到家长群 / 给领导，不用再手动重打一遍。
    /// </summary>
    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = _reportText?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                ShowInfo(InfoBarSeverity.Warning, Loc.T("report.copyEmpty"));
                return;
            }

            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);

            ShowInfo(InfoBarSeverity.Success, Loc.T("report.copyDone"));
        }
        catch
        {
            ShowInfo(InfoBarSeverity.Warning, Loc.T("report.copyFailed"));
        }
    }

    /// <summary>
    /// 「开启新对话」：把当前这段收起来（它已经写在本机文件里了，在「对话历史」里还找得到），
    /// 换一段空白的重新开始。
    ///
    /// ★ 这是"新开一段"，不是"删除"：历史一条都不会少。
    /// ★ 为什么要打 ReportChatManual 这个标记：新对话一开始是**空的**，
    ///   没有标记的话，"稍后自动去拉今天那份周报"会把这张白纸换掉。
    /// </summary>
    private void NewChat_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StopReportTyping();

            // 当前这段不必特意保存：每来一条消息就已经落到本机文件里了（见 SaveChatSession）
            _state.ReportChat.Clear();
            _state.ReportChatClass = _className;
            _state.ReportChatId = "";
            _state.ReportChatAt = 0;
            _state.ReportChatDay = "";
            _state.ReportChatManual = true;

            _reportText = "";

            // 生成按钮切回可用：新对话想要今天那份周报，点它就行
            SetReportGenerating(false);
            ShowReportWelcome();

            try { ChatHistoryFlyout.Hide(); } catch { }
        }
        catch
        {
            // 开不出来不影响当前内容
        }
    }

    /// <summary>
    /// 空对话时的样子：DeepSeek 图标摆在聊天区**正中间**，下面一行小字说明能问什么。
    ///
    /// ★ 为什么单独做这么一块，而不是像以前那样摆一条"欢迎气泡"：
    ///   气泡是**左对齐**的（跟正常回答一样贴左边），新开一段空白对话时
    ///   屏幕上只有左下角孤零零一条，看着像是"内容没出来"。
    ///   图标摆到正中央，一眼就能看出"这是新对话，等着你问"。
    /// ★ 图标用的是**同一个头像元素**（放大到 72，见 ReportDeepSeekAvatar）：
    ///   图标文件路径、读不到的兜底"DS"方块都跟着复用，两处永远长一样。
    /// ★ 这块内容**不记进对话、也不落盘**：它是界面提示，不是聊天内容 ——
    ///   否则"刚开启新对话、还什么都没问"就会在「对话历史」里多出一条空记录。
    /// </summary>
    private void ShowReportWelcome()
    {
        try
        {
            ReportChatHost.Children.Clear();
            ReportWelcome.Children.Clear();

            // 头像原本是 26（气泡里那个尺寸），这里用 Viewbox 放大到 72
            ReportWelcome.Children.Add(new Viewbox
            {
                Width = 72,
                Height = 72,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = ReportDeepSeekAvatar(),
            });

            ReportWelcome.Children.Add(new TextBlock
            {
                Text = Loc.T("report.chatWelcome"),
                FontSize = 12.5,
                MaxWidth = 420,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                Opacity = 0.75,
                Foreground = new SolidColorBrush(TrimInk()),
            });

            ReportWelcome.Visibility = Visibility.Visible;
        }
        catch
        {
            // 画不出来无妨：最多是空对话时什么都不显示
        }
    }

    /// <summary>刷新标题栏上的日期时间。</summary>
    private void UpdateReportStamp()
    {
        try
        {
            ReportStampText.Text = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        }
        catch
        {
            // 无所谓
        }
    }

    // ============================================================
    //  周报设置：每天几点自动生成
    // ============================================================
    /// <summary>把设置控件同步成当前配置。</summary>
    private void LoadReportSettings()
    {
        try
        {
            var settings = _state.Settings;

            ReportAutoSwitch.IsOn = settings.AutoReportEnabled;

            if (TimeSpan.TryParse(settings.AutoReportTime, out var time))
            {
                ReportTimePicker.SelectedTime = time;
            }
        }
        catch
        {
            // 同步失败不影响生成
        }
    }

    private void ReportAuto_Toggled(object sender, RoutedEventArgs e)
    {
        try
        {
            _state.Settings.AutoReportEnabled = ReportAutoSwitch.IsOn;
            _state.Settings.Save();
        }
        catch
        {
            // 存不下也不影响本次使用
        }
    }

    private void ReportTime_Changed(TimePicker sender, TimePickerSelectedValueChangedEventArgs args)
    {
        try
        {
            var picked = sender.SelectedTime;
            if (picked is null) return;

            // 存成 HH:mm —— 服务端和本地都按这个格式解析
            _state.Settings.AutoReportTime = picked.Value.ToString(@"hh\:mm");
            _state.Settings.Save();
        }
        catch
        {
            // 同上
        }
    }

    /// <summary>每分钟检查一次的定时器（只在页面活着时跑）。</summary>
    private DispatcherQueueTimer? _reportTimer;

    /// <summary>AI 那套后台活（定时器 + 今天那份）是不是已经起过了 —— 起过一次就别再来一遍。</summary>
    private bool _reportStarted;

    /// <summary>
    /// 起 AI 那套后台活（**只有已激活时才起**）。
    ///
    /// ★★ 2026-10-15 新增，理由有两条：
    ///   ① 未激活时那块界面是锁着的（见 BuildReportPanel），
    ///      后台却还在"每分钟盯着 + 自动生成"——等于白烧 DeepSeek 额度；
    ///   ② 用户只要激活了，回到表格页、点一下「DeepSeekAI」就该看到今天那份
    ///      （这一处会把它补上，不用重启软件）。
    /// ★ 两个调用点：页面构造（已激活就直接起）、打开 AI 面板时（没激活时那次被跳过，这里补）。
    /// </summary>
    private void StartReportIfActivated()
    {
        if (_reportStarted) return;
        if (!Activation.IsOn) return;

        _reportStarted = true;

        StartReportTimer();
        _ = LoadOrGenerateReportAsync();
    }

    /// <summary>
    /// 起一个每分钟的定时器：到点且**今天还没生成**时才生成。
    ///
    /// ★ 为什么交给 LoadOrGenerateReportAsync 而不是自己判断：
    ///   它已经带了"今天有就直接显示、不重复消耗额度"的逻辑，
    ///   这里只要负责"到点叫醒它"，两处判断不会打架。
    /// ★ 页面卸载要停掉（见 OnUnloaded），否则定时器会一直攥着这个页面。
    /// </summary>
    private void StartReportTimer()
    {
        try
        {
            _reportTimer = DispatcherQueue.CreateTimer();
            _reportTimer.Interval = TimeSpan.FromMinutes(1);

            _reportTimer.Tick += async (_, _) =>
            {
                if (!_state.Settings.AutoReportEnabled) return;
                if (_reportBusy) return;

                if (!TimeSpan.TryParse(_state.Settings.AutoReportTime, out var target)) return;
                if (DateTime.Now.TimeOfDay < target) return;   // 还没到点

                await LoadOrGenerateReportAsync();
            };

            _reportTimer.Start();
        }
        catch
        {
            // 定时器起不来也没关系：打开页面时的自动生成照样能用
        }
    }

    private void StopReportTimer()
    {
        try
        {
            _reportTimer?.Stop();
            _reportTimer = null;
        }
        catch
        {
            // 停不掉不影响退出
        }
    }

    // ★ 周报的"事实清单"和"本地兜底版本"现在都由 Services/ReportFacts 提供。
    //   原因：定时生成是在**页面之外**跑的（见 ReportScheduler），
    //   两处必须用同一套数据与同一套段落结构，否则同一天生成的两份会不一样。

    // ============================================================
    //  周报排版：把文字按【】分段，段落之间插真表格
    // ============================================================
    /// <summary>
    /// 渲染一份周报到右侧面板。
    ///
    /// ★ 布局是"文字 + 表格"交替：总述之后跟一张**总分前五**，
    ///   需要关注之后跟一张**需要关注名单**。表格是拿本班真实数据现算的，
    ///   不经过模型 —— 模型只负责组织那几段话。
    /// ★ 这样即使模型发挥不稳定，数字也永远是对的。
    /// </summary>
    /// <summary>
    /// 把一份周报**直接**摆出来 —— 它成为对话里的一条 DeepSeek 消息，不打字。
    /// ★ 用在"内容本来就在"的场景：打开页面读今天那份、翻历史周报。
    ///   "刚生成"的那份走 RenderReportTyping（逐字）。
    /// </summary>
    private void RenderReport(string text)
    {
        StopReportTyping();

        try
        {
            _reportText = text;

            // 这是一次"整篇显示"：从这条开始重新算一段对话
            // ★ 原来那一段不会丢：每来一条消息就已经写进本机文件了（见 SaveChatSession），
            //   在「对话历史」里还找得到 —— 这里只是把"当前这一段"换成新的。
            ReportChatHost.Children.Clear();
            _state.ReportChat.Clear();
            _state.ReportChatClass = _className;
            _state.ReportChatId = "";
            _state.ReportChatDay = "";
            _state.ReportChatManual = false;      // 有内容了，不再算"刚开的白纸"

            if (text.Length == 0)
            {
                // 没有正文可摆（例如还没有学生数据）→ 只给一句欢迎语（不入档）
                ShowReportWelcome();
                SetReportGenerating(false);
                return;
            }

            _state.ReportChatDay = DayStamp();     // 这一条就是今天那份周报
            AppendReportMessage(new ReportChatMessage { Text = text, IsReport = true }, typing: false);
            SetReportGenerating(false);
        }
        catch
        {
            SetReportGenerating(false);
        }
    }

    /// <summary>把正文按【小标题】切成若干段（没有标记就整段当一个无标题段落）。</summary>
    private static List<(string Title, string Body)> SplitSections(string text)
    {
        var list = new List<(string, string)>();

        var matches = System.Text.RegularExpressions.Regex.Matches(text, @"【([^】]{1,16})】");

        if (matches.Count == 0)
        {
            list.Add(("", text.Trim()));
            return list;
        }

        for (var i = 0; i < matches.Count; i++)
        {
            var title = matches[i].Groups[1].Value;
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : text.Length;

            list.Add((title, text.Substring(start, end - start).Trim()));
        }

        return list;
    }

    private TextBlock ReportHeading(string title) => new()
    {
        Text = title.Length > 0 ? title : Loc.T("report.title"),
        FontSize = 13,
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(TrimInk()),
    };

    private TextBlock ReportParagraph(string body) => new()
    {
        Text = body,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 19,
        Foreground = new SolidColorBrush(TrimInk()),
    };

    private TextBlock ReportHint(string text) => new()
    {
        Text = text,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 19,
        Foreground = new SolidColorBrush(TrimInk()),
    };

    /// <summary>一张三列小表：姓名 / 总分 / 排名。</summary>
    private UIElement BuildReportTable(string caption, List<ReportFacts.Row> rows)
    {
        var host = new StackPanel { Spacing = 3 };

        host.Children.Add(new TextBlock
        {
            Text = caption,
            FontSize = 11,
            Foreground = new SolidColorBrush(TrimInk()),
        });

        host.Children.Add(ReportTableRow(
            Loc.T("report.col.name"), Loc.T("report.col.total"), Loc.T("report.col.rank"), head: true));

        foreach (var row in rows)
        {
            host.Children.Add(ReportTableRow(
                row.Name.Length > 0 ? row.Name : "—",
                FormatNumber(row.Total),
                row.Rank > 0 ? row.Rank.ToString() : "—",
                head: false));
        }

        return host;
    }

    /// <summary>表格里的一行。列宽用同一组常量，表头与数据行才对得齐。</summary>
    private UIElement ReportTableRow(string name, string total, string rank, bool head)
    {
        var grid = new Grid { ColumnSpacing = 6, Padding = new Thickness(0, 1, 0, 1) };

        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });

        var brush = new SolidColorBrush(TrimInk());

        void Add(string text, int column, bool right)
        {
            var block = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                Foreground = brush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            if (head) block.Opacity = 0.75;
            if (right) block.TextAlignment = TextAlignment.Right;

            Grid.SetColumn(block, column);
            grid.Children.Add(block);
        }

        Add(name, 0, false);
        Add(total, 1, true);
        Add(rank, 2, true);

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = new SolidColorBrush(TrimLine()),
            Child = grid,
        };
    }

    /// <summary>正在生成周报（走 /report/generate），避免重复触发。</summary>
    private bool _reportBusy;

    // ============================================================
    //  打字机：新内容逐字显示，而不是"啪"地一整段出现
    // ============================================================
    /// <summary>驱动逐字显示的定时器；null = 当前没有在打字。</summary>
    private DispatcherQueueTimer? _reportTyper;

    /// <summary>
    /// 这次打字剩下的"步骤"。每个步骤返回 true 表示这一步已经做完，
    /// 定时器再去取下一步 —— 于是"逐字打一段 → 插入表格 → 再打下一段"
    /// 这种顺序能自然表达出来。
    /// </summary>
    private readonly Queue<Func<bool>> _reportSteps = new();

    /// <summary>每个 tick 追加几个字：16ms 一次、每次 3 个字，约每秒 180 字。</summary>
    private const int ReportTypeCharsPerTick = 3;

    /// <summary>
    /// true = "立即显示"模式：同一套步骤一次跑完，不做逐字。
    /// ★ 这样"翻历史周报"和"打字机"能共用同一份排版代码。
    /// </summary>
    private bool _typingFast;

    /// <summary>
    /// 气泡最大宽度。
    ///
    /// ★ 原来是写死的 232 —— 那会儿这块界面只有 320 宽（手机尺寸的右列），
    ///   气泡顶满就贴到边了。现在它在悬浮窗里显示、宽度跟着窗口走，
    ///   所以按当前面板宽度取一个"读起来舒服"的比例：
    ///   太窄了对话来回折行，太宽了一行字太长也不好读 —— 夹在 240 ~ 760 之间。
    /// </summary>
    private double ReportBubbleMaxWidth
    {
        get
        {
            var width = ReportPanel.Width;

            // 还没显示过（Width 未设 = NaN）：按大窗口的常见宽度算一个合理的值
            if (double.IsNaN(width) || width <= 0) width = 720;

            return Math.Clamp(width * 0.62, 240, 760);
        }
    }

    /// <summary>正在等 DeepSeek 回复（避免连发）。</summary>
    private bool _reportChatBusy;

    /// <summary>"正在思考…"那个占位气泡，回复到了就摘掉。</summary>
    private FrameworkElement? _reportThinking;

    /// <summary>DeepSeek 的品牌蓝（和官网那个蓝一致）。</summary>
    private static readonly Color ReportBrandBlue = Color.FromArgb(0xFF, 0x4D, 0x6B, 0xFE);

    /// <summary>
    /// 点标题栏那个刷新图标：**手动生成**一份新周报。
    /// ★ 自动生成一天只跑一次（免得白烧 AI 额度），想立刻要一份新的就点这里 ——
    ///   每次点击都会真的重新生成并存一份新的历史。
    /// </summary>
    private async void ReportGenerate_Click(object sender, RoutedEventArgs e)
    {
        if (_reportBusy) return;

        // ★ 这个按钮在这个面板里，点得到它就说明窗口是开着的 ——
        //   不需要再"展开一下"（那套机制随右列一起删掉了）。
        await GenerateAndSaveAsync(auto: false);
    }

    /// <summary>
    /// 同步"生成"按钮的可用状态与提示文字：
    /// 生成中 → 禁用 + 「正在生成，请稍候…」；其余 → 按有没有内容显示
    /// 「生成周报」或「重新生成」（按钮现在只有图标，文字放在 ToolTip 里）。
    /// </summary>
    private void SetReportGenerating(bool busy)
    {
        try
        {
            // ★ 两种情况下都不许"解除生成中状态"：
            //   ① 生成流程本身还没走完（_reportBusy）；
            //   ② 打字机还在逐字显示 —— 这时按钮必须一直禁用，
            //      否则老师会在字还没打完时又点一次，白烧一次 AI 额度。
            //   字打完的那一刻，TickReportTyping 会主动把按钮放开。
            if (!busy && (_reportBusy || _reportTyper is not null)) return;

            ReportGenerateButton.IsEnabled = !busy;

            var tip = busy
                ? Loc.T("report.generating")
                : Loc.T(_reportText.Length > 0 ? "report.regenerate" : "report.generate");

            ToolTipService.SetToolTip(ReportGenerateButton, tip);
        }
        catch
        {
            // 按钮状态出问题不影响生成本身
        }
    }

    // ============================================================
    //  对话：老师问、DeepSeek 答（老师在右、DeepSeek 在左）
    // ============================================================

    /// <summary>
    /// 输入框里按 Enter = 发送。
    ///
    /// ★ 为什么能一行代码就搞定：输入框设了 AcceptsReturn="False"（单行），
    ///   TextBox 自己不会拿 Enter 去插入换行 —— 否则会变成
    ///   "它先把换行插进去、我们的处理才轮到"，表现就是换了一行还发出去。
    /// ★ 长文本不用怕：TextWrapping="Wrap" 会让它在框里自动折行显示，
    ///   只是不产生换行符，Enter 永远等于发送。
    /// </summary>
    private void ReportInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;

        e.Handled = true;
        _ = SendReportChatAsync();
    }

    private void ReportSend_Click(object sender, RoutedEventArgs e) => _ = SendReportChatAsync();

    /// <summary>
    /// 把输入框里的问题发给 DeepSeek，回复作为一条新消息接在下面。
    /// ★ 会话历史与班级数据一起发上去（见 /report/chat），
    ///   所以它能答"这周谁退步最多"这种需要数据的问题。
    /// </summary>
    private async Task SendReportChatAsync()
    {
        if (_reportChatBusy) return;

        var question = (ReportInput.Text ?? "").Trim();
        if (question.Length == 0) return;

        // 先把老师这条摆上去、输入框清空 —— 点发送要立刻有反应
        ReportInput.Text = "";

        AppendReportMessage(new ReportChatMessage { FromUser = true, Text = question }, typing: false);
        ScrollReportToEnd();

        _reportChatBusy = true;
        SetReportSending(true);

        try
        {
            var payload = new JsonObject
            {
                ["className"] = _className,
                ["facts"] = ReportFacts.Build(_sheet),
                ["messages"] = BuildReportChatHistory(),
            };

            ShowReportThinking();

            var result = await _state.Auth.PostAsync("/api/v2/report/chat", payload);

            var reply = result.Body?["text"] is { } node ? QuantSheet.AsString(node) : "";

            if (reply.Length == 0)
            {
                var why = result.Message.Length > 0 ? result.Message : ("HTTP " + result.Status);
                Warn(Loc.T("report.chatFailed", why));
                return;
            }

            HideReportThinking();

            AppendReportMessage(new ReportChatMessage { Text = reply }, typing: true);
            StartReportTyper();
        }
        catch (Exception ex)
        {
            Warn(Loc.T("report.chatFailed", ex.Message));
        }
        finally
        {
            HideReportThinking();
            _reportChatBusy = false;
            SetReportSending(false);
        }
    }

    /// <summary>发送中的界面状态（只锁发送按钮；输入框留着，老师可以先接着打字）。</summary>
    private void SetReportSending(bool busy)
    {
        try
        {
            ReportSendButton.IsEnabled = !busy;
        }
        catch
        {
            // 无所谓
        }
    }

    /// <summary>把对话整理成 /report/chat 要的 messages 数组（只含 user / assistant）。</summary>
    private JsonArray BuildReportChatHistory()
    {
        var array = new JsonArray();

        foreach (var message in _state.ReportChat)
        {
            if (message.Text.Length == 0) continue;

            array.Add(new JsonObject
            {
                ["role"] = message.FromUser ? "user" : "assistant",
                ["content"] = message.Text,
            });
        }

        return array;
    }

    /// <summary>
    /// 往对话里**追加**一条消息：记进全局状态（切页面不丢）+ 画出气泡。
    /// ★ typing = true 时逐字显示（只对 DeepSeek 的消息有意义）；
    ///   调用方负责 StartReportTyper()，因为"打完"是个异步过程。
    /// </summary>
    private void AppendReportMessage(ReportChatMessage message, bool typing)
    {
        RememberReportChat(message);

        var (_, content) = AppendReportBubble(message);

        // 老师：蓝底白字，一句话直接摆上
        if (message.FromUser)
        {
            content.Children.Add(ReportBubbleText(message.Text, fromUser: true));
            return;
        }

        var rows = ReportFacts.OrderedStudents(_sheet);

        if (message.IsReport)
        {
            if (typing)
            {
                _typingFast = false;
                EnqueueReportSteps(content, message.Text, rows, withTables: true);
            }
            else
            {
                _typingFast = true;
                EnqueueReportSteps(content, message.Text, rows, withTables: true);
                DrainReportSteps();
                _typingFast = false;
            }

            return;
        }

        // 普通聊天回复
        if (typing)
        {
            _typingFast = false;
            EnqueuePlainSteps(content, message.Text);
        }
        else
        {
            content.Children.Add(ReportParagraph(message.Text));
        }
    }

    /// <summary>
    /// 画一个气泡，返回 (整块、气泡内部容器)。
    /// ★ 逐字显示是往**内部容器**里追加，所以连它一起返回。
    /// </summary>
    private (FrameworkElement Root, StackPanel Content) AppendReportBubble(ReportChatMessage message)
    {
        var content = new StackPanel { Spacing = 6 };

        var bubble = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 8, 10, 8),
            MaxWidth = ReportBubbleMaxWidth,
            Background = new SolidColorBrush(message.FromUser ? ReportBrandBlue : ReportAiBubbleFill()),
            BorderBrush = new SolidColorBrush(TrimLine()),
            BorderThickness = message.FromUser ? new Thickness(0) : new Thickness(1),
            Child = content,
        };

        FrameworkElement root;

        if (message.FromUser)
        {
            // 老师：只有气泡，整体贴右
            bubble.HorizontalAlignment = HorizontalAlignment.Right;
            root = bubble;
        }
        else
        {
            // DeepSeek：左边一个头像 + 气泡
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Left,
            };

            row.Children.Add(ReportDeepSeekAvatar());
            row.Children.Add(bubble);

            root = row;
        }

        // ★ 有真内容了：把"空对话"那块居中占位收起来（见 ShowReportWelcome）。
        //   所有气泡都从这里出去，所以挂在这一处就够了。
        try { ReportWelcome.Visibility = Visibility.Collapsed; } catch { }

        ReportChatHost.Children.Add(root);
        ScrollReportToEnd();

        return (root, content);
    }

    /// <summary>
    /// DeepSeek 的头像：用 Assets/deepseek.ico。
    /// ★ 为什么按**绝对路径**读、不用 ms-appx:///：
    ///   这个 ico 是随程序一起复制的普通文件（见 csproj 的 Content），
    ///   真实路径在任何打包方式下都成立 —— 和设置页、托盘图标是同一支读法。
    /// ★ 万一文件没被复制过去（比如换了台机器手动拷），退回品牌蓝的 "DS" 方块，
    ///   保证任何情况下都还有个头像，而不是一块空白。
    /// </summary>
    /// <summary>
    /// 把两处「DeepSeekAI」按钮左边的图标换成**真的 DeepSeek 图标**（assets\deepseek.ico）。
    ///
    /// ★ 为什么：这个按钮叫 DeepSeekAI，左边却挂着一个通用的"气泡"符号 ——
    ///   用户看不出它跟 DeepSeek 有什么关系（对话气泡上那个头像才是真图标）。
    ///   两处按钮用**同一个文件、同一支读法**（见 ReportDeepSeekAvatar / ReportIconSource），
    ///   所以"对话里的 DeepSeek"和"按钮上的 DeepSeek"永远是同一个图案。
    ///
    /// ★ 读不到文件（换机器手动拷漏了）→ 什么都不做：XAML 里那个气泡符号默认就是显示的，
    ///   等于退回改造前的样子。绝不能因为一个图标让工具条出问题。
    /// </summary>
    private void InitAiIcons()
    {
        try
        {
            // ★ 写成 `is not ImageSource icon`：icon 就是**非空**的 ImageSource，
            //   下面两处用起来编译器也不会再提示"可能传 null"。
            if (ReportIconSource("deepseek.ico") is not ImageSource icon) return;

            // ★ 老师端那一处现在是「高定操作」**自绘列表**里的 DeepSeekAI 一行：
            //   那一行的图标位是一个 Grid，里面并放着 Image（真图标）与 SymbolIcon（兜底）——
            //   与下面学生端那个按钮**用的是同一段逻辑**（UseIcon：有图标就显示图片、
            //   图片解不出来就退回符号），读不到文件时保持 XAML 里那个气泡符号。
            UseIcon(AdvancedAiIcon, AdvancedAiIconFallback, icon);

            UseIcon(StudentAiIcon, StudentAiIconFallback, icon);
        }
        catch
        {
            // 图标只是装饰：设不上就继续用气泡符号，按钮的功能一点不受影响
        }
    }

    /// <summary>
    /// 把某个位置的图标换成图片，并留好后路：**图片解不出来就退回符号图标**。
    ///
    /// ★ 兜底为什么挂在 ImageFailed 上、而不是只看"文件在不在"：
    ///   ico 能不能解出来跟系统解码器有关，解不出来时 Image 会静默地留一块空白
    ///   —— 那时按钮左边就是一个洞。挂上这个事件才能真正确保"永远有图标"。
    /// </summary>
    private static void UseIcon(Image image, SymbolIcon fallback, ImageSource source)
    {
        image.Source = source;
        image.Visibility = Visibility.Visible;
        fallback.Visibility = Visibility.Collapsed;

        image.ImageFailed += (_, _) =>
        {
            image.Visibility = Visibility.Collapsed;
            fallback.Visibility = Visibility.Visible;
        };
    }

    private static UIElement ReportDeepSeekAvatar()
    {
        var source = ReportIconSource("deepseek.ico");

        if (source is null)
        {
            return new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(ReportBrandBlue),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = "DS",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
        }

        return new Image
        {
            Source = source,
            Width = 26,
            Height = 26,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Top,
        };
    }

    /// <summary>
    /// 按绝对路径取 assets 下的图标 —— 与设置页（SettingsPage.TrayIcon）、
    /// 托盘菜单用的是同一支读法，行为确定。
    /// </summary>
    private static ImageSource? ReportIconSource(string fileName)
    {
        try
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "assets", fileName);

            return System.IO.File.Exists(path)
                ? new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path))
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>DeepSeek 气泡的底色：浅色主题给浅灰，深色主题给深灰。</summary>
    private Color ReportAiBubbleFill() => TrimIsDark
        ? Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B)
        : Color.FromArgb(0xFF, 0xF2, 0xF3, 0xF5);

    /// <summary>气泡里的文字（老师那条是蓝底白字，DeepSeek 那条跟着主题走）。</summary>
    private TextBlock ReportBubbleText(string text, bool fromUser) => new()
    {
        Text = text,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 19,
        Foreground = new SolidColorBrush(fromUser ? Microsoft.UI.Colors.White : TrimInk()),
    };

    /// <summary>写进全局的对话记录（换班就整段清空；只留最近 40 条），并**落到本机**。</summary>
    private void RememberReportChat(ReportChatMessage message)
    {
        try
        {
            if (_state.ReportChatClass != _className)
            {
                _state.ReportChat.Clear();
                _state.ReportChatClass = _className;
                _state.ReportChatId = "";
            }

            // 这段对话还没有标识（刚开、刚换班、刚重新生成）→ 起一段新的
            if (_state.ReportChatId.Length == 0) BeginChatSession();

            _state.ReportChat.Add(message);

            while (_state.ReportChat.Count > ChatHistory.MaxMessages) _state.ReportChat.RemoveAt(0);

            // ★ 每来一条消息就写一次服务器：这样"聊到一半关掉软件"也不丢，
            //   换一台电脑打开也接着这一段的后面继续（见 Services/ChatHistory）。
            SaveChatSession();
        }
        catch
        {
            // 记不住也不该影响界面
        }
    }

    /// <summary>
    /// 起一段新对话：换一个标识、记下开始时间。
    /// ★ 标识与时间存在**全局状态**里（不是页面字段）：页面切走重建后，
    ///   接着聊的还得是同一段 —— 否则对话历史里会碎成一堆半句话。
    /// </summary>
    private void BeginChatSession()
    {
        _state.ReportChatId = Guid.NewGuid().ToString("N");
        _state.ReportChatAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    /// <summary>
    /// 把当前这段对话写到**服务器**（按账号存，见 Services/ChatHistory 与服务器 app/chats.py）。
    ///
    /// ★ 班级名用 ReportChatClass 而不是 _className：构造早期 _className 还只是一个
    ///   **默认名**，拿它存会把对话挂到错误的班级下面。
    /// ★ fire-and-forget：界面上这条消息已经显示出来了，绝不能让老师等一个网络往返
    ///   （写失败也不影响聊天本身，只是这一段没留在历史里）。
    /// </summary>
    private void SaveChatSession()
    {
        try
        {
            // ★ 等真实班级名到手再写：构造早期那个默认名会把聊天挂到别的班下面。
            if (!_classNameReady) return;

            var className = ChatClassOf();
            if (className.Length == 0) return;

            var messages = _state.ReportChat.Select(m => new ChatHistory.Message
            {
                FromUser = m.FromUser,
                IsReport = m.IsReport,
                Text = m.Text,
            }).ToList();

            _ = ChatHistory.SaveAsync(_state.Auth, className, _state.ReportChatId,
                                      _state.ReportChatAt, messages);
        }
        catch
        {
            // 存不下来不影响聊天本身
        }
    }

    /// <summary>对话记录该按哪个班级存取：优先用"已经确认过的那个班"，次选当前班级名。</summary>
    private string ChatClassOf()
        => _state.ReportChatClass.Length > 0 ? _state.ReportChatClass : _className;

    /// <summary>把当前这段对话重新摆回面板（切页面回来、拿到真实班级名时用）。</summary>
    private void RebuildReportChat()
    {
        StopReportTyping();
        ReportChatHost.Children.Clear();

        // ★ 换班了（或刚拿到真实班级名，见 _classNameReady）：上一班 / 默认名下的
        //   对话不该还留在这里。
        //   ★ 它不会丢：每来一条消息就已经写进本机文件了，在「对话历史」里还找得到。
        if (_state.ReportChatClass != _className)
        {
            _state.ReportChat.Clear();
            _state.ReportChatId = "";
            _state.ReportChatDay = "";
        }

        // ★ 本次运行里还没聊过（刚打开软件）→ 把**服务器上存的最近一段**摆回来：
        //   这就是"聊天不再关掉就没了"——上次问到哪儿，这次打开（哪台电脑都行）接着在那儿。
        //   更早的那几段在「对话历史」里，点一下就能换过去。
        //   ★ 用户刚点过「开启新对话」时**不摆回来**（ReportChatManual）：他要的是白纸。
        if (_state.ReportChat.Count == 0 && !_state.ReportChatManual) RestoreLatestChatSession();

        if (_state.ReportChat.Count == 0)
        {
            // 空的：刚开始新对话，或者本机还没有任何记录 → 只摆一句欢迎语
            ShowReportWelcome();
            SetReportGenerating(false);
            return;
        }

        foreach (var message in _state.ReportChat)
        {
            var (_, content) = AppendReportBubble(message);

            if (message.FromUser)
            {
                content.Children.Add(ReportBubbleText(message.Text, fromUser: true));
                continue;
            }

            if (message.IsReport)
            {
                _typingFast = true;
                EnqueueReportSteps(content, message.Text, ReportFacts.OrderedStudents(_sheet), withTables: true);
                DrainReportSteps();
                _typingFast = false;
                continue;
            }

            content.Children.Add(ReportParagraph(message.Text));
        }

        SetReportGenerating(false);
    }

    /// <summary>"正在思考…"的占位气泡。</summary>
    private void ShowReportThinking()
    {
        try
        {
            HideReportThinking();

            var (root, content) = AppendReportBubble(new ReportChatMessage { Text = Loc.T("report.thinking") });
            content.Children.Add(ReportHint(Loc.T("report.thinking")));

            _reportThinking = root;
        }
        catch
        {
            // 只是个提示，画不出来无妨
        }
    }

    private void HideReportThinking()
    {
        try
        {
            if (_reportThinking is not null) ReportChatHost.Children.Remove(_reportThinking);
        }
        catch
        {
            // 无所谓
        }

        _reportThinking = null;
    }

    // ============================================================
    //  打字机：逐字把消息"打"出来
    // ============================================================

    /// <summary>
    /// 停下正在跑的逐字显示。
    /// ★ 换一份内容（翻历史、重新生成、离开页面）前必须先停掉，
    ///   否则旧定时器会继续往新内容里塞字。
    /// </summary>
    private void StopReportTyping()
    {
        try
        {
            _reportTyper?.Stop();
        }
        catch
        {
            // 停不掉无所谓
        }

        _reportTyper = null;
        _reportSteps.Clear();
    }

    /// <summary>
    /// 逐字渲染一份**刚生成**的周报：清空对话，把新周报作为一条 DeepSeek 消息打出来。
    ///
    /// ★ 为什么用"步骤队列"而不是"每个 tick 重排整篇"：
    ///   每帧重建几十个控件是真会卡的；这里只往**同一个 TextBlock** 里追加几个字，
    ///   代价极低。表格则在对应段落打完之后整块插入。
    /// </summary>
    private void RenderReportTyping(string text)
    {
        StopReportTyping();

        try
        {
            _reportText = text;

            // 新生成一份 = 对话从这一条重新开始（旧的讨论已经过时了）
            // ★ 原来那一段不丢：它已经在本机文件里，在「对话历史」里还找得到。
            ReportChatHost.Children.Clear();
            _state.ReportChat.Clear();
            _state.ReportChatClass = _className;
            _state.ReportChatId = "";              // 下一段新的（见 BeginChatSession）
            _state.ReportChatDay = DayStamp();     // 这一条就是今天那份周报
            _state.ReportChatManual = false;       // 有内容了，不再算"刚开的白纸"

            AppendReportMessage(new ReportChatMessage { Text = text, IsReport = true }, typing: true);

            StartReportTyper();
        }
        catch
        {
            // 打字机出任何问题都退回"一次性显示"：内容比效果重要
            StopReportTyping();
            RenderReport(text);
        }
    }

    /// <summary>启动那个每 16ms 推进一步的定时器。</summary>
    private void StartReportTyper()
    {
        try
        {
            if (_reportSteps.Count == 0)
            {
                SetReportGenerating(false);
                return;
            }

            _reportTyper = DispatcherQueue.CreateTimer();
            _reportTyper.Interval = TimeSpan.FromMilliseconds(16);
            _reportTyper.IsRepeating = true;
            _reportTyper.Tick += (_, _) => TickReportTyping();
            _reportTyper.Start();
        }
        catch
        {
            StopReportTyping();
            SetReportGenerating(false);
        }
    }

    /// <summary>
    /// 把一段"周报正文"排成步骤：标题 → 逐字打一段 →（第一段后）总分前五表格
    /// → … →（第三段后）需要关注名单。
    /// ★ 必须全部按顺序入队，不能提前把控件摆进去 —— 否则表格会跑到后面段落的下面。
    /// </summary>
    private void EnqueueReportSteps(StackPanel host, string text, List<ReportFacts.Row> rows, bool withTables)
    {
        var sections = SplitSections(text);
        var index = 0;

        foreach (var (title, body) in sections)
        {
            index++;

            var sectionIndex = index;
            var heading = title;
            var content = body;

            if (heading.Length > 0)
            {
                _reportSteps.Enqueue(() =>
                {
                    host.Children.Add(ReportHeading(heading));
                    ScrollReportToEnd();
                    return true;
                });
            }

            if (content.Length > 0)
            {
                var paragraph = ReportParagraph("");

                _reportSteps.Enqueue(() =>
                {
                    host.Children.Add(paragraph);
                    ScrollReportToEnd();
                    return true;
                });

                _reportSteps.Enqueue(() => TypeInto(paragraph, content));
            }

            if (withTables && sectionIndex == 1 && rows.Count > 0)
            {
                var top = rows.Take(5).ToList();

                _reportSteps.Enqueue(() =>
                {
                    host.Children.Add(BuildReportTable(Loc.T("report.tableTop"), top));
                    ScrollReportToEnd();
                    return true;
                });
            }

            if (withTables && sectionIndex == 3 && rows.Count > 3)
            {
                var tail = rows.TakeLast(Math.Min(5, rows.Count)).ToList();

                _reportSteps.Enqueue(() =>
                {
                    host.Children.Add(BuildReportTable(Loc.T("report.tableWatch"), tail));
                    ScrollReportToEnd();
                    return true;
                });
            }
        }
    }

    /// <summary>把一段普通文本（聊天回复）排成步骤：先摆一个空段落，再逐字填。</summary>
    private void EnqueuePlainSteps(StackPanel host, string text)
    {
        var block = ReportParagraph("");

        _reportSteps.Enqueue(() =>
        {
            host.Children.Add(block);
            ScrollReportToEnd();
            return true;
        });

        _reportSteps.Enqueue(() => TypeInto(block, text));
    }

    /// <summary>
    /// 往一个 TextBlock 里推进一步：一次追加几个字。返回 true = 这段已经打完。
    /// ★ _typingFast（"立即显示"模式）一次全写完，于是同一套步骤也能当普通渲染用。
    /// </summary>
    private bool TypeInto(TextBlock block, string content)
    {
        var shown = block.Text.Length;
        if (shown >= content.Length) return true;

        var remaining = content.Length - shown;
        var take = _typingFast ? remaining : Math.Min(ReportTypeCharsPerTick, remaining);

        block.Text = content.Substring(0, shown + take);

        // 每打一点就跟着滚，不然字会写在看不见的地方
        ScrollReportToEnd();

        return block.Text.Length >= content.Length;
    }

    /// <summary>定时器每 16ms 来一次：把当前这一步往前推一点。</summary>
    private void TickReportTyping()
    {
        try
        {
            // 连续跑完"不耗时"的步骤（标题 / 表格），
            // 一遇到"还没打完的段落"就停下，等下一个 tick 再补几个字。
            var guard = 0;

            while (_reportSteps.Count > 0 && guard++ < 64)
            {
                if (!_reportSteps.Peek()()) break;
                _reportSteps.Dequeue();
            }
        }
        catch
        {
            // ★ 出错必须把队列清掉：否则它会一直"非空"，这个定时器就永远停不下来、
            //   每 16ms 空转一次（而且每次都继续抛）。宁可少打几个字，也不能卡在这。
            _reportSteps.Clear();
        }

        if (_reportSteps.Count > 0) return;   // 还没打完，等下一个 tick

        // 队列空了 = 这一篇已经打完
        StopReportTyping();
        SetReportGenerating(false);
    }

    /// <summary>
    /// 把队列一次跑完 —— "立即显示"模式（打开页面读今天那份、翻历史周报）。
    /// ★ 配合 _typingFast：同一个"打字"步骤会一次写完，于是这里无需等定时器。
    /// </summary>
    private void DrainReportSteps()
    {
        try
        {
            var guard = 0;

            while (_reportSteps.Count > 0 && guard++ < 4000)
            {
                if (!_reportSteps.Peek()()) break;
                _reportSteps.Dequeue();
            }
        }
        catch
        {
            // 出错就放弃剩下的步骤，别把整个渲染带崩
        }

        _reportSteps.Clear();
        StopReportTyping();
        SetReportGenerating(false);
    }

    /// <summary>把周报正文滚到底（逐字显示时字是往下写的）。</summary>
    private void ScrollReportToEnd()
    {
        try
        {
            ReportScroll.ChangeView(null, double.MaxValue, null, true);
        }
        catch
        {
            // 滚不动不影响打字
        }
    }

    /// <summary>
    /// 打开周报面板时调：**今天已经有一份就直接显示**，没有才自动生成 + 自动保存。
    ///
    /// ★ 为什么按"天"判断：自动生成要消耗 AI 额度，每次打开页面都重算一遍太浪费；
    ///   而且同一天里老师看到的结论本来也不该跳来跳去。
    /// ★ 想立刻刷新，点「重新生成」。
    /// </summary>
    private async Task LoadOrGenerateReportAsync()
    {
        if (_reportBusy) return;

        // ★ 什么情况**不要**去拉 / 生成今天那份周报：
        //   · 今天那份已经在对话里了（ReportChatDay 就是今天）；
        //   · 用户自己点了「开启新对话」——他要的是一张白纸；
        //   · 这段对话里已经有他问过的话 —— 绝不能把他说过的话冲掉。
        if (_state.ReportChatDay == DayStamp()
            || _state.ReportChatManual
            || _state.ReportChat.Any(m => m.FromUser))
        {
            SetReportGenerating(false);
            return;
        }

        try
        {
            var items = await FetchReportHistoryAsync();
            var today = DateTime.Now.ToString("yyyyMMdd");

            var latest = items.FirstOrDefault(name => name.StartsWith(today, StringComparison.Ordinal));

            if (latest is not null)
            {
                var text = await FetchReportTextAsync(latest);
                if (text.Length > 0)
                {
                    _reportText = text;
                    RenderReport(text);
                    ReportStampText.Text = ReportStampOf(latest);
                    return;
                }
            }
        }
        catch
        {
            // 拉历史失败就直接往下走，生成一份新的
        }

        await GenerateAndSaveAsync(auto: true);
    }

    /// <summary>
    /// 生成周报并**自动保存**（不再有手动保存按钮）。
    ///
    /// ★ 优先用服务端的 DeepSeek；没配 Key / 网络不通 / 额度用尽时，
    ///   退回**同一套四段结构**的本地版本 —— 功能不会因为第三方挂了就失效。
    /// </summary>
    private async Task GenerateAndSaveAsync(bool auto)
    {
        if (_reportBusy) return;

        if (_sheet is null || _sheet.Students.Count == 0)
        {
            RenderReport("");
            return;
        }

        _reportBusy = true;
        SetReportGenerating(true);

        try
        {
            var facts = ReportFacts.Build(_sheet);

            var result = await _state.Auth.PostAsync("/api/v2/report/generate", new JsonObject
            {
                ["className"] = _className,
                ["facts"] = facts,
            });

            var text = result.Body?["text"] is { } node ? QuantSheet.AsString(node) : "";
            var fromAi = result.Ok && text.Length > 0;

            // ★ 模型不可用时，用服务端原话告诉用户为什么（没配 Key / 调用失败 / 超时）
            if (!fromAi)
            {
                text = ReportFacts.Local(_sheet);
                _lastReportWhy = result.Message.Length > 0 ? result.Message : ("HTTP " + result.Status);
            }
            else
            {
                _lastReportWhy = "";
            }

            _reportText = text;

            // ★ 这里用打字机：老师能看出这份报告是"刚刚写出来的"，
            //   而不是一打开就摆着一整篇现成的字。
            RenderReportTyping(text);
            UpdateReportStamp();

            // ★ 生成完**不自动弹出窗口**（原来是把右边那一列展开）：
            //   面板打开时会盖住表格、还铺着一层"点外面关闭"的遮罩 ——
            //   后台定时生成的那一份要是自己弹出来，正在用表格的人就被挡住了。
            //   内容已经写在面板里（下次点「DeepSeekAI」就能看到），按钮状态也在
            //   SetReportGenerating 那一侧会跟着更新。

            // ---- 自动保存：这是唯一一次落盘 ----
            var saved = await SaveReportAsync(text);

            if (saved)
            {
                var suffix = fromAi ? "" : "（" + Loc.T("report.localOnly") + "）";
                ShowInfo(InfoBarSeverity.Success, Loc.T("report.savedShort") + suffix);
            }
            else
            {
                ShowInfo(InfoBarSeverity.Warning, Loc.T("report.saveFailedShort"));
            }

            // 新生成的一份是**新的一段对话**（已经存到服务器了），顺手刷新一下列表
            RefreshChatHistoryList();
        }
        catch (Exception ex)
        {
            // 连生成都炸了：也交一份本地版，别让面板空着
            _reportText = ReportFacts.Local(_sheet);
            RenderReport(_reportText);
            Warn(Loc.T("report.generateFailed", ex.Message));
        }
        finally
        {
            _reportBusy = false;
            SetReportGenerating(false);
        }
    }

    /// <summary>把一份周报存到服务器（storage/report/）。返回是否成功。</summary>
    private async Task<bool> SaveReportAsync(string text)
    {
        if (text.Length == 0) return false;

        try
        {
            var result = await _state.Auth.PostAsync("/api/v2/report/save", new JsonObject
            {
                ["className"] = _className,
                ["text"] = text,
            });

            return result.Ok;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>最近一次生成时模型不可用的原因（空串 = 用的是 AI）。</summary>
    private string _lastReportWhy = "";

    /// <summary>拉服务器上的历史周报**文件名**（服务器已按时间倒序返回）。</summary>
    private async Task<List<string>> FetchReportHistoryAsync()
    {
        var names = new List<string>();

        try
        {
            var result = await _state.Auth.GetAsync(
                "/api/v2/report/list?className=" + Uri.EscapeDataString(_className));

            if (!result.Ok || result.Body?["reports"] is not JsonArray items) return names;

            foreach (var item in items)
            {
                if (item is not JsonObject obj) continue;

                var name = QuantSheet.AsString(obj["name"]);
                if (name.Length > 0) names.Add(name);
            }
        }
        catch
        {
            // 拉不到就当没有历史
        }

        return names;
    }

    /// <summary>读某一份周报的正文。</summary>
    private async Task<string> FetchReportTextAsync(string name)
    {
        try
        {
            var result = await _state.Auth.GetAsync(
                "/api/v2/report/read?className=" + Uri.EscapeDataString(_className)
                + "&name=" + Uri.EscapeDataString(name));

            return result.Body?["text"] is { } node ? QuantSheet.AsString(node) : "";
        }
        catch
        {
            return "";
        }
    }

    // ============================================================
    //  对话历史（本机）
    // ------------------------------------------------------------
    //  ★ 这个入口以前叫"历史周报"、列的是**服务器上存着的周报文件**。
    //    现在改成"对话历史"：列的是**你自己和 DeepSeek 聊过的每一段**
    //    （存在本机，见 Services/ChatHistory），点一条就把那段对话整个恢复出来。
    //  ★ 服务器上那份周报存档**没动**：每天那份照旧生成、照旧保存，
    //    打开面板时"今天有没有"仍然问服务器（见 LoadOrGenerateReportAsync）。
    // ============================================================

    /// <summary>
    /// 把对话历史填进弹出列表：一段对话一条（时间 + 摘要 + 条数），最新在最上面。
    /// ★ 读的是**服务器**（见 Services/ChatHistory），所以是异步的 ——
    ///   弹窗先开、列表后填，绝不卡住界面。
    /// </summary>
    private void RefreshChatHistoryList() => _ = RefreshChatHistoryListAsync();

    private async Task RefreshChatHistoryListAsync()
    {
        try
        {
            var className = ChatClassOf();

            ChatHistoryList.Items.Clear();

            if (className.Length == 0)
            {
                ShowChatHistoryEmpty(Loc.T("report.historyEmpty"));
                return;
            }

            // 先摆一句"读取中"：网络这一趟可能要一两秒，空列表会让人以为坏了
            ShowChatHistoryEmpty(Loc.T("report.historyLoading"));

            var sessions = await ChatHistory.LoadAsync(_state.Auth, className);

            // 期间换了班 / 换了对话 → 这批结果已经过期，别再往上填
            if (ChatClassOf() != className) return;

            ChatHistoryList.Items.Clear();

            if (sessions is null)
            {
                // 没读到（断网 / 服务器报错）：**必须与"没有历史"区分开** ——
                // 显示成"没有历史"会让老师以为自己的记录被删了。
                ShowChatHistoryEmpty(Loc.T("report.historyOffline"));
                return;
            }

            foreach (var session in sessions)
            {
                var row = new StackPanel { Spacing = 1 };
                row.Children.Add(new TextBlock { Text = ChatStampOf(session.Updated), FontSize = 12.5 });
                row.Children.Add(new TextBlock
                {
                    Text = session.Title() + "（" + session.Messages.Count + " 条）",
                    FontSize = 10.5,
                    Opacity = 0.65,
                    Foreground = new SolidColorBrush(TrimInk()),
                });

                ChatHistoryList.Items.Add(new ListViewItem { Content = row, Tag = session.Id });
            }

            if (sessions.Count == 0)
            {
                ShowChatHistoryEmpty(Loc.T("report.chatHistoryEmpty"));
            }
            else
            {
                ChatHistoryEmpty.Visibility = Visibility.Collapsed;
            }
        }
        catch
        {
            // 刷新失败不影响当前已经显示的内容
        }
    }

    /// <summary>把"没有历史 / 读取中 / 暂时读不到"那句话摆出来（文案每次现填，三种状态共用一块）。</summary>
    private void ShowChatHistoryEmpty(string text)
    {
        try
        {
            ChatHistoryEmpty.Text = text;
            ChatHistoryEmpty.Visibility = Visibility.Visible;
        }
        catch
        {
        }
    }

    /// <summary>
    /// 选中一条对话历史 → 把那段对话整个换上来。
    /// ★ 这段内容现在在**服务器**上（见 Services/ChatHistory）：先取回来再摆。
    ///   取的过程中就把选中清掉、把弹窗收起来 ——
    ///   一是"再点同一条"还能再次触发事件，二是别让人对着一个没反应的弹窗等。
    /// </summary>
    private async void ChatHistory_Changed(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (ChatHistoryList.SelectedItem is not ListViewItem item) return;
            if (item.Tag is not string id) return;

            var className = ChatClassOf();

            // 看完把选中清掉：否则再点同一条不会再次触发事件
            ChatHistoryList.SelectedItem = null;

            try { ChatHistoryFlyout.Hide(); } catch { }

            var sessions = await ChatHistory.LoadAsync(_state.Auth, className);

            if (sessions is null)
            {
                // 没读到：说清楚原因，不要默默什么都不发生
                Warn(Loc.T("report.historyOffline"));
                return;
            }

            var session = sessions.FirstOrDefault(s => s.Id == id);
            if (session is not null) RestoreChatSession(session);
        }
        catch
        {
            // 恢复不出来不影响当前内容
        }
    }

    /// <summary>
    /// 把服务器上存的**最近一段**对话摆回面板（按当前班级）。
    /// ★ 换班时不摆：那是别的班的聊天。
    /// ★ 构造早期 _className 还只是默认名，这时不读（读了是别的班的）；
    ///   表格数据到了以后 LoadAsync 会再调一次 RebuildReportChat，那时才是真班级名。
    /// </summary>
    private void RestoreLatestChatSession() => _ = RestoreLatestChatSessionAsync();

    private async Task RestoreLatestChatSessionAsync()
    {
        try
        {
            // ★ 等真实班级名到手再读：构造早期那个默认名对应的是别的班。
            if (!_classNameReady || _className.Length == 0) return;
            if (_state.ReportChatClass.Length > 0 && _state.ReportChatClass != _className) return;

            var sessions = await ChatHistory.LoadAsync(_state.Auth, _className);

            // 没读到（断网 / 服务器报错）→ 就当这次没有历史：
            // 摆一句欢迎语就好，绝不能拿别的东西顶上（用户要求服务器是唯一数据源）。
            if (sessions is null) return;

            // ★ 等服务器回话的这段时间里，老师可能已经自己打了一句话、
            //   或者点了「开启新对话」要一张白纸 —— 那就别再拿历史把人盖掉。
            if (_state.ReportChat.Count > 0 || _state.ReportChatManual) return;

            var latest = sessions.FirstOrDefault();
            if (latest is not null) RestoreChatSession(latest);
        }
        catch
        {
            // 读不出来当没有历史
        }
    }

    /// <summary>
    /// 把某一段对话换成"当前这段"并重画。
    ///
    /// ★ 原来那段不用特意保存：每来一条消息就已经写进本机文件了（见 SaveChatSession），
    ///   所以换来换去不会丢东西。
    /// ★ ReportChatDay 记的是"当前这段里那份周报是哪天的"：
    ///   今天那份已经在对话里了，就不必再去服务器拉一遍（见 LoadOrGenerateReportAsync）。
    /// </summary>
    private void RestoreChatSession(ChatHistory.Session session)
    {
        try
        {
            _state.ReportChat.Clear();
            _state.ReportChatClass = ChatClassOf();
            _state.ReportChatId = session.Id;
            _state.ReportChatAt = session.At;
            _state.ReportChatDay = IsToday(session.Updated) ? DayStamp() : "";
            _state.ReportChatManual = false;      // 翻出来的历史不是"刚开的白纸"

            foreach (var message in session.Messages)
            {
                _state.ReportChat.Add(new ReportChatMessage
                {
                    FromUser = message.FromUser,
                    IsReport = message.IsReport,
                    Text = message.Text,
                });
            }

            RebuildReportChat();
        }
        catch
        {
            // 恢复不出来就当没点过
        }
    }

    /// <summary>这段对话是不是"今天"的（按最后一条消息的时间判断）。</summary>
    private static bool IsToday(long unix)
    {
        try
        {
            return unix > 0
                && DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().Date == DateTime.Today;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>今天的日期串（与服务器上的文件名口径一致：20261012）。</summary>
    private static string DayStamp() => DateTime.Now.ToString("yyyyMMdd");

    /// <summary>
    /// 对话列表里那行时间：**完整日期 + 具体时分**（例如 2026-10-12 14:30）。
    /// ★ 连"今天"的也写全日期：列表里常常横跨好几天，
    ///   只说"14:30"会让人分不清是哪一次的记录。
    /// </summary>
    private static string ChatStampOf(long unix)
    {
        try
        {
            if (unix <= 0) return "";

            return DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime()
                .LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 从文件名（20261004-153012.txt）还原成人看的时间。
    /// ★ 服务器就存了这么个名字，没有其它元信息 —— 按它的格式解析；
    ///   解析不出来就原样返回，绝不抛异常。
    /// </summary>
    private static string ReportStampOf(string fileName)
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
                return time.ToString("yyyy-MM-dd HH:mm:ss");
            }
        }
        catch
        {
            // 落到下面原样返回
        }

        return fileName;
    }

    // ============================================================
    //  导出表格：右侧窗口 + 四种格式
    // ============================================================
    /// <summary>
    /// 右侧窗口里的「导出表格」界面。
    ///
    /// ★ 每种格式一行：原生图标 + 名称 + 一句说明 + 扩展名标识。
    ///   点任意一行就按那种格式导出，文件落进 HSQsheets 文件夹。
    /// ★ 四种格式的数据来自同一份整理结果（ClassSheetStore.BuildGrid），
    ///   所以换格式不会换数据。
    /// </summary>
    private UIElement BuildExportPanel()
    {
        var panel = new StackPanel { Spacing = 6, Width = 430 };

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("export.title"),
            FontSize = 15,
            Foreground = new SolidColorBrush(TrimInk()),
        });

        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("export.hint"),
            FontSize = 12,
            Foreground = new SolidColorBrush(TrimInk()),
            TextWrapping = TextWrapping.Wrap,
        });

        AddFormat(Symbol.Document, "export.xlsx", "export.xlsxDesc", ".xlsx", ClassSheetStore.ExportFormat.Xlsx);
        AddFormat(Symbol.Page, "export.xls", "export.xlsDesc", ".xls", ClassSheetStore.ExportFormat.Xls);
        AddFormat(Symbol.Bullets, "export.csv", "export.csvDesc", ".csv", ClassSheetStore.ExportFormat.Csv);
        AddFormat(Symbol.Edit, "export.docx", "export.docxDesc", ".docx", ClassSheetStore.ExportFormat.Docx);

        panel.Children.Add(new TextBlock
        {
            Text = ExperimentRetentionStats.Current.SummaryLine(),
            FontSize = 11,
            Foreground = new SolidColorBrush(TrimInk()),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        });

        var packButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 6, 0, 0),
        };
        packButton.Content = new TextBlock
        {
            Text = Loc.T("export.pack") + "  (.zip)",
            TextWrapping = TextWrapping.Wrap,
        };
        packButton.Click += async (_, _) => await ExportGradePackAsync();
        panel.Children.Add(packButton);

        return panel;

        // 一种格式一行（局部函数：直接用上面的 panel 和下面那个导出入口）
        void AddFormat(Symbol icon, string nameKey, string descKey, string extension,
                       ClassSheetStore.ExportFormat format)
        {
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var symbol = new SymbolIcon
            {
                Symbol = icon,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(symbol, 0);
            grid.Children.Add(symbol);

            var text = new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };
            text.Children.Add(new TextBlock
            {
                Text = Loc.T(nameKey),
                FontSize = 13,
            });
            text.Children.Add(new TextBlock
            {
                Text = Loc.T(descKey),
                FontSize = 11,
                Foreground = new SolidColorBrush(TrimInk()),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            var ext = new TextBlock
            {
                Text = extension,
                FontSize = 11,
                Foreground = new SolidColorBrush(TrimInk()),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(ext, 2);
            grid.Children.Add(ext);

            var button = new Button
            {
                Content = grid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 6, 10, 6),
            };

            button.Click += async (_, _) => await ExportAsAsync(format);

            panel.Children.Add(button);
        }
    }

    /// <summary>年级标准材料 zip（实验 A）。</summary>
    private async Task ExportGradePackAsync()
    {
        if (_store is null || _sheet is null) return;

        if (_sheet.Students.Count == 0)
        {
            Warn(Loc.T("export.noData"));
            return;
        }

        await FlushAsync(true);

        try
        {
            var report = _reportText?.Trim() ?? "";
            if (report.Length == 0 && _state.ReportChat.Count > 0)
            {
                report = _state.ReportChat[^1].Text?.Trim() ?? "";
            }

            var data = await GradeSubmissionPack.BuildAsync(_store, _sheet, report).ConfigureAwait(true);
            if (data is null || data.Length == 0)
            {
                Warn(Loc.T("export.fail", Loc.T("export.noData")));
                return;
            }

            var folder = ExportFolder.Ensure();
            var name = "年级材料_" + _className + "_" + DateTime.Now.ToString("yyyyMMdd_HHmm");
            var path = FileSaver.SaveBytesTo(data, folder, name, ".zip");

            if (path is null)
            {
                Warn(Loc.T("export.fail", folder));
                return;
            }

            ExperimentRetentionStats.Current.RecordSubmissionPack();
            ShowInfo(InfoBarSeverity.Success, Loc.T("export.packDone", path));
            CloseAdvanced();
        }
        catch (Exception ex)
        {
            Warn(Loc.T("export.fail", ex.Message));
        }
    }

    /// <summary>按指定格式导出，并写进 HSQsheets 文件夹（见 Services/ExportFolder）。</summary>
    private async Task ExportAsAsync(ClassSheetStore.ExportFormat format)
    {
        if (_store is null || _sheet is null) return;

        if (_sheet.Students.Count == 0)
        {
            Warn(Loc.T("export.noData"));
            return;
        }

        // 导出前先落盘，避免导出到旧数据
        await FlushAsync(true);

        var extension = format switch
        {
            ClassSheetStore.ExportFormat.Xls => ".xls",
            ClassSheetStore.ExportFormat.Csv => ".csv",
            ClassSheetStore.ExportFormat.Docx => ".docx",
            _ => ".xlsx",
        };

        try
        {
            var data = await _store.ExportAsAsync(_sheet, format);
            if (data is null || data.Length == 0)
            {
                Warn(Loc.T("export.fail", Loc.T("export.noData")));
                return;
            }

            var folder = ExportFolder.Ensure();
            var name = "量化表_" + _className + "_" + DateTime.Now.ToString("yyyyMMdd_HHmm");
            var path = FileSaver.SaveBytesTo(data, folder, name, extension);

            if (path is null)
            {
                Warn(Loc.T("export.fail", folder));
                return;
            }

            ShowInfo(InfoBarSeverity.Success, Loc.T("export.done", path));
            CloseAdvanced();
        }
        catch (Exception ex)
        {
            Warn(Loc.T("export.fail", ex.Message));
        }
    }

    // ============================================================
    //  保存
    // ============================================================
    private void MarkDirty() => SheetSession.MarkDirty();

    // ============================================================
    //  ISheetHost：唯一写入者（SheetSession）回过头来要的几件"视图上的事"
    //
    //  ★ 为什么是回调而不是把代码留在页面里：那张表只有一个写入者 ——
    //    保存/合并都归 SheetSession；页面只负责"我看着的那一份要怎么摆、怎么提示"。
    //    于是**任何界面**（将 来的悬浮栏记分条）改完分，落盘走的都是同一套逻辑。
    //  ★ 没注册宿主时（停在首页 / 悬浮栏那边）这几件事没人接，但读写照常
    //    （见 ISheetHost 的说明），不会因此少存一次。
    // ============================================================

    /// <summary>眼睛看到的行顺序（学生 id）：保存时顺带写回偏好，等价网页端 saveRowOrder()。</summary>
    List<long> ISheetHost.RowOrder => _rowOrder;

    void ISheetHost.SetRowOrder(List<long> ids) => _rowOrder = ids;

    /// <summary>列顺序：冲突合并之后重新套用（服务端的表结构以那边为准，摆法以本地为准）。</summary>
    List<string> ISheetHost.ColumnOrder => _colOrder;

    void ISheetHost.SheetReplaced()
    {
        RenderTable();
        UpdateSummary();
    }

    void ISheetHost.Notice(NoticeKind kind, string message) => ShowInfo(kind switch
    {
        NoticeKind.Error => InfoBarSeverity.Error,
        NoticeKind.Warning => InfoBarSeverity.Warning,
        _ => InfoBarSeverity.Success,
    }, message);

    async Task ISheetHost.PersistOrderAsync() => await PersistOrderAsync();

    /// <summary>
    /// 把改动写回账号。★ 实现**整段搬去** <see cref="SheetSession.FlushAsync"/> 了
    ///   （2026-10 第二阶段）：那张表只有一个写入者，页面不再自己保存 ——
    ///   否则"悬浮栏记分条"和"这一页"就是两个写入者，会互相覆盖（丢分）。
    ///   这里保留同名入口，是为了让这一页原有的调用点（导出前、切页面前…）一个字都不用改。
    /// </summary>
    private Task FlushAsync(bool force = false) => SheetSession.FlushAsync(force);

    // ★ 冲突自动合并（MergeConflictAsync）整段搬去 SheetSession 了（2026-10 第二阶段）：
    //   那里才是那个写入者，重放 pendingSteps、套用行/列顺序、重画都由它一手做完。

    /// <summary>
    /// 后台比对：只取一次指纹（几字节），和上次读到的比，变了才把整张表拉回来。
    /// 界面上**不出现任何"同步"字样** —— 用户看到的就是"表一直是最新的"。
    /// </summary>
    private async Task PollRemoteAsync()
    {
        if (_store is null || _sheet is null || _loading || _dirty) return;

        // 缘由窗口开着时不刷新整张表：那一窗的改动还没落盘，
        // 中途把 _sheet 换成服务端的新版本，会把正在编辑的那一行整个冲掉。
        if (SheetSession.DeferSave) return;

        // 滚动中 / 刚停手 300ms 内不整表重建：本次跳过，等下一次轮询（4~5 秒后）再试
        if ((DateTime.UtcNow - _lastBodyScrollAt).TotalMilliseconds < 300) return;

        var rev = await _store.FetchRevAsync(_className);
        if (rev.Length == 0 || rev == _rev) return;

        var loaded = await _store.LoadSheetAsync(_className);
        if (loaded.Sheet is null || loaded.Offline) return;

        _rev = loaded.Rev;
        _sheet = loaded.Sheet;
        _sheet.ApplyColumnOrder(_colOrder);
        _sheet.ApplyRowOrder(_rowOrder);
        ClassQuant.RecalcAll(_sheet.Students, _sheet.Columns);
        _lastSavedSignature = _sheet.ToPayload().ToJsonString();
        RenderTable();
        UpdateSummary();

        // ★ 后台刷新也是"换了一版"：首页那块、悬浮栏那块读的是**同一份**表，
        //   让它们跟着刷新（见 Services/SheetSession 的 Changed）。
        SheetSession.NotifyChanged();
    }

    // ============================================================
    //  视图切换：表格 / 宿舍
    // ============================================================

    /// <summary>
    /// 「计算排名」：按名次（总分降序）重排一次，并保存新的行顺序。
    /// ★ 软件默认不自动排列，只有点这个按钮才重排。
    /// </summary>
    private void CalcRank_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_sheet is null) return;

            // 重算总分/排名 + 按名次真正重排 students 的顺序
            ClassQuant.RecalculateAndSort(_sheet.Students, _sheet.Columns);

            // 重画（RenderTable 内部只 RecalcAll、保持刚排好的顺序）
            RenderTable();
            UpdateSummary();

            // 行顺序变了要落盘：标脏，让防抖保存把新的行顺序写回账号
            SheetSession.MarkDirty();
        }
        catch
        {
            // 排不动也不影响使用
        }
    }

    private void ViewTable_Click(object sender, RoutedEventArgs e) => SetSheetView(SheetViewKind.Table);

    private void ViewDorm_Click(object sender, RoutedEventArgs e) => SetSheetView(SheetViewKind.DormList);

    private void DormBack_Click(object sender, RoutedEventArgs e) => SetSheetView(SheetViewKind.DormList);

    private void SetSheetView(SheetViewKind kind)
    {
        if (StudentMode) kind = SheetViewKind.Table;

        _sheetView = kind;
        if (kind != SheetViewKind.DormDetail) _openDormKey = "";

        var dormOn = kind != SheetViewKind.Table;
        TableViewHost.Visibility = dormOn ? Visibility.Collapsed : Visibility.Visible;
        DormViewHost.Visibility = dormOn ? Visibility.Visible : Visibility.Collapsed;
        DormDetailBar.Visibility = kind == SheetViewKind.DormDetail
            ? Visibility.Visible
            : Visibility.Collapsed;

        ViewTableButton.IsChecked = kind == SheetViewKind.Table;
        ViewDormButton.IsChecked = dormOn;

        // ★ 宿舍视图不参与标记：切过去就把颜色 / 贴纸 / 手绘模式收掉。
        if (dormOn && AnyMarkMode) ExitMarkModes();

        if (dormOn) RenderDormView();
    }

    private void RenderDormView()
    {
        if (_sheet is null || StudentMode) return;

        DormContentHost.Children.Clear();

        if (_sheetView == SheetViewKind.DormDetail)
        {
            RenderDormDetail(_openDormKey);
            return;
        }

        var groups = GroupStudentsByDorm(_sheet.Students);
        if (groups.Count == 0)
        {
            DormContentHost.Children.Add(new TextBlock
            {
                Text = Loc.T("sheet.dorm.none"),
                Opacity = 0.7,
                Margin = new Thickness(4, 20, 4, 0),
            });
            return;
        }

        // 每行 3 卡、列宽均分，铺满表格区域
        const int cols = 3;
        var grid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ColumnSpacing = 12,
            RowSpacing = 12,
        };
        for (var c = 0; c < cols; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (var i = 0; i < groups.Count; i++)
        {
            if (i % cols == 0)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var card = BuildDormCard(groups[i].Key, groups[i].Students);
            Grid.SetRow(card, i / cols);
            Grid.SetColumn(card, i % cols);
            grid.Children.Add(card);
        }

        DormContentHost.Children.Add(grid);
    }

    private static List<(string Key, List<JsonObject> Students)> GroupStudentsByDorm(
        IEnumerable<JsonObject> students)
    {
        var map = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        foreach (var student in students)
        {
            var key = QuantSheet.Cell(student, "dorm").Trim();
            if (!map.TryGetValue(key, out var list))
            {
                list = new List<JsonObject>();
                map[key] = list;
            }
            list.Add(student);
        }

        return map
            .OrderBy(pair => pair.Key.Length == 0 ? 1 : 0)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => (pair.Key, pair.Value
                .OrderByDescending(s => QuantSheet.CellNumber(s, ClassQuant.KeyTotal))
                .ToList()))
            .ToList();
    }

    private string DormDisplayName(string key) =>
        key.Length == 0 ? Loc.T("sheet.dorm.empty") : key;

    /// <summary>取系统 / 品牌资源里的原生画刷（浅色深色自动跟随）。</summary>
    private static Brush NativeBrush(string key, byte a, byte r, byte g, byte b) =>
        ThemeBrush(key, a, r, g, b);

    private static CornerRadius NativeCardRadius()
    {
        try
        {
            if (Application.Current.Resources.TryGetValue("OverlayCornerRadius", out var value)
                && value is CornerRadius radius)
            {
                return radius;
            }
        }
        catch
        {
        }
        return new CornerRadius(8);
    }

    private Border BuildDormCard(string dormKey, List<JsonObject> students)
    {
        var total = students.Sum(s => QuantSheet.CellNumber(s, ClassQuant.KeyTotal));
        var title = DormDisplayName(dormKey);
        var radius = NativeCardRadius();
        var fill = NativeBrush("CardBackgroundFillColorDefaultBrush", 0xFF, 0xFF, 0xFF, 0xFF);
        var stroke = NativeBrush("CardStrokeColorDefaultBrush", 0xFF, 0xE0, 0xE0, 0xE0);
        var accent = NativeBrush("AccentFillColorDefaultBrush", 0xFF, 0x00, 0x78, 0xD4);
        var titleBrush = NativeBrush("TextFillColorPrimaryBrush", 0xFF, 0x1A, 0x1A, 0x1A);
        var subBrush = NativeBrush("TextFillColorSecondaryBrush", 0xFF, 0x66, 0x66, 0x66);
        var chipBrush = NativeBrush("SubtleFillColorSecondaryBrush", 0xFF, 0xF0, 0xF0, 0xF0);

        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.Children.Add(new FontIcon
        {
            Glyph = "\uE716",
            FontSize = 18,
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center,
        });
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = titleBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(header);

        body.Children.Add(new Border
        {
            Background = chipBrush,
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(10, 2, 10, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock
            {
                Text = string.Format(CultureInfo.InvariantCulture, Loc.T("sheet.dorm.count"), students.Count),
                FontSize = 12,
                Foreground = subBrush,
            },
        });

        var totalText = new TextBlock
        {
            Text = Loc.T("sheet.dorm.total") + "  " + FormatNumber(total),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = accent,
        };
        if (Application.Current.Resources.TryGetValue("BodyStrongTextBlockStyle", out var strong)
            && strong is Style strongStyle)
        {
            totalText.Style = strongStyle;
        }
        body.Children.Add(totalText);

        var names = string.Join("、", students.Take(4).Select(StudentLabel));
        if (students.Count > 4) names += "…";
        body.Children.Add(new TextBlock
        {
            Text = names,
            FontSize = 12,
            Foreground = subBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        var button = new Button
        {
            Content = body,
            Background = fill,
            BorderBrush = stroke,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Padding = new Thickness(16, 14, 16, 14),
            MinHeight = 132,
            CornerRadius = radius,
            Tag = dormKey,
        };
        button.Click += (_, _) =>
        {
            _openDormKey = dormKey;
            SetSheetView(SheetViewKind.DormDetail);
        };

        return new Border
        {
            Child = button,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = radius,
        };
    }

    private void RenderDormDetail(string dormKey)
    {
        DormDetailTitle.Text = DormDisplayName(dormKey);

        var mates = _sheet!.Students
            .Where(s => QuantSheet.Cell(s, "dorm").Trim() == dormKey)
            .OrderByDescending(s => QuantSheet.CellNumber(s, ClassQuant.KeyTotal))
            .ToList();

        if (mates.Count == 0)
        {
            DormContentHost.Children.Add(new TextBlock
            {
                Text = Loc.T("sheet.dorm.none"),
                Foreground = NativeBrush("TextFillColorSecondaryBrush", 0xFF, 0x66, 0x66, 0x66),
            });
            return;
        }

        foreach (var student in mates)
            DormContentHost.Children.Add(BuildDormStudentRow(student));
    }

    private Border BuildDormStudentRow(JsonObject student)
    {
        var id = QuantSheet.AsLong(student["id"]);
        var name = QuantSheet.Cell(student, "name").Trim();
        var no = QuantSheet.Cell(student, "no").Trim();
        var radius = NativeCardRadius();
        var fill = NativeBrush("CardBackgroundFillColorDefaultBrush", 0xFF, 0xFF, 0xFF, 0xFF);
        var stroke = NativeBrush("CardStrokeColorDefaultBrush", 0xFF, 0xE0, 0xE0, 0xE0);
        var accent = NativeBrush("AccentFillColorDefaultBrush", 0xFF, 0x00, 0x78, 0xD4);
        var titleBrush = NativeBrush("TextFillColorPrimaryBrush", 0xFF, 0x1A, 0x1A, 0x1A);
        var subBrush = NativeBrush("TextFillColorSecondaryBrush", 0xFF, 0x66, 0x66, 0x66);

        var root = new Grid { ColumnSpacing = 12 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var identity = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        identity.Children.Add(new TextBlock
        {
            Text = name.Length > 0 ? name : ("#" + id),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = titleBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (no.Length > 0)
        {
            identity.Children.Add(new TextBlock
            {
                Text = no,
                FontSize = 12,
                Foreground = subBrush,
            });
        }
        Grid.SetColumn(identity, 0);
        root.Children.Add(identity);

        // 与表格相同的可加减分列（日常 + 自定义计分列），全部显示 − / 数值 / ＋
        var scores = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (var col in VisibleColumns())
        {
            if (!HasQuickAdjust(col.Key)) continue;

            var box = new StackPanel
            {
                Spacing = 4,
                MinWidth = 96,
                VerticalAlignment = VerticalAlignment.Center,
            };
            box.Children.Add(new TextBlock
            {
                Text = col.Label,
                FontSize = 12,
                Foreground = subBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            box.Children.Add(BuildQuickAdjustCell(student, col.Key, isTextCol: false));
            scores.Children.Add(box);
        }

        var scoreHost = new ScrollViewer
        {
            Content = scores,
            HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        Grid.SetColumn(scoreHost, 1);
        root.Children.Add(scoreHost);

        var totalBox = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 64,
        };
        totalBox.Children.Add(new TextBlock
        {
            Text = Loc.T("sheet.dorm.total"),
            FontSize = 12,
            Foreground = subBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        totalBox.Children.Add(new TextBlock
        {
            Text = FormatNumber(QuantSheet.CellNumber(student, ClassQuant.KeyTotal)),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = accent,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        Grid.SetColumn(totalBox, 2);
        root.Children.Add(totalBox);

        var reason = new Button
        {
            Content = Loc.T("sheet.dorm.reason"),
            Padding = new Thickness(14, 8, 14, 8),
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 0,
        };
        reason.Click += (_, _) => _ = ShowStudentDetailAsync(student, focusWriting: true);
        Grid.SetColumn(reason, 3);
        root.Children.Add(reason);

        return new Border
        {
            Child = root,
            Padding = new Thickness(14, 12, 14, 12),
            CornerRadius = radius,
            BorderBrush = stroke,
            BorderThickness = new Thickness(1),
            Background = fill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    }

    // ============================================================
    //  汇总与滚动同步
    // ============================================================
    private void UpdateSummary()
    {
        if (_sheet is null) return;

        var count = _sheet.Students.Count;
        var total = _sheet.Students.Sum(s => QuantSheet.CellNumber(s, ClassQuant.KeyTotal));

        SummaryCount.Text = count.ToString();
        SummaryTotal.Text = FormatNumber(total);
        SummaryAvg.Text = (count > 0 ? total / count : 0).ToString("0.00", CultureInfo.InvariantCulture);

        if (_sheetView != SheetViewKind.Table && !StudentMode)
            RefreshDormAfterSheetChange();
    }

    /// <summary>表格数据变动后，宿舍视图跟着重画（详情保留当前宿舍）。</summary>
    private void RefreshDormAfterSheetChange()
    {
        if (_sheetView == SheetViewKind.DormDetail)
        {
            var key = _openDormKey;
            var still = _sheet?.Students.Any(s => QuantSheet.Cell(s, "dorm").Trim() == key) == true;
            if (!still)
            {
                SetSheetView(SheetViewKind.DormList);
                return;
            }
        }

        RenderDormView();
    }

    // ============================================================
    //  学生端动态（平均分右边那一条）
    // ============================================================

    /// <summary>学生端刚做了什么 —— 把长条换成最新的那一条。</summary>
    private void OnActivityRefreshed(object? sender, ActivityEntry entry) => ShowActivityBar(entry);

    /// <summary>
    /// 点那条长条 → 进「消息」**详细页**（2026-10 按用户要求）。
    ///
    /// ★ 详细页里是**两个方向的消息合成的一条时间线**（老师端做的 + 学生端做的），
    ///   与学生端那份消息页**同一份数据源**（都用 AppState.Messages 这个集合），
    ///   所以两边看到的是同一批消息，不存在"各显示一半"。
    /// ★ 只是导航过去：长条本身继续显示最新一条（它还留在表格上方）。
    /// </summary>
    private void ActivityBar_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            App.Main?.ShowMessages();
        }
        catch
        {
            // 打不开详细页不影响表格本身
        }
    }

    /// <summary>
    /// 把一条操作摆到长条上。
    /// ★ 只显示**最新**一条：它是"刚才发生了什么"，不是历史列表。
    /// </summary>
    private void ShowActivityBar(ActivityEntry entry)
    {
        try
        {
            ActivityBarText.Text = entry.Describe()
                + (entry.Actor.Length > 0 ? "　·　" + entry.Actor : "")
                + "　·　" + ActivityClock(entry.At);

            ActivityBar.Visibility = Visibility.Visible;
        }
        catch
        {
            // 长条显示不出来不影响任何操作
        }
    }

    /// <summary>"2026-10-05 14:03:21" → "14:03"；取不出来就原样返回。</summary>
    private static string ActivityClock(string at)
        => at.Length >= 16 ? at.Substring(11, 5) : at;

    /// <summary>
    /// 让表体顶部空出与表头等高的一段。
    ///
    /// ★ 表头是**浮在表体之上**的（为了滚动时能透过毛玻璃看到行内容），
    ///   不空出这一段的话，不滚动时第一行会被表头压住看不见。
    ///   留白放在 BodyHost 的内边距上，所以它同时也在滚动范围内 ——
    ///   向上滚动时第一行会自然滑到表头下面。
    /// </summary>
    private void ApplyHeaderInset()
    {
        var height = HeaderSurface.ActualHeight;
        if (height <= 0) height = HeaderScroll.ActualHeight;
        if (height <= 0) return;

        var pad = BodyHost.Padding;
        if (Math.Abs(pad.Top - height) < 0.5) return;
        BodyHost.Padding = new Thickness(pad.Left, height, pad.Right, pad.Bottom);
    }

    private void Mirror()
    {
        if (Math.Abs(HeaderScroll.HorizontalOffset - BodyScroll.HorizontalOffset) > 0.5)
        {
            HeaderScroll.ChangeView(BodyScroll.HorizontalOffset, null, null, true);
        }

        // 表体的纵向滚动条**真正占用布局宽度**时，表头要补等宽留白，
        // 否则两边会逐列错位。
        // ★ 留白多少必须实测，不能写死 14px：WinUI 3 的滚动条多数时候是
        //   浮在内容之上的（不占宽度），写死就会让表头右侧凭空多出一条缝 ——
        //   表现就是"最右边那一列的方框没顶到边缘"。
        var reserved = BodyScroll.ActualWidth - BodyScroll.ViewportWidth;
        var pad = reserved > 4 ? reserved : 0d;
        if (Math.Abs(HeaderScroll.Padding.Right - pad) > 0.5)
        {
            HeaderScroll.Padding = new Thickness(0, 0, pad, 0);
        }
    }

    private void ShowInfo(InfoBarSeverity severity, string message)
    {
        PageInfo.Severity = severity;
        PageInfo.Message = message;
        PageInfo.IsOpen = true;
    }

    private void Warn(string message) => ShowInfo(InfoBarSeverity.Warning, message);
}
