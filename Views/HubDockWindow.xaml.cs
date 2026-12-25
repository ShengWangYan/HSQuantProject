using System;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace HensieyeQuant.Views;

/// <summary>桌面悬浮栏有哪三种。</summary>
internal enum HubDockKind
{
    /// <summary>消息（缘由记录）。</summary>
    Messages,

    /// <summary>
    /// 记分（班长在一体机上快速加减分）。
    ///
    /// ★★ 几何规则（2026-10 按用户要求改）：三条栏**竖排钉在桌面右边缘**，
    ///   这条展开时**朝左**长（面板贴在它左侧），另外两条**暂时收起来**
    ///   （见 <see cref="HubDock.SetExpanded"/>）。
    ///   为什么必须收起：面板会占掉右侧一大片，不收就压住另外两条。
    /// ★ 展开面板分三层：上层锁定栏 / 中层卡片横排 / 下层 A–Z（见 RefreshScore）。
    /// </summary>
    Score,

    /// <summary>班级数据（只读表）。</summary>
    Data,
}

/// <summary>
/// 学生端的「桌面悬浮窗」：**紧贴任务栏上方**、屏幕正中的窄栏，点一下向上展开。
///
/// ★ 它是一扇独立的顶层窗口（无边框、不进任务栏、永远置顶，见
///   <see cref="WindowChrome.MakeBarCard"/>）：主窗口最小化 / 缩到托盘时，
///   这条栏仍然留在桌面上 —— 这正是"桌面悬浮窗"的意义。
/// ★ 一条「消息」、一条「班级数据」，同一扇窗按 <see cref="HubDockKind"/> 换内容：
///   · 消息：直接绑那份全局消息集合，来一条就多一行（和首页上那块同一份数据）；
///   · 数据：画的是 <see cref="HubDataTable"/> 那张只读表（与首页右侧那块同一份代码）。
/// ★★ 位置是**固定的**（2026-10 改造）：
///   · 横向：屏幕正中；两条都开就并排（左消息 / 右数据）；
///   · 纵向：**紧贴任务栏上方**（底边 = 工作区下沿）；
///   · 展开时**向上长**（底边不动），所以不会盖住下面的任务栏。
///   ★ 窗口**不能拖动、也没有"自己摆位置"** —— 相关的指针拖动代码与位置记忆
///     已全部移除（没有需要恢复的东西，也就没有"回到默认位置"这类菜单）。
///
/// ★★ 展开时的几何关系（2026-10 再改造，用户明确要求"按钮一动不动、内容全在按钮上方"）：
///   · **内容行在上、窄栏（两个按钮）钉在最下** → 往上长出来的部分全在按钮上方，
///     按钮的屏幕位置一个像素都不动（见 HubDockWindow.xaml 的行定义）；
///   · 横向：并排时两条栏各把自己的**外侧边**钉住（消息向左长、数据向右长），
///     槽位只按"收起的宽度 + 半个空隙"算，**不依赖对方当前有多宽** ——
///     所以任何一条展开 / 收起都**不会推动另一条**，也不会伸到对方那条栏上去挡住按钮
///     （见 HubDock.AnchorSide / AnchorOffsetFor 与 WindowChrome.BarAnchorSide）。
/// ★ 操作：窄栏上的「展开 / 收起」「关闭」都是**原生按钮**。
///   ★ **只有按钮能展开 / 收起**：窄栏本身刻意不接点击事件 ——
///     接了的话点一次按钮会切换两下（按钮一次 + 冒泡上来一次），
///     表现就是"点一次没反应、要点两下"（见 Toggle 的说明）。
/// ★ 展开后的「消息」列表**按住就能滑**（<see cref="Services.DragScroll"/>）；
///   而「班级数据」整块是**按内容自适应**的（窗口长到刚好装下整张表，见 RefreshData），
///   没有滚动条、也不需要滑。
/// </summary>
public sealed partial class HubDockWindow : Window
{
    private static readonly AppState State = AppState.Current;

    /// <summary>收起时的宽度（逻辑像素）—— 够放"消息 · 3 条 · [展开] [×]"。</summary>
    private const double BarWidthDesign = 380;

    /// <summary>收起时的高度：装得下两个 36 高的按钮。</summary>
    private const double BarHeightDesign = 48;

    /// <summary>展开后的高度（**消息**条用；数据条的高度按内容算，见 RefreshData）。</summary>
    private const double ExpandedHeightDesign = 420;

    /// <summary>消息条展开后的宽度（列表一行一条，不用太宽）。</summary>
    private const double MessagesWidthDesign = 460;

    /// <summary>
    /// 数据条展开后的宽度 —— 只在"还没算出来"时兜底（见 RefreshData）：
    /// 数据条的宽度现在是**表格自然宽度**，不再固定 900。
    /// </summary>
    private const double DataWidthDesign = 900;

    /// <summary>
    /// **面板那扇窗**里"内容之外那圈外壳"的水平尺寸（逻辑像素）：
    /// 内容宿主的 10+10 内边距 + Shell 的 1+1 边框 + 一点余量
    /// （见 HubDockPanelWindow.xaml 的 Host / Shell）。
    /// ★ 算**面板窗口**宽度、算给表格的可用宽度**必须用同一个数** ——
    ///   差一点点就会出现"最后一列被裁掉"或者右边多出一条空白。
    /// </summary>
    private const double BodyChromeWidthDesign = 24;

    /// <summary>
    /// 同上，垂直方向：内容宿主的 8+8 内边距 + 2px 边框 + 一点余量。
    /// ★ 不跟着改的后果是**最后一行被裁掉**（面板窗口比内容矮十几像素）。
    /// </summary>
    private const double BodyChromeHeightDesign = 20;

    /// <summary>数据条的最小宽度：再窄，标题行（班级名 + 展开/关闭两个按钮）就要挤了。</summary>
    private const double DataMinWidthDesign = 420;

    /// <summary>窗口与屏幕边之间留的余量（逻辑像素）：别真的顶到屏幕边上。</summary>
    private const double ScreenMarginDesign = 12;

    /// <summary>数据条的最小内容高度（内容很少时别缩成一条缝）。</summary>
    private const double MinBodyHeightDesign = 60;

    /// <summary>记分面板展开后的兜底尺寸（内容算得出来时用算出来的，见 RefreshScore）。</summary>
    private const double ScoreWidthDesign = 900;

    private const double ScoreHeightDesign = 300;

    // ★ 这里原有一个 ScoreCardWidthDesign（一张卡片的固定宽度，280）——
    //   2026-10 改成**竖向展开**后就没有意义了：卡片在竖排的 StackPanel 里
    //   自动撑满面板宽度（面板宽度是固定的 ScorePanelWidthDesign），
    //   再按"每张卡多宽"去算窗口宽度只会算错。所以删掉它。



    /// <summary>
    /// 记分面板的**宽度**（逻辑像素，固定值）。
    ///
    /// ★★ 2026-10 按用户要求改成**竖向展开**：面板就是右边那一条窄高条 ——
    ///   卡片在下面**竖着排**（见 <see cref="RefreshScore"/> 里那个 StackPanel 的方向），
    ///   所以宽度不需要按卡片张数算，用一个固定值（400）就够：
    ///   卡片内容实测约 252（项 92 + 分 ≈30 + 两个 56 的按钮 + 间隙）✓ 放得下。
    /// </summary>
    private const double ScorePanelWidthDesign = 400;

    /// <summary>
    /// 记分面板的**最小**宽度（逻辑像素）。
    /// ★ 竖向展开后 A–Z 会**折行**（见 ScoreLetterRow），所以这个下限只需兜住一张卡片
    ///   （原来的 900 是给"字母排成一行"用的，那会儿才会被裁）。
    /// </summary>
    private const double ScoreMinWidthDesign = 320;

    /// <summary>
    /// **卡片显示区高度下限**（逻辑像素）。
    ///
    /// ★★ 为什么必须有固定高度（2026-10："字母列始终固定、卡片区始终不变，即使没有卡片"）：
    ///   中层若按内容自然高，筛不到人时会缩成一条，A–Z 就被顶上去。
    /// ★ 560 ≈ 五六张卡片竖排；嵌入桌面边缘条时还会按工作区再加高（见 ResolveScoreCardsAreaHeight）。
    /// </summary>
    private const double ScoreCardsAreaHeightDesign = 560;

    /// <summary>
    /// 嵌入边缘条时：工作区高度里扣掉找人框 / 锁定栏 / A–Z / 反馈 / Pivot 外壳后，剩余给卡片区。
    /// </summary>
    private const double ScoreCardsChromeReserveDesign = 420;

    // ★ 这里原有一个 PanelBottomMarginDip（"面板底边离工作区下沿留多少"）——
    //   2026-10 三条栏改成**竖排钉右边缘**之后它就没有意义了：面板不再落在栏的**上方**，
    //   而是贴在**栏的左侧**（见 HubDock.PanelOffsetFor），所以连同它一起删掉了。

    /// <summary>
    /// 展开面板那扇独立窗口（<see cref="HubDockPanelWindow"/>）。
    /// ★ 每条栏各一扇：消息 / 记分 / 班级数据各自"栏 + 面板"两扇窗。
    /// ★ 嵌入桌面边缘条时为 null：内容改写入 <see cref="_embedHost"/>。
    /// </summary>
    private HubDockPanelWindow? _panel;

    /// <summary>嵌入桌面边缘条时的内容宿主（Pivot 页里的 Grid）。</summary>
    private Panel? _embedHost;

    /// <summary>嵌入模式下放开键盘输入时用的宿主窗口（边缘条本身）。</summary>
    private Window? _keyboardOwner;

    /// <summary>
    /// 内容进场时"从下往上滑"的距离（逻辑像素，见 <see cref="_contentHost"/>）。
    ///
    /// ★★ 现在是 **0 = 只淡入、不上滑**（用户明确要求 A）。
    ///   原因是：只要内容在动，就会在按钮附近产生运动像素；用户不接受任何"抖"。
    ///   想恢复"滑上来"的观感，把这个数改回 14 即可（其余代码不用动）。
    /// </summary>
    private const double EntranceSlideDesign = 0;

    private HubDockKind _kind = HubDockKind.Messages;
    private bool _expanded;
    private bool _ready;

    /// <summary>
    /// 「班级数据」条展开后的真实尺寸（逻辑像素，已经乘过 UiScale）——
    /// 由 <see cref="RefreshData"/> 按"内容要多大"算出来，0 = 还没算过（先用设计值兜底）。
    /// </summary>
    private double _dataWidthDesign;
    private double _dataHeightDesign;

    // ----------------------------------------------------------------------
    //  ★★ 窗口尺寸的"逐帧动画"已经**取消**（用户明确要求 B）。
    //
    //  之前那套（60fps 逐帧改窗口大小 + CubicEase）虽然看起来平滑，
    //  但它意味着**每一帧都在重排整个窗口的内容** —— 那是"按钮抖动"最可能的来源。
    //  现在展开 / 收起是**一次到位**：宽度、高度直接摆到目标值，中间没有任何帧。
    //  于是窄栏（两个按钮）在整个过程中一帧都不会被重新布局，绝对静止。
    //
    //  ★ 想恢复动画：把 AnimateWindow / FadeBody 加回来，在 Toggle / OnSheetChanged
    //    里把 ApplyLayout() 换成动画调用即可（git 历史里那一版仍在）。
    // ----------------------------------------------------------------------

    /// <summary>
    /// 展开内容的**宿主**：固定的一个 Grid，一直待在 Body 里，内容往它里面填。
    ///
    /// ★★ 为什么要多这一层：
    ///   进场过渡（<see cref="EntranceThemeTransition"/>）会给元素一个"从下往上滑"的
    ///   **整体位移**（<see cref="EntranceSlideDesign"/>，现在是 0）。万一这个位移不为 0，
    ///   挂在 Body 上就会让 Body 整个（连同它的裁剪框）往下偏 ——
    ///   而窗口是贴底向上长的，Body 的下边缘本来就贴着窄栏，
    ///   这一偏就会把**按钮的上半截盖住**（里面还叠着正在淡入的表格线），
    ///   表现就是"点了展开，按钮在抖"。
    ///   挂在宿主上：位移只发生在 Body 的裁剪框**内部**，越界部分被 Body 的 Clip 裁掉。
    ///
    /// ★ 宿主只在"从隐到显"那一下播过渡，所以收起时要跟着 Body 一起置为 Collapsed
    ///   （见 ApplyVisualState）；内容反复重画（比如来新消息）不会重播。
    /// </summary>
    private readonly Grid _contentHost;

    public HubDockWindow()
    {
        InitializeComponent();

        // 任务栏里看不到它（IsShownInSwitchers=false），标题只是给系统一个交代
        Title = "Hensieye";

        // ★★ 展开的内容**不许画到自己的框外面**。
        //   为什么非裁不可：展开 / 收起时窗口的高度是逐帧变的，中间那些帧里
        //   "内容那一行"只有几十像素高，而内容（表格）是"顶对齐 + 按内容高度"摆的 ——
        //   Grid 默认**不裁剪**子元素，于是表格会越过窄栏画出来：
        //   那一刻按钮上浮着一层淡淡的表格线，看着就像**按钮在抖**（用户报的正是这个）。
        //   ★ 裁掉之后：内容只在框内呈现，越界的一律看不见。
        // ★★ 2026-10-15 改：**只改那个几何体自己的 Rect，不再每帧新建一个**。
        //   展开 / 收起时窗口高度是逐帧变的，原来每一帧都 new 一个 RectangleGeometry ——
        //   白白给 GC 添垃圾（尤其拖动时它和别的重活叠在一起）。
        //   Rect 本身是依赖属性，改它照样会立刻重新裁剪，效果一模一样。
        Body.Clip = new RectangleGeometry();
        Body.SizeChanged += (_, e) =>
        {
            try
            {
                if (Body.Clip is RectangleGeometry clip)
                {
                    clip.Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
                }
            }
            catch
            {
                // 裁不了最多是内容多画一点，不影响功能
            }
        };

        // ★★ 内容宿主：进场过渡挂它身上（见 _contentHost 的说明），内容都往它里面填。
        _contentHost = new Grid
        {
            Transitions = new TransitionCollection
            {
                new EntranceThemeTransition { FromVerticalOffset = UiScale.D(EntranceSlideDesign) },
            },
        };

        Body.Children.Add(_contentHost);

        Closed += (_, _) =>
        {
            try { State.Messages.Items.CollectionChanged -= OnMessagesChanged; } catch { }
            try { HubDataTable.Changed -= OnSheetChanged; } catch { }
        };
    }

    /// <summary>这条栏是「消息」还是「班级数据」。</summary>
    /// <remarks>
    /// ★ internal 而不是 public：<see cref="HubDockKind"/> 只在程序集内部用
    ///   （XAML 编译器要求这个窗口类是 public，但它的成员不必都是 public）。
    /// </remarks>
    internal HubDockKind Kind => _kind;

    /// <summary>
    /// **本窗口**（窄栏那扇）要多大。
    ///
    /// ★★ 永远只有收起时那么大（2026-10 按用户要求）：展开后的内容在
    ///   **另一扇独立窗口**里（<see cref="HubDockPanelWindow"/>）——
    ///   所以这扇窗一辈子不长个儿：按钮既不挪位、也不跟着变宽，
    ///   而面板浮在它**上沿之上**。
    /// </summary>
    public double WidthDesign => UiScale.D(BarWidthDesign);

    public double HeightDesign => UiScale.D(BarHeightDesign);

    /// <summary>
    /// **面板那扇窗**要多大（逻辑像素；0 = 这条栏还没算过，用设计值兜底）。
    /// ★ 尺寸由各 Refresh* 按内容算出来（消息 / 数据 / 记分各算各的）——
    ///   这里只是把它们已经算好的值转发出去。
    /// </summary>
    internal double PanelWidth => _kind switch
    {
        HubDockKind.Messages => UiScale.D(MessagesWidthDesign),
        HubDockKind.Score => _scoreWidthDesign > 0 ? _scoreWidthDesign : UiScale.D(ScoreWidthDesign),
        _ => _dataWidthDesign > 0 ? _dataWidthDesign : UiScale.D(DataWidthDesign),
    };

    /// <summary>面板那扇窗要多高（同上）。</summary>
    internal double PanelHeight => _kind switch
    {
        HubDockKind.Score => _scoreHeightDesign > 0 ? _scoreHeightDesign : UiScale.D(ScoreHeightDesign),
        HubDockKind.Data => _dataHeightDesign > 0 ? _dataHeightDesign : UiScale.D(ExpandedHeightDesign),
        _ => UiScale.D(ExpandedHeightDesign),
    };

    /// <summary>建好内容并显示（由 <see cref="HubDock"/> 调）。</summary>
    internal void Init(HubDockKind kind)
    {
        _kind = kind;

        var messages = kind == HubDockKind.Messages;
        var score = kind == HubDockKind.Score;

        BarTitle.Text = Loc.T(messages ? "nav.messages" : score ? "hub.score" : "hub.data");

        // 图标：消息 = Message、记分 = Edit、班级数据 = ViewAll（都是系统字体里就有的字形）
        BarGlyph.Glyph = messages ? "\uE8BD" : score ? "\uE70F" : "\uE8A9";
        ToolTipService.SetToolTip(Bar, Loc.T("hub.dockTip"));
        ToolTipService.SetToolTip(ToggleButton, Loc.T("hub.dockTip"));

        // ★ Body 的内边距也按屏幕缩放：XAML 里写死的 10 在高分屏上偏小，
        //   而且"算窗口尺寸"时用的就是这几个数（见 BodyChromeWidthDesign）——
        //   两边必须是同一个值，否则会出现"最后一列被裁"或右边多一条空白。
        // ★ 下方 0：紧挨着下面的窄栏（内容与按钮之间的空隙由 Body 的上边距与分界来体现，
        //   不要在下边再垫一层 —— 那会让内容看着离按钮很远）。
        Body.Padding = new Thickness(UiScale.D(10), UiScale.D(6), UiScale.D(10), 0);

        // ★★ 窄栏的高度**写死**（= 收起时的窗口高 - 上下各 1px 边框），不再靠内容撑：
        //   否则它的高度要由"标题 / 概要文字 / 两个按钮"量出来 ——
        //   窗口一被重新布局（展开 / 收起、数据变化都会），它就要重新量一遍，
        //   只要有一次量出来差 1px，按钮就会跟着抖一下。
        //   写死之后，按钮的位置只由"窗口底边"决定，而窗口底边是展开 / 收起时唯一不动的边。
        Bar.Height = UiScale.D(BarHeightDesign - 2);

        if (messages)
        {
            // 消息是**同一份全局集合**：老师那边一操作，这条栏跟着变
            State.Messages.Items.CollectionChanged += OnMessagesChanged;
        }
        else
        {
            // 数据表读到了新的一份就重画（可能是在首页那边触发的）
            HubDataTable.Changed += OnSheetChanged;
        }

        // ★★ 展开面板是**另一扇窗**（2026-10 按用户要求）：这里建好它，
        //    并把"本栏关了它也关"接上 —— 否则关掉栏会留下一块孤儿面板浮在桌面上。
        try
        {
            _panel = new HubDockPanelWindow();
            _panel.Init(this);

            Closed += (_, _) =>
            {
                try { _panel?.Close(); } catch { }
                _panel = null;

                // 栏都没了，同步定时器也要停（它的队列是界面线程的，不停会一直空转）
                StopScoreSync();
            };
        }
        catch
        {
            // 面板建不出来：展开就没内容可看（记一行，一体机上好定位）
            StartupLog.Write("悬浮栏：面板窗口没建出来，展开将没有内容");
        }

        _ready = true;

        ApplyLayout();
        Refresh();
        WindowChrome.ShowWithoutFocus(this);

        // ★★ 「桌面守候」（2026-10 按用户要求）：盯着前台窗口 ——
        //    桌面空闲才露着；有程序窗口在就先藏起来（连面板），回到桌面再自己回来。
        //    ★ 建好之后**立刻按现状设一遍**：这会儿要是正被别的窗口挡着，
        //      不必先露一下再被定时器收走（那会闪一下）。
        HubDock.StartDesktopWatch(DispatcherQueue);
        HubDock.ApplyDesktopVisibility(force: true);
    }

    /// <summary>
    /// 按当前展开状态把窗口**一次摆到位**（宽度、高度、内容显隐全在这一下完成）。
    ///
    /// ★★ 这里**不做动画**（用户明确要求 B）：一次摆位到位，中间没有任何帧 ——
    ///   于是窄栏（两个按钮）在整个展开 / 收起过程中**一帧都不会被重新布局**，绝对静止。
    ///   原先那套"按 60fps 逐帧改窗口大小"的动画已经移除（见上面那段说明）。
    /// ★ 贴底 + 向上长：见 <see cref="WindowChrome.MakeBarCard"/> 的 anchorBottom。
    /// </summary>
    public void ApplyLayout()
    {
        if (!_ready) return;

        ApplyVisualState();

        var side = HubDock.AnchorSide(this);
        var offset = HubDock.AnchorOffsetFor(this);
        var rowTop = (int)Math.Round(HubDock.RowTopDip(this));

        try
        {
            WindowChrome.MakeBarCard(this,
                (int)Math.Round(WidthDesign),
                (int)Math.Round(HeightDesign),
                offset,
                // ★★ 2026-10 按用户要求：三条栏**竖排钉在桌面右边缘**。
                //    marginDip 现在的含义是"离工作区**上沿**多远"（因为 anchorBottom: false
                //    = 顶边钉住），每一行由 RowTopDip 算；横向由 Right 锚法钉住右边缘。
                marginDip: rowTop,
                anchorBottom: false,     // ★ 顶边钉住（原来是"贴任务栏上沿、向上长"）
                anchorSide: side);       // ★ 右边缘钉住 → 变宽时只朝左长
        }
        catch
        {
            // 摆不到位最多是位置不好看，不影响功能
        }

        // ★★ 面板是**另一扇窗口**（HubDockPanelWindow）：窄栏只把"尺寸 + 锚点"告诉它，
        //    它自己摆到本栏的**上沿之上**（底边让出"栏高 + 一道缝"）。
        _panel?.ApplyLayout((int)Math.Round(PanelWidth), (int)Math.Round(PanelHeight));

        LogLayout(side, offset);
    }

    /// <summary>
    /// 刷新与**状态**有关的外观：箭头、文字、内容的显隐、以及窄栏的宽度与贴边。
    ///
    /// ★ 与窗口几何分开：几何由 <see cref="ApplyLayout"/> 一次摆到位，
    ///   这里只管"内容怎么呈现"—— 两件事各自改各自的，好读也互不打断。
    /// </summary>
    /// <param name="updateBody">要不要顺带按状态显隐内容。</param>
    private void ApplyVisualState(bool updateBody = true)
    {
        Chevron.Glyph = _expanded ? "\uE70E" : "\uE70D";
        ToggleText.Text = Loc.T(_expanded ? "hub.dockCollapse" : "hub.dockExpand");

        if (updateBody)
        {
            Body.Opacity = 1;   // 展开时的淡入由内容宿主的进场过渡负责（只动透明度、不动位置）
            Body.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;

            // ★ 内容宿主跟着一起显隐：它的进场过渡**只在"从隐到显"那一下播**，
            //   所以收起来时也必须一起置为 Collapsed，下次展开才会再播一遍。
            _contentHost.Visibility = Body.Visibility;
        }

        // ★★ 窄栏（图标 + 标题 + 「展开 / 收起」+ 「关闭」）**永远撑满窗口** ——
        //    展开 / 收起两种状态下几何**逐像素一致**，所以栏里的标题一动不动
        //    （2026-10 按用户要求："展开后悬浮按钮中的标题不许变位"）。
        //
        // ★ 以前为什么会变位：这扇窗的客户区宽 = BarWidthDesign，而 Shell 还带着
        //   1px 边框 → 真正可用的是 BarWidthDesign − 2。收起时栏是 Stretch（正好 378），
        //   展开时却给了 Width = 380 并且右对齐 → 栏整体往左多出 2px，
        //   里面的标题与图标跟着往左挪，× 还会顶到右边框上。
        //   ★ 旁证：同一个方法里的 Bar.Height 写的就是 BarHeightDesign − 2 —— 宽度漏减了那 2px。
        // ★ 现在窗口尺寸是**恒定**的（展开的内容在另一扇窗口 HubDockPanelWindow 里，
        //   见 WidthDesign / HeightDesign），所以栏不必再区分展开 / 收起：
        //   一律不设宽度、撑着窗口走 —— 也就没有"两个状态下宽度差 2px"这回事了。
        try
        {
            Bar.ClearValue(FrameworkElement.WidthProperty);
            Bar.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        catch
        {
            // 设不上也只是栏宽跟着窗口走，不影响功能
        }
    }

    /// <summary>
    /// 记一行布局日志：一体机上"栏没出来 / 位置不对 / 按钮动了"时，靠它定位。
    /// </summary>
    /// <summary>
    /// 「记分」面板展开后的真实尺寸（逻辑像素，已乘 UiScale）——
    /// 由 <see cref="RefreshScore"/> 按内容算出来，0 = 还没算过（先用设计值兜底）。
    /// ★ 宽度 = 横排卡片要多少；高度 = 三层（锁定栏 / 卡片 / A–Z）量出来的。
    /// </summary>
    private double _scoreWidthDesign;

    private double _scoreHeightDesign;

    /// <summary>
    /// 当前按哪个字母筛人（`A`–`Z`，或 <see cref="Services.Pinyin.Other"/> 那一栏）。
    /// `'\0'` = 不筛（全都在）。
    /// ★ 再点一次同一个字母 = 取消筛选（见 ScoreLetterRow）。
    /// </summary>
    private char _scoreLetter = '\0';

    /// <summary>
    /// 收起时的宽度（逻辑像素，已乘 UiScale）。
    /// ★ <see cref="HubDock"/> 排三条栏时要用它算槽位（面板贴栏左侧也要用它）。
    /// </summary>
    internal static double BarWidthDip => UiScale.D(BarWidthDesign);

    /// <summary>收起时的高度（逻辑像素，已乘 UiScale）：竖排时按它算每一行的位置。</summary>
    internal static double BarHeightDip => UiScale.D(BarHeightDesign);

    /// <summary>栏的中文名（日志、提示里都用它，别在各处再写一遍三元表达式）。</summary>
    internal static string KindName(HubDockKind kind) => kind switch
    {
        HubDockKind.Messages => "消息",
        HubDockKind.Score => "记分",
        _ => "班级数据",
    };

    private void LogLayout(WindowChrome.BarAnchorSide side, int offset)
    {
        try
        {
            var position = AppWindow.Position;

            StartupLog.Write(string.Format("[dock] {0}栏 {1:0}×{2:0}，锚点 {3}（偏移 {4}），位置 ({5},{6})",
                KindName(_kind),
                WidthDesign, HeightDesign, side, offset, position.X, position.Y));
        }
        catch
        {
            // 记不下来无妨
        }
    }

    /// <summary>刷新栏上的概要文字与展开内容。</summary>
    public void Refresh()
    {
        if (!_ready) return;

        if (_kind == HubDockKind.Messages) RefreshMessages();
        else if (_kind == HubDockKind.Score) RefreshScore();
        else RefreshData();
    }

    // ============================================================
    //  交互
    // ============================================================

    private void Toggle_Click(object sender, RoutedEventArgs e) => Toggle();

    /// <summary>
    /// 展开 / 收起。
    ///
    /// ★★ 只由窄栏上那个「展开 / 收起」按钮进来（2026-10 修 bug）：
    ///   原来整条窄栏也挂了 Tapped 调这个方法，结果点一次按钮会**切换两下** ——
    ///   按钮的 Click 先展开，紧接着 Tapped 冒泡到窄栏又收起，
    ///   表现就是"点展开按钮没反应、要点两下才展开"。
    ///   现在窄栏不接点击事件，一下就是一下。
    ///
    /// ★ 展开 / 收起是**一步到位**的（2026-10 按用户要求定稿）：
    ///   · 窗口尺寸 / 位置：一次摆到位，**不做逐帧动画** ——
    ///     这样窄栏（两个按钮）在整个过程中一帧都不会被重新布局，绝对静止；
    ///   · 内容：只做**淡入**（原生 <c>EntranceThemeTransition</c>，滑动距离为 0，
    ///     见 <see cref="EntranceSlideDesign"/>）—— 按钮附近不产生任何运动像素。
    /// </summary>
    private async void Toggle()
    {
        _expanded = !_expanded;

        // ★★ 记分面板是**横着长**的（三层布局，见 RefreshScore）：展开期间把另两条栏
        //    **暂时收起来**（用户选的方案 A）—— 不收的话它一横向变宽就会压住并排的另两条。
        //    收起记分面板时再还原（HubDock.SetScoreExpanded(false)）。
        // ★★ 谁展开，另两条就让位（2026-10 按用户要求："不遮挡主要内容"）——
        //   竖排钉右边缘之后，任何一条的面板都会占掉右侧一大片。
        HubDock.SetExpanded(_kind, _expanded);

        // ★ 收起时把**面板那扇窗**也藏起来（它与窄栏是两扇独立的窗；
        //   展开时由 Refresh → Fill → 面板自己 ShowContent 显示，见 HubDockPanelWindow）。
        if (!_expanded) _panel?.HidePanel();

        // ★ 展开期间"跟着表格走"：每几秒问一次服务器（学生端默认没人在轮询，
        //   不这样名次会停在打开那一刻，见 SyncScoreAsync）。
        if (_kind == HubDockKind.Score)
        {
            if (_expanded) StartScoreSync();
            else StopScoreSync();
        }

        // 展开"班级数据"时顺手从服务器取一次最新的（首页没打开过时这里才有数据）
        if (_expanded && _kind == HubDockKind.Data) await EnsureDataAsync();

        // 展开"记分"时同样先确保手里有名单（没读过就从服务器读一次，见 EnsureScoreAsync）
        if (_expanded && _kind == HubDockKind.Score) await EnsureScoreAsync();

        // ★ 顺序：**先备内容、再一次摆到位**。
        //   Refresh 会（数据条的）按内容量出"窗口该多大"，随后 ApplyLayout 直接摆过去。
        if (_expanded)
        {
            Body.Opacity = 1;
            Body.Visibility = Visibility.Visible;   // 亮出来 → 内容宿主的进场过渡开始播（只淡入）
            Refresh();
        }

        // ★★ 一步到位（用户明确要求 B：不要窗口尺寸动画）：
        //   宽度 / 高度直接设到目标值，中间没有任何帧 ——
        //   窄栏（两个按钮）因此**一帧都不会被重新布局**，绝对静止。
        //   （收起时这里同时把窗口收回去、并把内容藏起来，见 ApplyVisualState。）
        ApplyLayout();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => HubDock.Set(_kind, false);

    private void OnMessagesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        Refresh();

    /// <summary>
    /// 数据换了一份（也可能是在首页那边触发的）→ 重画，并把窗口按新内容一次调到新尺寸。
    ///
    /// ★★ 记分面板例外（2026-10 查 bug 时改）：它展开时**只换卡片那一层**，不整块重画。
    ///   原因：那个 5 秒一次的"跟着表格走"同步（见 <see cref="SyncScoreAsync"/>）拉回新数据后
    ///   也会走到这里 —— 整块重画会把「**找人**」输入框整个换掉，
    ///   于是**用户正在打字时，每 5 秒就被打断一次**（光标丢、后面打的字进不去）。
    ///   这正是"找人框有问题"的根子。
    ///   ★ 只换卡片之后：名次顺序与分数照常实时变（它们就在卡片里），
    ///     而输入框、A–Z、面板尺寸一律不动（顺带满足"窗口大小固定"那条要求）。
    /// </summary>
    private void OnSheetChanged()
    {
        if (_kind == HubDockKind.Score && _expanded)
        {
            // 概要（班级名）也跟着更新一下；尺寸不动 —— 面板大小按整份名单算，与数据无关
            if (HubDataTable.ClassName.Length > 0) BarInfo.Text = HubDataTable.ClassName;

            // ★★ 就地改那几个数字（2026-10 按用户要求"操作即变、不要延迟"）：
            //    这里原来调 RefreshScoreCards() —— 每记一分就把整层卡片重建一遍
            //    （每张卡里都有 ComboBox，建控件很贵），点得快就像"卡住不动"。
            //    现在：数字立刻变（RefreshScoreValues），**顺序**等停手后重排一次
            //    （ScheduleScoreSettle）—— 名次晚半秒跟上，手感是即时的。
            // ★★ 只就地改那几处文字（2026-10 按用户要求）：
            //    这里以前还会在 600ms 后**整层重建卡片**（ScheduleScoreSettle）——
            //    重建会把每张卡里的下拉选中项、滚动位置、焦点全部重置，
            //    也正是"改了某个学生的分、整列卡片都闪一下"的来源。现在不重建。
            //    ★ 代价（也是用户要的）：卡片的先后顺序保持在打开这一刻 ——
            //      分数变了但顺序不跟着跳，其它卡片的状态就完全不受影响；
            //      顺序会在重新打开面板 / 换筛选 / 换字母时重排一次。
            RefreshScoreValues();
            return;
        }

        Refresh();
        ApplyLayout();
    }

    // ============================================================
    //  内容
    // ============================================================

    private void RefreshMessages()
    {
        var items = State.Messages.Items;

        BarInfo.Text = items.Count > 0
            ? string.Format(Loc.T("hub.dockCount"), items.Count)
            : Loc.T("hub.dockEmpty");

        if (!_expanded) return;

        var host = new StackPanel { Spacing = 10 };

        if (items.Count == 0)
        {
            host.Children.Add(Hint(Loc.T("nav.messagesEmpty")));
        }
        else
        {
            foreach (var item in items)
            {
                host.Children.Add(MessageRow(item));
            }
        }

        Fill(new ScrollViewer
        {
            Content = host,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
        });
    }

    /// <summary>展开时若还没有数据，就从服务器取一次（与首页右侧那块同一份代码）。</summary>
    private async Task EnsureDataAsync()
    {
        try
        {
            BarInfo.Text = Loc.T("hub.dataLoading");
            await HubDataTable.ReloadAsync(State.Auth);
        }
        catch
        {
            // 取不到就照现在的样子显示（RefreshData 会给一句提示）
        }
    }

    /// <summary>
    /// 「班级数据」展开后的内容：**窗口按内容自适应，不套任何滚动条**（2026-10 改造）。
    ///
    /// ★★ 为什么把滚动条整个去掉：
    ///   以前这块是"窗口固定 900×420 + 双向滚动条"。而这张表实际只有六七列、
    ///   二十几行 —— 于是必然出现两种难看：**右边先冒出一条滚动条压住最后一列的字**，
    ///   或者纵向一条滚动条把最上面几行挤出去。用户要的是"全部内容完整显示"。
    ///
    /// ★ 现在的算法（先宽后高，各算一次）：
    ///   ① 宽度 = 表格的自然宽度（每列基准宽之和）+ 那圈内边距与边框；
    ///      超过屏幕工作区就夹到工作区（此时表格自己的 FitWidths 会把列按比例压一压，
    ///      仍然是一屏摆下，不会出现横向滚动条）；
    ///   ② 高度 = 表头 + 每个学生行的**实测高度**（Measure 一遍，不是估的）；
    ///      超过工作区就夹住 —— 那种情况只可能在"一个班五十多人 + 屏幕很矮"时出现；
    ///   ③ 两个值算完写进 <see cref="_dataWidthDesign"/><see cref="_dataHeightDesign"/>，
    ///      窗口按它们重排（贴底向上长，见 ApplyLayout）。
    ///
    /// ★ 悬浮窗改为「一位学生一张卡」（见 <see cref="HubDataTable.BuildStudentCards"/>）；
    ///   首页右侧那块仍用 <see cref="HubDataTable.Render"/> 表格。
    /// </summary>
    private void RefreshData()
    {
        if (HubDataTable.ClassName.Length > 0) BarInfo.Text = HubDataTable.ClassName;

        if (!_expanded) return;

        var area = WindowChrome.WorkAreaRectDip(this);
        var margin = UiScale.D(ScreenMarginDesign);
        var side = HubDock.AnchorSide(this);
        var anchor = HubDock.AnchorXDip(this, area);

        // ★ 可用宽度＝"锚点"到那一侧屏幕边还剩下多少（展开只朝一边长，见 AnchorSide）：
        //   并排时左边那条只向左长、右边那条只向右长；单条居中时两边都能用。
        var room = side switch
        {
            WindowChrome.BarAnchorSide.Left => area.Right - margin - anchor,
            WindowChrome.BarAnchorSide.Right => anchor - area.X - margin,
            _ => area.Width - margin * 2,
        };

        // 长条卡：字段完整换行；嵌入边缘条时外层可上下滑看全班
        var width = UiScale.D(ScorePanelWidthDesign);
        width = Math.Max(width, UiScale.D(DataMinWidthDesign));
        if (room > 0) width = Math.Min(width, room);

        var bodyWidth = Math.Max(0, width - UiScale.D(BodyChromeWidthDesign));
        var cards = HubDataTable.BuildStudentCards();
        var content = cards ?? (UIElement)Hint(Loc.T("hub.dataEmpty"));

        Fill(content);

        var bodyHeight = UiScale.D(MinBodyHeightDesign);
        try
        {
            content.Measure(new Windows.Foundation.Size(bodyWidth, double.PositiveInfinity));
            if (content.DesiredSize.Height > 0) bodyHeight = content.DesiredSize.Height;
        }
        catch
        {
            // 量不出来就按最小高度走
        }

        var height = UiScale.D(BarHeightDesign) + bodyHeight + UiScale.D(BodyChromeHeightDesign);
        if (area.Height > 0) height = Math.Min(height, Math.Max(0, area.Height - margin));
        height = Math.Max(height, UiScale.D(BarHeightDesign + MinBodyHeightDesign));

        _dataWidthDesign = width;
        _dataHeightDesign = height;

        try
        {
            StartupLog.Write(string.Format(
                "[dock] 数据条（长条卡·完整字段）：{0} 人，内容高 {1:0} → 窗口 {2:0}×{3:0}（工作区 {4:0}×{5:0}）",
                HubDataTable.Sheet?.Students.Count ?? 0,
                bodyHeight, width, height, area.Width, area.Height));
        }
        catch
        {
            // 记不下来无妨
        }
    }

    /// <summary>记分卡片区实际高度：下限 + 嵌入边缘条时按工作区尽量加高。</summary>
    private double ResolveScoreCardsAreaHeight()
    {
        var floor = UiScale.D(ScoreCardsAreaHeightDesign);
        try
        {
            var area = WindowChrome.WorkAreaRectDip(_keyboardOwner ?? this);
            if (area.Height <= 0) return floor;

            var reserve = UiScale.D(_embedHost is not null
                ? ScoreCardsChromeReserveDesign
                : 300);
            return Math.Max(floor, area.Height - reserve);
        }
        catch
        {
            return floor;
        }
    }

    // ============================================================
    //  「记分」条（2026-10 新增）
    // ------------------------------------------------------------
    //  为什么要有它：班长在一体机上最常做的第三件事 —— 有人说话/做好事，就地加一分。
    //  原来只能"进量化表 → 找人 → 点那一格"，两个界面来回切太慢。
    //
    //  ★★ 几何（2026-10 按用户要求改）：**横向展开、居中**，展开期间另两条栏
    //     **暂时收起来**（见 HubDock.SetScoreExpanded）——
    //     三条栏是并排的，不收的话它一横向变宽就会压住旁边两条。
    //  ★★ 展开面板分三层：上层「锁定那一栏」/ 中层「学生卡片横排」/ 下层「A–Z」。
    //  ★★ 记分本体走 Services/ScoreWriter（唯一的记分入口）：
    //     流水、学生端上报、待重放、重算名次、标脏、广播全在它里面，
    //     所以"这里加的"和"量化表页加的"完全一致，也不会互相覆盖。
    //  ★ 当前记分项固定为「日常」：那是最常用的一项。要改项 / 写缘由是下一轮的事。
    // ============================================================

    /// <summary>
    /// 最多显示几张卡片（再多就靠"找人"框或下面的 A–Z 缩）。
    /// ★ 卡片是**横向**排的，所以这个上限防的是"窗口宽到屏幕外"；
    ///   真超了还有中层那个横向滚动。
    /// </summary>
    private const int MaxScoreListDesign = 80;

    /// <summary>"找人"框里的字（重画时要留着，否则每刷一次就清空）。</summary>
    private string _scoreFind = "";

    /// <summary>最近一次记分的反馈文字，让人知道刚才那一下有没有真的记上。</summary>
    private string _scoreNote = "";

    /// <summary>
    /// **默认**记分项（默认「日常」；可在下拉里切到自定义考核项）。
    /// ★ 每位学生的卡片里还能各自改（见 <see cref="_scoreItemOf"/>）——
    ///   卡片里那个才是"这张卡现在算哪一项"，这里的只是"新卡片的初始项"。
    /// ★ 不持久化：每次打开软件回到「日常」—— 那是最常用的一项。
    /// </summary>
    private string _scoreKey = ClassQuant.KeyDaily;

    /// <summary>
    /// 每位学生**卡片内自己选**的记分项（没选过就用默认 <see cref="_scoreKey"/>）。
    /// ★ 键是学生 id：同一张卡反复加减都用它，切到别的学生互不影响。
    ///   这就是用户要的"卡片内设置出常量"。
    /// </summary>
    private readonly System.Collections.Generic.Dictionary<long, string> _scoreItemOf = new();



    /// <summary>
    /// 卡片那一层（中层）本身 —— 打字筛选时要**只换它的孩子**，不能整块重画
    /// （见 <see cref="RefreshScoreCards"/>）。
    /// </summary>
    private StackPanel? _scoreCards;

    /// <summary>
    /// 底部那行反馈（`张三 日常 +1 → 9`）。
    /// ★ 留一个字段是为了**按加减时只改这行文字**，不用整块重画面板
    ///   （整块重画会重建输入框与字母行、还会挪窗口 —— 那就是用户感觉到的卡顿）。
    /// </summary>
    private TextBlock? _scoreNoteText;

    /// <summary>
    /// 每张卡片里"分数"那一格的**就地刷新动作**（键 = 学生 id）。
    ///
    /// ★★ 为什么要有它（2026-10 按用户要求："所有数据实时同步、操作即变、不会有延迟"）：
    ///   "数据变了"那条广播（<see cref="SheetSession.Changed"/> → <see cref="OnSheetChanged"/>）
    ///   原来走的是 <see cref="RefreshScoreCards"/> —— 把整层卡片清掉重建一遍；
    ///   而**每张卡里都有一个 ComboBox**（建控件本身就贵），连续点 ± 时每一下都来一遍，
    ///   手感就是"点了半天才反应"。
    ///   现在这一步只是几次字符串赋值（几十微秒）：**按下那一刻数字就变了**，
    ///   不重建任何控件、不量高度、不动窗口。
    /// ★ 顺序（名次）晚一点跟上：见 <see cref="ScheduleScoreSettle"/>。
    /// </summary>
    private readonly System.Collections.Generic.Dictionary<long, Action> _scoreValueRefresh = new();

    /// <summary>停手之后把卡片按新名次重排一次的定时器（见 <see cref="ScheduleScoreSettle"/>）。</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _scoreSettleTimer;

    /// <summary>
    /// 只把卡片里那几个分数**就地**改成最新值 —— 不重建控件、不量高、不动窗口。
    /// ★ 每记一分、每次收到"数据变了"的广播都走它（便宜到可以忽略）。
    /// </summary>
    private void RefreshScoreValues()
    {
        if (_scoreValueRefresh.Count == 0) return;

        try
        {
            foreach (var refresh in _scoreValueRefresh.Values) refresh();
        }
        catch
        {
            // 个别格子刷不动无妨：下一次整层重建会修正
        }
    }

    /// <summary>
    /// 记完一分、或收到"数据变了"之后，**等手停下来**再把卡片按新名次重排一遍。
    ///
    /// ★ 为什么不当场重排：卡片顺序 = 表格里的名次，名次一变就得整层重建（连 ComboBox）——
    ///   连续点「+1」时那正是"点了半天才动一下"的来源。
    /// ★ 现在：数字在按下那一刻就变了（<see cref="RefreshScoreValues"/>），
    ///   顺序等停手 600ms 后重排一次 —— 顺序晚半秒没人会盯着看，但手感是即时的。
    /// </summary>
    private void ScheduleScoreSettle()
    {
        try
        {
            if (_scoreSettleTimer is null)
            {
                _scoreSettleTimer = DispatcherQueue.CreateTimer();
                _scoreSettleTimer.Interval = TimeSpan.FromMilliseconds(600);
                _scoreSettleTimer.IsRepeating = false;
                _scoreSettleTimer.Tick += (_, _) =>
                {
                    _scoreSettleTimer?.Stop();

                    if (_kind == HubDockKind.Score && _expanded) RefreshScoreCards();
                };
            }

            _scoreSettleTimer.Stop();     // 重新计时：手不停就一直不重排
            _scoreSettleTimer.Start();
        }
        catch
        {
            // 起不来就退回"不重排"：数字照样是即时的
        }
    }

    /// <summary>
    /// 「防误触」锁：锁上之后大加减**点不动**（一体机放在讲台上，防别人乱点加分）。
    ///
    /// ★ 不持久化：重开软件就是解锁状态 —— "顺手锁一下"是临时动作，
    ///   不该第二天开机还锁着、让人以为坏了。
    /// ★ 只是防误触，不是权限：解锁就是再点一下那把锁。
    /// </summary>
    // ★★ 2026-10 按用户要求：这把锁改成**全局**的 —— 存在 SheetSession（唯一写入者）上，
    //    于是"记分面板锁上 ⇒ 软件里的表格也一起锁"（生效点见 ScoreWriter.Step 与
    //    ClassQuantPage.StepCellValue）。
    //    ★ 这里保留同名转发属性（与本工程里 _sheet / _className / _dirty 一个写法）——
    //      面板里原有的那些调用点（按钮灰不灰、锁上那行字、ApplyScore 兜底）一个字都不用改。
    private bool _scoreLocked
    {
        get => SheetSession.Locked;
        set => SheetSession.Locked = value;
    }

    /// <summary>展开时若手里还没有名单，就从服务器取一次（与首页 / 数据条同一份数据）。</summary>
    private async Task EnsureScoreAsync()
    {
        try
        {
            if (SheetSession.Sheet is null)
            {
                BarInfo.Text = Loc.T("hub.dataLoading");
                await HubDataTable.ReloadAsync(State.Auth);
            }
        }
        catch
        {
            // 取不到就照现在的样子显示（RefreshScore 会给一句提示）
        }
    }

    // ============================================================
    //  「记分面板跟着表格走」（2026-10 按用户要求）
    // ------------------------------------------------------------
    //  卡片顺序 = 表格里的名次（见 OrderedByRank），要**实时**跟得上：
    //    · 自己在这一页加点分 → ScoreWriter 已经广播，立刻重画 ✓；
    //    · 老师端在别处改分 → 得有人去问服务器。
    //  ★ 学生面板里**没有量化表页**（那一页是班主任端才建的），
    //    也就没人替它轮询 —— 所以这里自己盯着：展开期间每几秒拉一次最新那份。
    // ============================================================

    /// <summary>同步间隔（秒）：别处改分，这里最多这么久就跟着变。</summary>
    private const int ScoreSyncSeconds = 5;

    /// <summary>
    /// 展开期间用的"跟着表格走"定时器。
    /// ★ 类型要**全限定**：这个文件没有 `using Microsoft.UI.Dispatching;`，
    ///   写裸名会 CS0246（而且会连锁把 XAML 编译器一起带崩，看起来像别处错了）。
    /// </summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _scoreSyncTimer;

    private void StartScoreSync()
    {
        try
        {
            if (_scoreSyncTimer is null)
            {
                _scoreSyncTimer = DispatcherQueue.CreateTimer();
                _scoreSyncTimer.Interval = TimeSpan.FromSeconds(ScoreSyncSeconds);
                _scoreSyncTimer.IsRepeating = true;
                _scoreSyncTimer.Tick += (_, _) => _ = SyncScoreAsync();
            }

            _scoreSyncTimer.Start();
        }
        catch
        {
            // 起不来最多是"不自动跟新"，不影响记分本身
        }
    }

    private void StopScoreSync()
    {
        try { _scoreSyncTimer?.Stop(); } catch { }
    }

    /// <summary>
    /// 拉一次最新的表（顺序与分数都跟着变）。
    /// ★ 两个"别动"的判据：
    ///   · 面板已经收起 → 不用管；
    ///   · 本机还有**没落盘的改动**（SheetSession.Dirty）→ 拉回来的服务端那版会把本机
    ///     这一版冲掉（正因为如此，量化表页的轮询也有同一道闸）。
    /// </summary>
    private async Task SyncScoreAsync()
    {
        try
        {
            if (!_expanded || _kind != HubDockKind.Score) return;
            if (SheetSession.Dirty) return;

            await HubDataTable.ReloadAsync(State.Auth);
        }
        catch
        {
            // 断网 / 服务端抽风：下一次 Tick 再试，界面上什么都不用说
        }
    }

    /// <summary>
    /// 「记分」展开后的内容（竖着排：找人 → 名单 → 大加减 → 反馈）。
    /// 高度按内容量出来（与数据条同一套算法，见 <see cref="RefreshData"/>）。
    /// </summary>
    private void RefreshScore()
    {
        var sheet = SheetSession.Sheet;

        // 概要：就写班级名 —— "这一笔记在谁头上"由每张卡片自己表达，
        // 不再有全局的"选中态"（见 ScoreCard）。
        BarInfo.Text = sheet is null || sheet.Students.Count == 0
            ? Loc.T("hub.score")
            : SheetSession.ClassName;

        if (!_expanded) return;

        if (sheet is null || sheet.Students.Count == 0)
        {
            var empty = new StackPanel { Spacing = UiScale.D(8) };
            empty.Children.Add(Hint(Loc.T("hub.dataEmpty")));
            Fill(empty);

            // 没有名单：尺寸退回设计值兜底（别留着上一次那套宽高）
            _scoreWidthDesign = 0;
            _scoreHeightDesign = 0;

            // ★ 卡片层也要清掉：否则它还指着上一轮那块**已经不在界面上**的面板 ——
            //   之后在「找人」框里打字，会往一块看不见的面板里加卡片（看着就是"筛不动"）。
            _scoreCards = null;
            return;
        }

        // ---- ① 找人 ----
        var find = new TextBox
        {
            PlaceholderText = Loc.T("hub.scoreFind"),
            Text = _scoreFind,
        };

        // ★★ 打字只重填**卡片那一层**（2026-10 按用户要求：窗口大小固定、只换卡片）：
        //    整块重画的话，① 面板会跟着匹配个数忽宽忽窄；② 输入框本身也被重建（光标丢失、打字不稳）。
        find.TextChanged += (_, _) =>
        {
            var text = find.Text ?? "";
            if (text == _scoreFind) return;

            _scoreFind = text;
            RefreshScoreCards();
        };

        // ★★ 点到这个框就**放开键盘输入**：这扇面板窗带着 WS_EX_NOACTIVATE（不抢焦点），
        //    那种状态收不到键盘输入 —— 不放开的话能点、有光标、就是打不进字。
        //    点走再装回去（见 WindowChrome.AllowKeyboard / RestoreNoActivate）。
        // ★★ 只接 GotFocus、**不接 LostFocus**（2026-10 按用户要求："点击后保持始终可输入"）：
        //   面板会重建内容（点字母/按加减/换项都会），输入框被换掉时先触发 LostFocus ——
        //   跟着把键盘收回去的话，用户每换一次字母就得重新点一次框。
        //   现在状态由面板记着，只有**点空白**才收（见 HubDockPanelWindow.EndKeyboard）。
        find.GotFocus += (_, _) => RequestKeyboard();

        // ★ 再加一道 PointerPressed（2026-10 查 bug）：这扇窗平时是"非激活"的 ——
        //   点下去有可能只有指针事件、没有键盘焦点事件（GotFocus 不来），
        //   那就一直放不开键盘，字打不进去。指针按下**一定**会来，所以这里也放一次。
        //   ★ BeginKeyboard 自己幂等（见它的实现），重复调没有副作用。
        find.PointerPressed += (_, _) => RequestKeyboard();

        // ---- ①′ 缘由不再放在这里：它是**每张卡片自己那一格**（见 ScoreCard）----

        // ★★ 全员项自己也要校验一遍（2026-10）
        if (!ScoreKeys(sheet).Contains(_scoreKey)) _scoreKey = ClassQuant.KeyDaily;

        // ---- 尺寸：宽度固定窄条 ----
        var area = WindowChrome.WorkAreaRectDip(this);
        var margin = UiScale.D(ScreenMarginDesign);
        var chrome = UiScale.D(BodyChromeWidthDesign);
        var least = UiScale.D(ScoreMinWidthDesign);

        var available = area.Width > 0 ? Math.Max(0, area.Width - margin) : UiScale.D(ScoreWidthDesign);
        var width = Math.Min(UiScale.D(ScorePanelWidthDesign), Math.Max(least, available));

        // ★★ 顶栏 / 卡片区 / 字母 / 反馈：Grid 钉住上下，只有中间卡片区滚动
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition
        {
            Height = _embedHost is not null
                ? new GridLength(1, GridUnitType.Star)
                : GridLength.Auto,
        });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var top = new StackPanel { Spacing = UiScale.D(8) };
        top.Children.Add(find);
        top.Children.Add(ScoreItemRow(sheet));
        Grid.SetRow(top, 0);
        root.Children.Add(top);

        _scoreValueRefresh.Clear();

        var cards = new StackPanel { Spacing = ScoreCardGap() };
        _scoreCards = cards;

        var shown = 0;
        foreach (var student in OrderedByRank(sheet))
        {
            if (!ScoreMatches(student, _scoreFind)) continue;
            if (!ScoreLetterMatches(student)) continue;
            if (shown >= MaxScoreListDesign) break;
            shown++;
            cards.Children.Add(ScoreCard(sheet, student));
        }

        if (shown == 0) cards.Children.Add(Hint(Loc.T("hub.scoreNoMatch")));

        var strip = new ScrollViewer
        {
            Content = cards,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            VerticalScrollMode = ScrollMode.Enabled,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0, UiScale.D(8), 0, UiScale.D(8)),
        };

        // 独立面板：写死高度方便量窗；嵌入边缘条：交给 ★ 行撑满，上下按钮不跟着滚
        if (_embedHost is null)
            strip.Height = ResolveScoreCardsAreaHeight();
        else
            strip.MinHeight = UiScale.D(120);

        Services.DragScroll.Attach(strip);
        Grid.SetRow(strip, 1);
        root.Children.Add(strip);

        var letters = ScoreLetterRow(width);
        Grid.SetRow(letters, 2);
        root.Children.Add(letters);

        _scoreNoteText = Hint(_scoreNote.Length > 0 ? _scoreNote : Loc.T("hub.scoreHint"));
        Grid.SetRow(_scoreNoteText, 3);
        root.Children.Add(_scoreNoteText);

        Fill(root);

        var bodyWidth = Math.Max(0, width - chrome);
        var bodyHeight = UiScale.D(MinBodyHeightDesign);

        try
        {
            if (_embedHost is null)
            {
                root.Measure(new Windows.Foundation.Size(bodyWidth, double.PositiveInfinity));
                if (root.DesiredSize.Height > 0) bodyHeight = root.DesiredSize.Height;
            }
            else
            {
                bodyHeight = ResolveScoreCardsAreaHeight() + UiScale.D(220);
            }
        }
        catch
        {
            // 量不出来就按最小高度走
        }

        var height = UiScale.D(BarHeightDesign) + bodyHeight + UiScale.D(BodyChromeHeightDesign);
        if (area.Height > 0) height = Math.Min(height, Math.Max(0, area.Height - margin));

        _scoreWidthDesign = width;
        _scoreHeightDesign = height;

        // ★ 这里原先还有一段"把光标放回找人框"的补救 —— 2026-10 去掉了：
        //   现在打字**不再整块重画**（只换卡片那一层，见 RefreshScoreCards），
        //   控件根本不会被换掉，光标天然还在原处。补救代码留着反而会干扰光标位置。

        // ★ 记一行：一体机上"记分条太长 / 名单被缩没了"时，看这一行就知道算成了多少
        try
        {
            StartupLog.Write(string.Format(
                "[dock] 记分面板：名单 {0} 人（显示 {1} 张卡片，字母 {2}），内容高 {3:0} → 窗口 {4:0}×{5:0}",
                sheet.Students.Count, shown, _scoreLetter == '\0' ? "全部" : _scoreLetter.ToString(),
                bodyHeight, width, height));
        }
        catch
        {
            // 记不下来无妨
        }
    }

    /// <summary>
    /// **一位学生一张卡片**（2026-10 按用户要求改）：
    ///   卡片里自带 —— 抬头（学号 姓名）、记分项下拉（常量）、当前分、
    ///   「−1 / +1」、以及这张卡自己的缘由格。
    ///
    /// ★ 为什么是"卡片内设置常量"而不是全局先选人：
    ///   一体机上记分是**一个人一个人过**的 —— 卡片自成一体，点哪张卡里的加减就记谁，
    ///   不需要"先点人、再按按钮"两步，也不会出现"以为选了人、其实记在上一个身上"。
    /// ★ 卡片之间的分隔：一圈细边 + 圆角底（颜色全走主题键，零写死）。
    /// </summary>
    /// <summary>
    /// **只重填卡片那一层**（"找人"框里每打一个字调它）。
    ///
    /// ★★ 为什么单独有这么一个（2026-10 按用户要求："输入后窗口大小固定，只改变卡片显示"）：
    ///   以前每敲一个字都整块重画 `RefreshScore`：
    ///     ① 面板尺寸也跟着"当前筛出来几张"重算 → **窗口忽宽忽窄**；
    ///     ② 「找人」输入框本身也被重建 → 光标丢失、打字不稳。
    ///   这里只动中层那个 StackPanel 的孩子，其余一律不碰：
    ///   窗口尺寸（按整份名单算，见 RefreshScore）、A–Z 行、输入框全都原地不动。
    /// ★ 顺带把 A–Z 那一层也照顾到：筛出来 0 个时给一句提示，
    ///   而不是让中层空成一片（用户会以为坏了）。
    /// </summary>
    private void RefreshScoreCards()
    {
        var sheet = SheetSession.Sheet;
        var cards = _scoreCards;

        if (sheet is null || cards is null || !_expanded) return;

        try
        {
            cards.Children.Clear();

            // 卡片要重建 → 旧的"就地刷新"登记全部作废（下面每张卡会重新登记）
            _scoreValueRefresh.Clear();

            var shown = 0;

            // ★★ 顺序 = **表格里的名次**（与 RefreshScore 同一套，2026-10 按用户要求）
            foreach (var student in OrderedByRank(sheet))
            {
                if (!ScoreMatches(student, _scoreFind)) continue;    // 找人框：姓名 / 学号 / 宿舍
                if (!ScoreLetterMatches(student)) continue;          // A–Z：姓名首字母

                if (shown >= MaxScoreListDesign) break;

                shown++;
                cards.Children.Add(ScoreCard(sheet, student));
            }

            if (shown == 0) cards.Children.Add(Hint(Loc.T("hub.scoreNoMatch")));

            // 卡片重排之后，反馈行也顺手对齐一下（文字便宜，不值当再整块重画）
            UpdateScoreNote();
        }
        catch
        {
            // 换卡片失败不该影响别的：最多是显示没跟上，下一次输入会再试
        }
    }

    /// <summary>
    /// 卡片顺序 = **表格里的名次**（`#1` 在最左，往右依次往后）。
    ///
    /// ★★ 为什么单独排一份（2026-10 按用户要求）：
    ///   共享的那份 `sheet.Students` 的顺序由页面 / ScoreWriter / 服务端维护，
    ///   这里要的是"**显示顺序一定等于名次顺序**" —— 自己排一份用来画，绝不去动共享数据
    ///   （动了就会和页面那套"行位移动画 / 行对象复用"打架）。
    ///
    /// ★ 排序键：**名次 → 总分 → 原来的先后顺序**。
    ///   最后一条是为了"稳定"：两张卡名次总分都一样时不会每次重画互换位置
    ///   （不稳定排序会让卡片自己来回跳，看着像 bug）。
    /// </summary>
    private static System.Collections.Generic.List<System.Text.Json.Nodes.JsonObject> OrderedByRank(QuantSheet sheet)
    {
        var students = sheet.Students;
        var order = new int[students.Count];

        for (var i = 0; i < order.Length; i++) order[i] = i;

        System.Array.Sort(order, (a, b) => CompareRank(students[a], students[b], a, b));

        var list = new System.Collections.Generic.List<System.Text.Json.Nodes.JsonObject>(students.Count);
        foreach (var i in order) list.Add(students[i]);

        return list;
    }

    /// <summary>名次（没算出来的排到最后；它们随后靠总分再分先后）。</summary>
    private static double RankOf(System.Text.Json.Nodes.JsonObject student)
    {
        var rank = QuantSheet.CellNumber(student, ClassQuant.KeyRank);
        return rank > 0 ? rank : double.MaxValue;
    }

    /// <summary>名次小 → 前；名次相同看总分（高 → 前）；再相同按原来的先后（保证稳定）。</summary>
    private static int CompareRank(System.Text.Json.Nodes.JsonObject a, System.Text.Json.Nodes.JsonObject b,
        int indexA, int indexB)
    {
        var ra = RankOf(a);
        var rb = RankOf(b);
        if (Math.Abs(ra - rb) > 1e-9) return ra < rb ? -1 : 1;

        var ta = QuantSheet.CellNumber(a, ClassQuant.KeyTotal);
        var tb = QuantSheet.CellNumber(b, ClassQuant.KeyTotal);
        if (Math.Abs(ta - tb) > 1e-9) return ta > tb ? -1 : 1;

        return indexA.CompareTo(indexB);
    }

    /// <summary>卡片抬头前面的「#名次」（名次还没算出来时留空，不留半个符号）。</summary>
    private static string RankText(System.Text.Json.Nodes.JsonObject student)
    {
        var rank = RankOf(student);
        return rank < double.MaxValue ? "#" + ScoreNumber(rank) + "  " : "";
    }

    /// <summary>
    /// 卡片之间的横向间隙（一句常量，宽度与布局用的是同一个值）。
    /// ★ 触屏：10 → 12 —— 一体机上两张卡之间要留出"不会被误点到隔壁"的缝。
    /// </summary>
    private static double ScoreCardGap() => UiScale.D(12);

    /// <summary>
    /// 这一位学生属于当前选中的字母栏吗（`'\0'` = 不筛，全都在）。
    /// ★ 字母由 <see cref="Services.Pinyin.InitialOf"/> 算（汉字拼音首字母），
    ///   生僻字/符号归到 `#` 那一栏 —— 宁可多个"其它"，也不能让人找不到。
    /// </summary>
    private bool ScoreLetterMatches(System.Text.Json.Nodes.JsonObject student)
        => _scoreLetter == '\0' || Services.Pinyin.InitialOf(student) == _scoreLetter;

    /// <summary>
    /// 下层那一排 **A–Z**（外加 `#` 收生僻字）。
    ///
    /// ★ 点某个字母 → 中层只留"姓名首字母是它"的学生；**再点一次同一个字母 = 取消筛选**。
    /// ★ 当前选中的那个字母用强调色底标出来，一眼看出"现在筛着谁"。
    /// ★★ 2026-10 竖向展开（面板宽 ~400）：27 个字母**折成多行** ——
    ///   按可用宽度算每行放得下几个，剩下的换行往下排。
    ///   于是面板再窄也不会把字母裁掉，"点得到每一个字母"是有保证的。
    /// </summary>
    private FrameworkElement ScoreLetterRow(double widthDip)
    {
        // A–Z 后面跟一个 #（生僻字 / 非汉字姓名都在那一栏）
        const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ#";

        var letterWidth = UiScale.D(30);
        var spacing = UiScale.D(2);
        var usable = Math.Max(letterWidth, widthDip - UiScale.D(BodyChromeWidthDesign));
        var perRow = Math.Max(1, (int)Math.Floor((usable + spacing) / (letterWidth + spacing)));

        // 外层竖着排（一行一行），每行再横着放字母
        var host = new StackPanel { Spacing = spacing };
        StackPanel? row = null;

        for (var i = 0; i < letters.Length; i++)
        {
            if (i % perRow == 0)
            {
                row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
                host.Children.Add(row);
            }

            var letter = letters[i];
            var picked = _scoreLetter == letter;

            var button = new Button
            {
                Content = new TextBlock { Text = letter.ToString(), FontSize = UiScale.D(14) },
                // ★ 触屏（2026-10）：30×38、内边距 8,4 —— 手指点得准
                Padding = new Thickness(UiScale.D(8), UiScale.D(4), UiScale.D(8), UiScale.D(4)),
                MinWidth = letterWidth,
                MinHeight = UiScale.D(38),
            };

            if (picked)
            {
                button.Background = HubDataTable.ThemeBrush("AccentFillColorDefaultBrush", 0xFF);
                button.Foreground = HubDataTable.ThemeBrush("TextOnAccentFillColorPrimaryBrush", 0xFF);
            }

            button.Click += (_, _) =>
            {
                // 再点一次同一个字母 = 取消筛选（回到"全都在"）
                _scoreLetter = picked ? '\0' : letter;
                RefreshScore();
            };

            row?.Children.Add(button);
        }

        return host;
    }

    /// <summary>
    /// 卡片抬头右侧那一格：`总分 25`。
    /// ★ 取的是**自动算出来**的那一列（<see cref="ClassQuant.KeyTotal"/>）——
    ///   与量化表里的「总分」列、以及服务器上的那一列完全同一个数，
    ///   没有任何"面板自己再算一遍"的可能（见 ClassQuant.RecalcAll）。
    /// </summary>
    private static string TotalText(System.Text.Json.Nodes.JsonObject student)
        => "总分 " + ScoreNumber(QuantSheet.CellNumber(student, ClassQuant.KeyTotal));

    private FrameworkElement ScoreCard(QuantSheet sheet, System.Text.Json.Nodes.JsonObject student)
    {
        var id = QuantSheet.AsLong(student["id"]);
        var name = QuantSheet.Cell(student, "name");
        var no = QuantSheet.Cell(student, "no");

        // ★ 允许记分的项（文字列 / 总分 / 排名都不在里面，见 ScoreKeys）
        var keys = ScoreKeys(sheet);

        // 这张卡现在算哪一项：卡内选过就用它，否则跟着默认项
        var key = _scoreItemOf.TryGetValue(id, out var pickedKey) && pickedKey.Length > 0
            ? pickedKey
            : _scoreKey;

        // ★★ 卡里记着的项如果**已经不合法**了，就地退回全员项（2026-10）：
        //   以前这个下拉会把「备注」这类文字列也列出来，谁选中了就会被记在这张卡里 ——
        //   现在那种列不再出现，但**内存里那条记录还在**；
        //   不退回的话，这张卡会对着一个"不能加减分"的列按 ±（用户看到的就是"点了没反应"）。
        if (!keys.Contains(key)) key = keys.Contains(_scoreKey) ? _scoreKey : ClassQuant.KeyDaily;

        var card = new StackPanel { Spacing = UiScale.D(6) };

        // ---- 抬头：名次 + 学号 + 姓名 ----
        //   ★ 带上名次（2026-10）：卡片顺序就是表格里的名次顺序 ——
        //     写出来才看得出"跟着表格走"，也方便一眼对上是第几名。
        // ★★ 抬头一行两列（2026-10 按用户要求"每张卡片上清楚显示当前总分"）：
        //    左边是名次+学号+姓名（太长省略），右边是**总分**，固定靠右 ——
        //    总分是班长最关心的那一个数，给它固定位置，纵向扫一眼就能比出来。
        var head = new Grid();

        head.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star),
        });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headName = new TextBlock
        {
            Text = RankText(student) + (no.Length > 0 ? no + " " : "") + name,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        Grid.SetColumn(headName, 0);
        head.Children.Add(headName);

        var headTotal = new TextBlock
        {
            Text = TotalText(student),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(UiScale.D(8), 0, 0, 0),
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        };

        Grid.SetColumn(headTotal, 1);
        head.Children.Add(headTotal);

        card.Children.Add(head);

        // ---- 两个常量（记分项 + 当前分）+ 加减 ----
        //   ★★ 间距 8 → 6、下拉 126 → 92（2026-10 按用户要求）：
        //     左边这一对（**项名**与**分数**）必须都完整显示，不能靠省略号糊过去。
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = UiScale.D(6) };

        // （keys 已经在方法开头算好了：这张卡的项要用它校验）
        var box = new ComboBox
        {
            MinWidth = UiScale.D(92),
            MinHeight = UiScale.D(40),        // ★ 触屏：高度抬到 40，手指好点
            IsEnabled = !_scoreLocked,
        };

        foreach (var item in keys) box.Items.Add(ScoreLabel(sheet, item));

        var index = keys.IndexOf(key);
        box.SelectedIndex = index < 0 ? 0 : index;

        // ★ 事件挂在设完 SelectedIndex 之后（否则上面那次赋值会立刻回调进来重画）
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex < 0 || box.SelectedIndex >= keys.Count) return;

            var picked = keys[box.SelectedIndex];

            // 选的是原来那一项（重建卡片时会回调一次）：什么都不做
            if (_scoreItemOf.TryGetValue(id, out var before) && before == picked) return;

            _scoreItemOf[id] = picked;              // 只改这张卡的记分项

            // ★★ 就地刷新**这一张卡**（2026-10 修"换项后面板跳回初始样子"）：
            //    这里原来是 RefreshScore() —— 整块重建面板，于是
            //      ① 滚动位置回到最上面（刚滑下去找到的那个学生当场"跑了"）；
            //      ② 每张卡的下拉选中项、焦点、展开中的状态全部重建。
            //    现在只把这一张卡上的分数改掉，其余卡片与滚动位置一律不动。
            if (_scoreValueRefresh.TryGetValue(id, out var refresh)) refresh();
        };

        row.Children.Add(box);

        // ★★ 这里**只写分数**，不再把项名重复一遍（2026-10 按用户要求）：
        //    原来写成"日常 18"，而左边那个下拉里已经写着"日常"了 ——
        //    同一张卡片里写两遍，结果两样都被挤掉一半（截图里就是这样）。
        //    现在左边是项名、紧挨着是分数，各占各的位，两个都完整。
        var value = new TextBlock
        {
            Text = ScoreNumber(QuantSheet.CellNumber(student, key)),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Secondary,
        };

        row.Children.Add(value);

        // ★★ 记下"怎么把这一格刷成最新"（2026-10 按用户要求"操作即变、不要延迟"）：
        //    点一下 ± 只会调它改一个字符串，**不重建卡片** —— 见 _scoreValueRefresh。
        //    ★ 闭包捕获的是这张卡此刻的**学生 + 项**；换项时这张卡会被重建，登记也跟着换新。
        // ★★ 这张卡的"就地刷新"：分数 / 总分 / 抬头三处一起改，**全是字符串赋值** ——
        //    不重建任何控件、不动下拉的选中项、不动滚动位置（2026-10 按用户要求：
        //    "修改某个学生的分数后，卡片列表不刷新、其它卡片状态保持不变"）。
        _scoreValueRefresh[id] = () =>
        {
            // ★★ 每次都**现问**"这张卡现在算哪一项"（_scoreItemOf），而不是把 key 钉死在闭包里：
            //    于是换项时只要改 _scoreItemOf 再调一次它，分数就跟着新项刷新 ——
            //    **不必重建卡片**（重建会把滚动位置与其它卡片的状态一起重置，见上面那个下拉的处理）。
            var current = _scoreItemOf.TryGetValue(id, out var picked) && picked.Length > 0
                ? picked
                : key;

            value.Text = ScoreNumber(QuantSheet.CellNumber(student, current));
            headTotal.Text = TotalText(student);
            headName.Text = RankText(student) + (no.Length > 0 ? no + " " : "") + name;
        };

        row.Children.Add(ScoreBigButton("−1", -1, student, key));
        row.Children.Add(ScoreBigButton("+1", 1, student, key));

        card.Children.Add(row);

        // ★ 卡片里**不再有备注（缘由）框**（2026-10 按用户要求移除）：
        //   它跟加减分没有关系（减分时也一样写不写都行），摆在这里只会让一张卡变高、变乱。
        //   要写缘由仍然去量化表那口「缘由窗口」—— 那边才是它的家（记流水、报老师端都在那儿）。

        return new Border
        {
            // ★★ 不再写死宽度（2026-10 竖向展开）：卡片在竖排的 StackPanel 里
            //    **自动撑满面板宽度** —— 面板宽度是固定的那一条窄条（见 ScorePanelWidthDesign），
            //    所以卡片宽度自然就是"窄条宽 − 内边距"，不需要按内容提前算。
            Padding = new Thickness(UiScale.D(10)),
            CornerRadius = new CornerRadius(UiScale.D(6)),
            Background = HubDataTable.ThemeBrush("CardBackgroundFillColorDefaultBrush", 0x14),
            BorderBrush = CardStroke,
            BorderThickness = new Thickness(UiScale.D(1)),
            VerticalAlignment = VerticalAlignment.Top,
            Child = card,
        };
    }

    /// <summary>
    /// 记分项那一行：一个下拉（「日常」+ 各自定义考核项）。
    ///
    /// ★ 为什么用下拉而不是一排小按钮：面板宽度是**按卡片数量算出来的**
    ///   （见 RefreshScore），考核项一多，一排按钮就会溢出被裁；下拉永远只占一行。
    /// ★ 它是三层的**最上层那一栏**（锁定 + 默认记分项）。
    /// ★ 记到哪一列完全由它决定（名单里显示的分、大加减记的分都跟着它走）。
    /// </summary>
    private FrameworkElement ScoreItemRow(QuantSheet sheet)
    {
        var keys = ScoreKeys(sheet);

        var box = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = UiScale.D(150),
        };

        foreach (var key in keys) box.Items.Add(ScoreLabel(sheet, key));

        var index = keys.IndexOf(_scoreKey);
        box.SelectedIndex = index < 0 ? 0 : index;

        // ★ 事件放在**设完 SelectedIndex 之后**挂：否则上面那次赋值会立刻回调进来，
        //   在"正在建这一行"的时候又去重画一遍。
        // ★★ 这是**全员项**（2026-10 按用户要求）：选它 = "所有人都改用这一项" ——
        //    连那些**在卡片里单独改过的**也一起改过来。
        //    （否则"整体选择"不成立：改了它却还有人按自己的项记分。）
        //    之后要给某一位单独改，就在他那张卡片的下拉里改（见 ScoreCard）。
        box.SelectionChanged += (_, _) =>
        {
            var current = SheetSession.Sheet;
            if (current is null) return;

            var list = ScoreKeys(current);
            if (box.SelectedIndex < 0 || box.SelectedIndex >= list.Count) return;

            var picked = list[box.SelectedIndex];

            // 已经是全员这一项、而且没人单独改过 → 不用重画
            if (_scoreKey == picked && _scoreItemOf.Count == 0) return;

            _scoreKey = picked;
            _scoreItemOf.Clear();       // ★ 清掉每张卡各自的项 → 全员统一跟着这一个走
            RefreshScore();
        };

        // ★ 右边挂一把「防误触」锁：一体机上人来人往，锁上之后大加减点不动。
        var lockButton = new Button
        {
            // ★★ 图标改用 **WinUI 原生图标**（2026-10 按用户要求）：原来是 emoji 🔒/🔓 ——
            //    emoji 长什么样全看机器上装了什么字体、而且会被渲染成彩色，
            //    与这一排系统风格的按钮格格不入。
            //    FontIcon 走的是系统符号字体（Segoe Fluent Icons / MDL2，与 Chevron 等同一个）：
            //      \uE72E = Lock（已锁）  \uE785 = Unlock（未锁）
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = UiScale.D(6),
                Children =
                {
                    new FontIcon
                    {
                        Glyph = _scoreLocked ? "\uE72E" : "\uE785",
                        FontSize = UiScale.D(14),
                    },
                    new TextBlock
                    {
                        Text = _scoreLocked ? "已锁" : "锁定",
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            },
            // ★ 触屏：最小高度 40（一体机是手指点的，见"触屏优化"）
            Padding = new Thickness(UiScale.D(12), UiScale.D(6), UiScale.D(12), UiScale.D(6)),
            MinWidth = 0,
            MinHeight = UiScale.D(40),
        };

        lockButton.Click += (_, _) =>
        {
            _scoreLocked = !_scoreLocked;
            RefreshScore();
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = UiScale.D(8) };

        // ★ 明说这是"全员"：不然用户会以为它只是"新卡片的默认值"（见上面 SelectionChanged）
        row.Children.Add(new TextBlock
        {
            Text = "全员项",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Secondary,
        });

        row.Children.Add(box);
        row.Children.Add(lockButton);

        return row;
    }

    /// <summary>
    /// 可以记分的列：日常 + 各自定义考核项（学号 / 姓名 / 宿舍 / 缘由都不是分数）。
    ///
    /// ★★ 只收"能记分的列"（2026-10 按用户要求）：判据直接用工程里那一份
    ///   <see cref="ClassQuant.IsScoringColumn"/> —— 它逐字复刻网页端 isScoringColumn()，
    ///   与软件里那张表格、以及"总分"的算法是**同一套规则**。
    ///   · 文字列（自定义列且标签以 `*` 开头，比如「备注」）→ **不计分** → 不进这个列表
    ///     （跟软件里一样：那种列本来就没有加减分功能，选中它按 ± 只会"点了没反应"）。
    ///   · auto-total / auto-rank（总分 / 排名）→ 不算分 → 同样不进。
    /// </summary>
    private static System.Collections.Generic.List<string> ScoreKeys(QuantSheet sheet)
    {
        var keys = new System.Collections.Generic.List<string> { ClassQuant.KeyDaily };

        foreach (var col in sheet.Columns)
        {
            var key = ClassQuant.ColumnKey(col);
            if (key.Length == 0 || keys.Contains(key)) continue;

            if (!ClassQuant.IsScoringColumn(col)) continue;   // ★ 文字列（备注…）不进记分项

            keys.Add(key);
        }

        return keys;
    }

    /// <summary>卡片里那两个加减按钮（就在这位学生的卡片内）。</summary>
    private Button ScoreBigButton(string text, double delta,
        System.Text.Json.Nodes.JsonObject student, string key)
    {
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = text,
                FontSize = UiScale.D(18),      // ★ 触屏：字号跟着按钮一起放大
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            },
            // ★ 触屏（2026-10）：56×**44** —— 手指触点至少要有这么大，
            //   同时宽度还让得开左边的"项名 + 分数"（卡片自动撑满面板宽，见 ScorePanelWidthDesign）。
            MinWidth = UiScale.D(56),
            MinHeight = UiScale.D(44),
            Padding = new Thickness(UiScale.D(8), 0, UiScale.D(8), 0),
            // 上了「防误触」锁 → 点不动（灰着）
            IsEnabled = !_scoreLocked,
        };

        button.Click += (_, _) => ApplyScore(student, key, delta);
        return button;
    }

    /// <summary>真的记一分 —— 走唯一的记分入口（卡片里按下加减时调）。</summary>
    private void ApplyScore(System.Text.Json.Nodes.JsonObject student, string key, double delta)
    {
        if (_scoreLocked) return;      // 上了锁：按钮本来就是灰的，这里再兜一道

        var sheet = SheetSession.Sheet;
        if (sheet is null) return;

        var label = ScoreLabel(sheet, key);
        var name = QuantSheet.Cell(student, "name");
        var step = ScoreWriter.Step(student, key, delta, label);

        // ★ 这一栏**只做加减分本身**（备注/缘由框已按用户要求移除，见 ScoreCard）——
        //   与量化表里直接点 ± 的行为完全一致：流水照记（ScoreWriter 里做），
        //   但要写"缘由那句话"仍然去量化表那口「缘由窗口」。
        _scoreNote = step.Ok
            ? name + " " + label + " " + (delta > 0 ? "+" : "") + delta.ToString("0.##")
              + " → " + ScoreNumber(QuantSheet.CellNumber(student, key))
            : Loc.T("hub.scoreNoChange");

        // ★★ 这里**只改反馈行那行字**，绝不整块重画（2026-10 修卡顿）：
        //   原来这里调 RefreshScore()，而 ScoreWriter.Step 内部已经广播过一次
        //   （OnSheetChanged → RefreshScoreCards）—— 于是**一次轻点重建两遍卡片**；
        //   更贵的是整块重画会走到 Fill → 面板 ShowContent → ApplyLayout
        //   → **WindowChrome 真的去移动/缩放那扇窗**（一体机上就是能感觉到的卡顿）。
        //   现在：卡片由那次广播刷新（它就在里面），这里只更新这行文字。
        UpdateScoreNote();
    }

    /// <summary>
    /// 只更新底部那行反馈文字（按加减、卡片重排后调）。
    /// ★ 便宜到可以忽略：一次赋字符串，不重建任何控件、不动窗口。
    /// </summary>
    private void UpdateScoreNote()
    {
        var text = _scoreNote.Length > 0 ? _scoreNote : Loc.T("hub.scoreHint");

        try
        {
            if (_scoreNoteText is not null) _scoreNoteText.Text = text;
        }
        catch
        {
            // 更新不了文字最多是反馈没刷新，不影响记分
        }
    }

    // ★ 这里原先有个 SendReasonAsync（把缘由发给服务器）—— 2026-10 随"卡片里的备注框"
    //   一起移除：这一栏不再写缘由，发送自然也就没有调用方。
    //   ★ 缘由那条链路本身没动：量化表页的「缘由窗口」仍然用同一份 Services/ReasonWriter 构造，
    //     服务器认的字段一个都没变。

    /// <summary>这一位同学匹配"找人"框里那串字吗（姓名 / 学号 / 宿舍任一，不区分大小写）。</summary>
    private static bool ScoreMatches(System.Text.Json.Nodes.JsonObject student, string text)
    {
        var needle = text.Trim();
        if (needle.Length == 0) return true;

        foreach (var key in new[] { "name", "no", "dorm" })
        {
            if (QuantSheet.Cell(student, key).Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>某一列的显示名（固定列取内建名，自定义列取列名，找不到退回 key）。</summary>
    private static string ScoreLabel(QuantSheet sheet, string key)
    {
        foreach (var (colKey, colLabel, _) in ClassQuant.FixedColumns)
        {
            if (colKey == key) return colLabel;
        }

        foreach (var col in sheet.Columns)
        {
            if (ClassQuant.ColumnKey(col) == key) return ClassQuant.ColumnLabel(col);
        }

        return key;
    }

    /// <summary>分数显示：整数不带小数点，小数最多两位。</summary>
    private static string ScoreNumber(double value) =>
        value == Math.Floor(value) && Math.Abs(value) < 1e15
            ? ((long)value).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// 让位用：整行被另一条栏（记分面板）占用时，**连面板一起**收起来。
    /// ★ 只看"这扇窗"不够：面板是**另一扇窗**，不收就会留下一块孤儿面板浮在桌面上
    ///   （见 HubDock.SetScoreExpanded）。
    /// </summary>
    internal void HidePanelForSibling() => _panel?.HidePanel();

    /// <summary>
    /// 还原（同上）：**只有本来展开着的那条**才把面板放回来 ——
    ///   没展开的那条不该凭空冒出一块面板。尺寸没变，只是从"藏起来"回到"显示"。
    /// </summary>
    internal void ReShowPanelForSibling()
    {
        if (!_expanded) return;

        _panel?.ReShow((int)Math.Round(PanelWidth), (int)Math.Round(PanelHeight));
    }

    /// <summary>
    /// 「桌面守候」要的显隐（见上面那一段说明）：
    /// 桌面空闲 → 露出来（不抢焦点）；有程序窗口 → 整条藏起来，**连面板一起** ——
    /// 不连面板一起藏的话，会留一块面板孤零零浮在别人窗口上面。
    /// ★ 只是显隐：设置、展开状态、算好的尺寸都不动，回到桌面原样回来。
    /// </summary>
    internal void SetDesktopVisible(bool visible)
    {
        try
        {
            if (visible)
            {
                WindowChrome.ShowWithoutFocus(this);

                // 本来展开着的：面板刚才被 HidePanel 收走了，这里放回来（尺寸没变，不用重算）
                if (_expanded) _panel?.ReShow((int)Math.Round(PanelWidth), (int)Math.Round(PanelHeight));
            }
            else
            {
                _panel?.HidePanel();
                AppWindow.Hide();
            }
        }
        catch
        {
            // 显隐失败不影响功能
        }
    }

    private void Fill(UIElement content)
    {
        // 嵌入桌面边缘条：内容写进宿主 Grid，撑满 Pivot 页（计分上下钉住靠内部 Grid）
        if (_embedHost is not null)
        {
            _embedHost.Children.Clear();
            if (content is FrameworkElement fe)
            {
                fe.HorizontalAlignment = HorizontalAlignment.Stretch;
                fe.VerticalAlignment = VerticalAlignment.Stretch;
            }

            _embedHost.Children.Add(content);
            if (content is ScrollViewer scrollerEmbed)
                Services.DragScroll.Attach(scrollerEmbed);
            return;
        }

        // ★★ 内容放进**面板那扇独立窗口**（2026-10 按用户要求）：本窗口只剩窄栏。
        //    Body 与 _contentHost 留着不再使用（不删是为了不动那一大块 XAML/布局）。
        //    ★ 面板自己按算好的尺寸摆到本栏**上沿之上**，并"显示但不抢焦点"。
        _panel?.ShowContent(content, (int)Math.Round(PanelWidth), (int)Math.Round(PanelHeight));

        // ★ 展开后的内容**按住就能滑**（触摸一体机上不用去够那条细滚动条）
        if (content is ScrollViewer scroller) Services.DragScroll.Attach(scroller);
    }

    /// <summary>记分输入：嵌入模式放开边缘条键盘；独立面板模式走面板 BeginKeyboard。</summary>
    private void RequestKeyboard()
    {
        if (_panel is not null)
        {
            _panel.BeginKeyboard();
            return;
        }

        if (_keyboardOwner is not null)
            WindowChrome.AllowKeyboard(_keyboardOwner);
    }

    /// <summary>
    /// 嵌入桌面边缘条：不显示本窗与面板窗，内容刷进 <paramref name="host"/>。
    /// </summary>
    internal void InitEmbedded(HubDockKind kind, Panel host, Window keyboardOwner)
    {
        _kind = kind;
        _embedHost = host;
        _keyboardOwner = keyboardOwner;
        _panel = null;

        var messages = kind == HubDockKind.Messages;
        var score = kind == HubDockKind.Score;

        BarTitle.Text = Loc.T(messages ? "nav.messages" : score ? "hub.score" : "hub.data");
        BarGlyph.Glyph = messages ? "\uE8BD" : score ? "\uE70F" : "\uE8A9";

        if (messages)
            State.Messages.Items.CollectionChanged += OnMessagesChanged;
        else
            HubDataTable.Changed += OnSheetChanged;

        _ready = true;
        _expanded = true;

        Closed += (_, _) =>
        {
            try { State.Messages.Items.CollectionChanged -= OnMessagesChanged; } catch { }
            try { HubDataTable.Changed -= OnSheetChanged; } catch { }
            StopScoreSync();
        };

        // 不 Show、不摆栏：本窗只当内容引擎
        try { AppWindow.Hide(); } catch { }

        _ = ExpandEmbeddedAsync();
    }

    private async System.Threading.Tasks.Task ExpandEmbeddedAsync()
    {
        try
        {
            if (_kind == HubDockKind.Score)
            {
                StartScoreSync();
                await EnsureScoreAsync();
            }
            else if (_kind == HubDockKind.Data)
            {
                await EnsureDataAsync();
            }

            Refresh();
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("边缘条挂载悬浮内容失败", ex);
        }
    }

    /// <summary>一条消息（与首页消息中心同一套信息：时间 + 哪个端 + 学生 + 加减分 + 缘由）。</summary>
    private static FrameworkElement MessageRow(MessageItem item)
    {
        var row = new StackPanel { Spacing = 2 };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        head.Children.Add(new TextBlock
        {
            Text = item.ShortTime,
            FontSize = UiScale.D(12),
            Foreground = Secondary,
        });

        if (item.ActorSide.Length > 0)
        {
            head.Children.Add(new Border
            {
                Padding = new Thickness(UiScale.D(6), 0, UiScale.D(6), 0),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                BorderBrush = CardStroke,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = item.ActorSide,
                    FontSize = UiScale.D(12),
                    Foreground = Secondary,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
        }

        row.Children.Add(head);

        var who = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        who.Children.Add(new TextBlock
        {
            Text = item.Student,
            FontSize = UiScale.D(13.5),
            FontWeight = FontWeights.SemiBold,
        });
        who.Children.Add(new TextBlock
        {
            Text = item.DeltaSummary,
            FontSize = UiScale.D(12.5),
            Foreground = Secondary,
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(who);

        row.Children.Add(new TextBlock
        {
            Text = item.Line,
            FontSize = UiScale.D(13),
            TextWrapping = TextWrapping.Wrap,
        });

        return row;
    }

    private static TextBlock Hint(string text) => new()
    {
        Text = text,
        FontSize = UiScale.D(12.5),
        TextWrapping = TextWrapping.Wrap,
        Foreground = Secondary,
    };

    private static Brush Secondary => HubDataTable.ThemeBrush("TextFillColorSecondaryBrush", 0xB0);

    private static Brush CardStroke => HubDataTable.ThemeBrush("CardStrokeColorDefaultBrush", 0x30);
}

/// <summary>
/// 「桌面悬浮窗」的管理者（学生端首页那两个开关点下去之后的事都归它）：
///   · 按设置建 / 关两条栏；
///   · 把两条栏并排摆在**任务栏上方、屏幕正中**（宽度随展开收起变化，所以要重排）；
///   · 状态一变就通知首页，把开关同步过去（栏上那个 × 关掉后，开关也要变成关）。
/// ★ 位置是固定的（不能拖、也不记忆位置）：所以这里只算"横向偏移"，
///   纵向永远贴着任务栏（见 <see cref="WindowChrome.MakeBarCard"/>）。
/// ★ 开关状态存在本机设置里（AppSettings.HubDockMessages / HubDockData），
///   下次打开软件自动恢复 —— 教室机开着、办公机不一定想开，按机器各记各的。
/// </summary>
internal static class HubDock
{
    /// <summary>两条栏之间留的空隙（设计像素）。</summary>
    private const double GapDesign = 8;

    private static HubDockWindow? _messages;
    private static HubDockWindow? _data;
    private static HubDockWindow? _score;

    /// <summary>开关状态或栏的存亡变了（首页那两个开关据此同步）。</summary>
    public static event Action? Changed;

    public static bool IsOn(HubDockKind kind) => kind switch
    {
        HubDockKind.Messages => AppState.Current.Settings.HubDockMessages,
        HubDockKind.Score => AppState.Current.Settings.HubDockScore,
        _ => AppState.Current.Settings.HubDockData,
    };

    /// <summary>
    /// 开 / 关一条栏（首页的开关、栏上的关闭按钮都走这里）。
    /// ★ 先存设置再建栏：万一建栏失败，用户的意愿也记下来了，下次打开会再试。
    /// </summary>
    public static void Set(HubDockKind kind, bool on)
    {
        try
        {
            var settings = AppState.Current.Settings;

            switch (kind)
            {
                case HubDockKind.Messages: settings.HubDockMessages = on; break;
                case HubDockKind.Score: settings.HubDockScore = on; break;
                default: settings.HubDockData = on; break;
            }

            settings.Save();

            // 独立悬浮栏已停用，不再 Ensure；仅保留设置位以兼容旧配置
            try { Changed?.Invoke(); } catch { }
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("切换桌面悬浮窗失败（不影响其它功能）", ex);
        }
    }

    /// <summary>
    /// 旧「三条独立悬浮栏」入口已停用：内容改由桌面右侧边缘条展开后挂载
    /// （见 <see cref="MountIntoRail"/> / <see cref="DesktopRail"/>）。
    /// </summary>
    public static void Apply() => CloseAll();

    /// <summary>
    /// 把消息 / 计分 / 班级数据内容引擎挂进边缘条的三个宿主（窗口本身保持隐藏）。
    /// </summary>
    internal static void MountIntoRail(Panel messagesHost, Panel scoreHost, Panel dataHost, Window keyboardOwner)
    {
        try
        {
            CloseAll();

            _messages = new HubDockWindow();
            _messages.InitEmbedded(HubDockKind.Messages, messagesHost, keyboardOwner);

            _score = new HubDockWindow();
            _score.InitEmbedded(HubDockKind.Score, scoreHost, keyboardOwner);

            _data = new HubDockWindow();
            _data.InitEmbedded(HubDockKind.Data, dataHost, keyboardOwner);

            try { Changed?.Invoke(); } catch { }
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("边缘条挂载失败", ex);
            CloseAll();
        }
    }

    /// <summary>三条都收掉。离开学生端、或退出软件时调。</summary>
    public static void CloseAll()
    {
        Close(HubDockKind.Messages);
        Close(HubDockKind.Data);
        Close(HubDockKind.Score);

        // 三条都没了：「桌面守候」的定时器一起停掉
        StopDesktopWatch();
    }

    /// <summary>
    /// 离屏幕边留的余量（设计像素）：三条栏现在都贴**右边缘**，别真的顶到边上。
    /// </summary>
    private const double EdgeMarginDesign = 12;

    /// <summary>第一条栏离**工作区上沿**的距离（设计像素）。</summary>
    private const double RowsTopDesign = 90;

    /// <summary>栏与栏之间的缝（设计像素）：手指点的东西，别挨太紧。</summary>
    private const double RowsGapDesign = 10;

    /// <summary>展开面板与它那条栏之间的缝（设计像素）。</summary>
    private const double PanelGapToBarDesign = 6;

    /// <summary>
    /// 这条栏排在第几行（2026-10：三条栏**竖排**钉在桌面右边缘）。
    /// ★ 只数**当前开着**的那几条 —— 关掉一条，它下面的自动往上收（与原来并排时同一套思路）。
    /// ★ 行序固定为：消息 → 记分 → 班级数据（用户列举的顺序）。
    /// </summary>
    private static int RowOf(HubDockWindow window)
    {
        var row = 0;

        if (window.Kind != HubDockKind.Messages && _messages is not null) row++;
        if (window.Kind == HubDockKind.Data && _score is not null) row++;

        return row;
    }

    /// <summary>这条栏那一行的**顶边**离工作区上沿多远（设计像素）。</summary>
    internal static double RowTopDip(HubDockWindow window) =>
        UiScale.D(RowsTopDesign + RowOf(window) * (HubDockWindow.BarHeightDip + RowsGapDesign));

    /// <summary>
    /// 展开面板的横向锚点偏移：**贴着它那条栏的左边缘**再往左留一道缝。
    /// ★ 用**栏**的宽度（收起时那个常量）算，与面板自己多宽无关：面板也是右边缘钉住、
    ///   朝左长 —— 于是它再宽也只会往左伸，绝不会盖住那条栏、也不会推它。
    /// </summary>
    internal static int PanelOffsetFor(HubDockWindow window) =>
        (int)Math.Round(AnchorOffsetFor(window)
                        - HubDockWindow.BarWidthDip
                        - UiScale.D(PanelGapToBarDesign));

    /// <summary>
    /// 这条栏**钉哪条边**（2026-10 按用户要求：三条一率钉在**桌面右边缘**）。
    ///
    /// ★ 右边缘钉住 = 窗口变宽（展开）时只朝**左**长：栏本身一动不动，
    ///   展开的面板出现在它的**左侧**（见 <see cref="PanelOffsetFor"/>）。
    /// ★ 竖排的先后顺序由 <see cref="RowTopDip"/> 决定，与这里无关。
    /// </summary>
    internal static WindowChrome.BarAnchorSide AnchorSide(HubDockWindow window)
        => WindowChrome.BarAnchorSide.Right;

    /// <summary>
    /// 横向锚点偏移（逻辑像素）：让窗口的**右边缘**正好落在"工作区右沿 − 边距"上。
    ///
    /// ★★ 与窗口宽度**无关**：Right 锚法钉的就是右边缘，窗口变宽就往左长 ——
    ///   于是任何一条展开都不会把别的推着挪位（"按钮跑了"从根上不存在）。
    /// ★ 只用到屏幕工作区与边距，**不依赖另一条栏的宽度**。
    /// </summary>
    internal static int AnchorOffsetFor(HubDockWindow window)
    {
        try
        {
            var area = WindowChrome.WorkAreaRectDip(window);
            if (area.Width <= 0) return 0;

            // 锚点 = 工作区横向中点 + offset；Right 锚法把这个点当成"窗口的右边缘"。
            // 想让它落在"右沿 − 边距"：offset = 半个工作区宽 − 边距。
            return (int)Math.Round(area.Width / 2 - UiScale.D(EdgeMarginDesign));
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 这条栏的锚点在**屏幕坐标**上的 x（逻辑像素）。
    ///
    /// ★ 必须与 <see cref="WindowChrome.MakeBarCard"/> 里那个"中线 + 偏移"是同一支算法，
    ///   否则这里算出来的"可用宽度"就跟实际摆放对不上（会出现展开后跑到屏幕外再被夹回来，
    ///   一夹就把槽位挪了 —— 正是要避免的"按钮位移"）。
    /// </summary>
    internal static double AnchorXDip(HubDockWindow window, Windows.Foundation.Rect area) =>
        area.X + area.Width / 2 + AnchorOffsetFor(window);

    /// <summary>
    /// 某条栏展开 / 收起时：把**另外两条**（连同它们的面板）暂时让位 / 还原。
    ///
    /// ★★ 为什么必须让位（2026-10 按用户要求"不遮挡主要内容"）：
    ///   三条栏现在是**竖排钉在桌面右边缘**的，而任何一条展开出来的面板都会占掉右侧一大片 ——
    ///   不让位就会压住另外两条。★ 面板是**独立的一扇窗**，必须连它一起收，
    ///   漏了就留一块孤儿面板浮在桌面上。
    /// ★ 收起来的是**窗口**，不是设置：`hubDockMessages / hubDockScore / hubDockData`
    ///   一个字都不改 —— 收起之后原来开着的照样开（关着的不去多事）。
    /// ★ 还原时**只有"本来展开着的那条"**才会把面板放回来
    ///   （<see cref="HubDockWindow.ReShowPanelForSibling"/> 自己判断，见它的说明）。
    /// </summary>
    internal static void SetExpanded(HubDockKind kind, bool on)
    {
        try
        {
            // 这一条自己不动，动的是另外两条（顺序无关紧要）
            var others = new System.Collections.Generic.List<HubDockWindow?>();

            if (kind != HubDockKind.Messages) others.Add(_messages);
            if (kind != HubDockKind.Score) others.Add(_score);
            if (kind != HubDockKind.Data) others.Add(_data);

            foreach (var window in others)
            {
                if (window is null) continue;

                if (on)
                {
                    // 让位：面板 + 窄栏**两扇窗都要收**
                    //（不关闭 —— 关闭会走 Close，把窗口对象丢掉）
                    try { window.HidePanelForSibling(); } catch { }
                    try { window.AppWindow.Hide(); } catch { }
                }
                else
                {
                    // 还原：按原来那套"显示但不抢焦点"回来（抢焦点会把系统托盘面板弹出来）
                    WindowChrome.ShowWithoutFocus(window);

                    // ★ 面板各自还原：只有"本来展开着的那条"才会把面板放回来
                    try { window.ReShowPanelForSibling(); } catch { }
                }
            }

            // 让位 / 还原之后，正在展开的那条要重摆一次（槽位可能变了 —— 见 RowTopDip）
            try
            {
                if (kind == HubDockKind.Messages) _messages?.ApplyLayout();
                else if (kind == HubDockKind.Score) _score?.ApplyLayout();
                else _data?.ApplyLayout();
            }
            catch
            {
            }
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("悬浮栏展开时收起/还原另两条栏失败（不影响功能）", ex);
        }
    }

    // ============================================================
    //  「桌面守候」：只在桌面上没有程序窗口时把这几条栏露出来
    //  （2026-10 按用户要求："打开一个程序的窗口时，悬浮按钮在该窗口的下层，不遮挡别的软件"）
    // ------------------------------------------------------------
    //  ★ 两件事合起来才算真的"不遮挡"：
    //    ① **不再置顶**（WindowChrome.MakeBarCard 里 IsAlwaysOnTop = false）——
    //       任何窗口都能从上面盖住它们，这是**根上的保证**；
    //    ② **桌面空闲才露出来**：前台不是桌面、而是某个程序窗口时，整条藏起来
    //       （连面板一起），回到桌面半秒内自己回来。
    //  ★ 为什么用定时器问、而不是挂 WinEvent 钩子：这只是"展示"性质的判断，
    //    慢半拍没人看得出来；钩子要管生命周期、还要跨线程回调，收益不值这个风险。
    //  ★ 藏起来**不等于关闭**：设置、展开状态、算好的尺寸都留着 ——
    //    回到桌面时原样回来（连"刚才正展开着"都还原）。
    //  ★★ 这段必须住在 HubDock（而不是 HubDockWindow）：它要动的是
    //     "三条栏各自那扇窗"（_messages / _score / _data）—— 那几个字段是这里的状态；
    //     放在栏自己的类里就够不着了（第一次写就是这么错的：编译报 _messages 不存在）。
    // ============================================================

    /// <summary>隔一会儿问一次"桌面空不空闲"的定时器（整个软件只要一个）。</summary>
    private static Microsoft.UI.Dispatching.DispatcherQueueTimer? _deskWatchTimer;

    /// <summary>上一次的结论（true = 正被程序窗口挡着）——状态没变就不去折腾窗口，免得闪。</summary>
    private static bool _deskCovered;

    internal static void StartDesktopWatch(Microsoft.UI.Dispatching.DispatcherQueue queue)
    {
        if (_deskWatchTimer is not null) return;

        try
        {
            var timer = queue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(500);
            timer.IsRepeating = true;
            timer.Tick += (_, _) => ApplyDesktopVisibility();
            timer.Start();

            _deskWatchTimer = timer;
        }
        catch
        {
            // 起不来就一直露着（与改造前一样），只是少了"桌面空闲才显示"这层体贴
        }
    }

    internal static void StopDesktopWatch()
    {
        try { _deskWatchTimer?.Stop(); } catch { }

        _deskWatchTimer = null;
    }

    /// <summary>按"现在有没有程序窗口挡着"把三条栏（连各自的面板）露出来 / 藏起来。</summary>
    /// <param name="force">true = 不管上次的结论，立刻按现状设一遍（栏刚建好时用，免得先闪一下）。</param>
    internal static void ApplyDesktopVisibility(bool force = false)
    {
        try
        {
            var covered = !WindowChrome.IsDesktopIdle();
            if (!force && covered == _deskCovered) return;

            _deskCovered = covered;

            SetDesktopVisible(_messages, !covered);
            SetDesktopVisible(_score, !covered);
            SetDesktopVisible(_data, !covered);
        }
        catch
        {
            // 判断 / 设置失败就维持现状
        }
    }

    private static void SetDesktopVisible(HubDockWindow? window, bool visible)
    {
        try { window?.SetDesktopVisible(visible); } catch { }
    }

    /// <summary>两条栏都重新摆一次（开关某一条时，槽位可能从"单条居中"变成"并排"，必须重排）。</summary>
    internal static void Arrange()
    {
        try { _messages?.ApplyLayout(); } catch { }
        try { _data?.ApplyLayout(); } catch { }
        try { _score?.ApplyLayout(); } catch { }
    }

    private static void Ensure(HubDockKind kind)
    {
        try
        {
            HubDockWindow window;

            switch (kind)
            {
                case HubDockKind.Messages:
                    if (_messages is not null) return;

                    window = new HubDockWindow();
                    window.Closed += (_, _) => _messages = null;

                    _messages = window;      // 先记上：Init 里算偏移时要能看见对方
                    break;

                case HubDockKind.Score:
                    if (_score is not null) return;

                    window = new HubDockWindow();
                    window.Closed += (_, _) => _score = null;

                    _score = window;
                    break;

                default:
                    if (_data is not null) return;

                    window = new HubDockWindow();
                    window.Closed += (_, _) => _data = null;

                    _data = window;
                    break;
            }

            window.Init(kind);
        }
        catch (Exception ex)
        {
            // 建不出来最多是"没有这条栏"：首页与软件照常
            StartupLog.WriteException("创建桌面悬浮栏失败（不影响其它功能）", ex);
        }
    }

    private static void Close(HubDockKind kind)
    {
        try
        {
            HubDockWindow? window;

            switch (kind)
            {
                case HubDockKind.Messages:
                    window = _messages;
                    _messages = null;
                    break;

                case HubDockKind.Score:
                    window = _score;
                    _score = null;
                    break;

                default:
                    window = _data;
                    _data = null;
                    break;
            }

            window?.Close();

            // ★ 这条栏被关掉时（栏上那个 ×），把刚为它让位的另两条栏还原回来
            SetExpanded(kind, false);

            StartupLog.Write("[dock] 已收起「" + HubDockWindow.KindName(kind) + "」栏");

            // 三条栏全关了 → 「桌面守候」的定时器也停掉
            //（它的队列是界面线程的，没人用了还留着会一直空转）
            if (_messages is null && _data is null && _score is null) StopDesktopWatch();
        }
        catch
        {
            // 关不掉不影响其它功能
        }
    }
}
