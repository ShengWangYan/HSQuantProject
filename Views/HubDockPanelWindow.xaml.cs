using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using HensieyeQuant.Services;

namespace HensieyeQuant.Views;

/// <summary>
/// 悬浮栏展开后的那扇**独立面板窗口**（见 XAML 头注释）。
///
/// ★ 它自己不决定"长什么样"：尺寸由所属那扇栏（<see cref="HubDockWindow"/>）按内容算好、
///   锚点与偏移也问那扇栏要（<see cref="HubDock.AnchorSide"/> / <see cref="HubDock.AnchorOffsetFor"/>）——
///   于是两块**永远对齐**，而且窄栏那扇窗一动不动。
/// ★ 位置：底边落在窄栏**上沿之上**（marginDip = 栏高 + 一道缝）。
/// </summary>
public sealed partial class HubDockPanelWindow : Window
{
    private HubDockWindow? _bar;
    private bool _ready;

    /// <summary>
    /// ★ 必须调 <c>InitializeComponent()</c>：XAML 里的 <c>Host</c> 就是它建出来的 ——
    ///   不调的话这个字段永远是 null，一展开就 NullReferenceException
    ///   （而且编译期一点提示都没有）。
    /// </summary>
    internal HubDockPanelWindow() => InitializeComponent();

    /// <summary>这块面板属于哪条栏。</summary>
    internal HubDockWindow? Bar => _bar;

    /// <summary>建好窗口属性（不显示）。由所属那扇栏在 Init 里调。</summary>
    internal void Init(HubDockWindow bar)
    {
        _bar = bar;
        _ready = true;

        try
        {
            // 不在任务栏 / Alt+Tab 留条目
            AppWindow.IsShownInSwitchers = false;

            // ★ 全限定名（OverlappedPresenter 在 Microsoft.UI.Windowing 下）：
            //   新文件少写一个 using 会**连锁**把 XAML 编译器也带崩 ——
            //   本程序集编译不过时，XAML Pass2 拿不到类型，所有本地类型都报"未知"。
            if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;

                // ★★ **不置顶**（2026-10 按用户要求）：面板与它那条栏一样是普通窗口，
                //    任何程序窗口都能盖住它 —— 见 WindowChrome.MakeBarCard 同一处说明
                //    与 HubDockWindow 的「桌面守候」。
                presenter.IsAlwaysOnTop = false;
            }

            // 去掉系统画的那圈 1px 描边（浅色主题下就是一条白边）
            WindowChrome.RemoveWindowBorder(this);

            // ★★ "点窗口空白处就收回键盘状态"（2026-10 按用户要求）：
            //    在面板根上收 Tapped —— 落在输入框/按钮/下拉/卡片滚动区上的**不算空白**，
            //    其余位置（面板边距、锁定行右侧的空处…）一点就把键盘状态收回去。
            //    ★ 收回之后想接着打字，再点一下输入框即可（文字不会丢）。
            Host.Tapped += (_, e) =>
            {
                if (OnInteractive(e.OriginalSource)) return;
                EndKeyboard();
            };

            // 一开始不显示：等用户点「展开」
            AppWindow.Hide();
        }
        catch
        {
            // 属性没设上最多是"看着不够干净"，不影响能不能弹
        }
    }

    /// <summary>
    /// 填内容并按内容摆位（展开时调）。
    /// ★ 尺寸用**逻辑像素**（DIP）传进来，内部交给 <see cref="WindowChrome.MakeBarCard"/>
    ///   换算成物理像素 —— 与窄栏那扇窗完全同一套算法。
    /// </summary>
    internal void ShowContent(UIElement content, int widthDip, int heightDip)
    {
        try
        {
            Host.Children.Clear();
            Host.Children.Add(content);
        }
        catch
        {
            // 填不进去也照样显示：最多是块空面板
        }

        ApplyLayout(widthDip, heightDip);

        // ★ 显示但**不抢焦点**：抢了系统托盘面板会立刻收起（与窄栏那扇窗同一处理）。
        //   ★★ 但**只在"还没显示过"时显示这一次**：ShowWithoutFocus 会把 WS_EX_NOACTIVATE
        //      重新装上 —— 用户正在打字时（那个样式正好被放开了，见 BeginKeyboard），
        //      重装就等于**把键盘收走**，表现是"打着打着突然打不进去"。
        //   ★ 判据用我们自己的 _shown，不用 AppWindow.IsVisible（那个不可靠，见字段说明）。
        if (_shown) return;

        _shown = true;
        WindowChrome.ShowWithoutFocus(this);
    }

    /// <summary>
    /// 面板这会儿是不是"允许键盘输入"（点过输入框，且还没点空白收回）。
    /// ★★ 为什么由**面板**记这个状态，而不是跟输入框的焦点走（2026-10 按用户要求）：
    ///   面板会**重建内容**（点字母、按加减、换项、换卡片都会）—— 输入框被换掉时会
    ///   先触发 LostFocus，跟着就把键盘收回了，用户得再点一次才能接着打字。
    ///   现在改成"点过就一直开着"，重建多少次都不受影响；**只有点面板空白处**才收回。
    /// </summary>
    private bool _keyboardOn;

    /// <summary>
    /// 这扇面板**已经显示过**了吗（自己记，不看 <c>AppWindow.IsVisible</c>）。
    /// ★★ 为什么不能用 AppWindow.IsVisible：刚 Activate() 完那一下它并不可靠，
    ///   一旦误判成"还没显示"，就会再去走一次 ShowWithoutFocus —— 而那会把
    ///   `WS_EX_NOACTIVATE` 重新装上，**用户正打的字当场就打不进去了**（2026-10 修 bug）。
    /// </summary>
    private bool _shown;

    /// <summary>
    /// 点到了输入框：**允许键盘输入，并且保持住**。
    /// ★ 这扇窗平时带 `WS_EX_NOACTIVATE`（不抢焦点），那种状态**收不到键盘输入** ——
    ///   不放开的话，"找人"框能点、有光标、就是打不进字（见 WindowChrome.AllowKeyboard）。
    /// ★ 已经开着就什么都不做：每次都 Activate() 反而会把光标/输入法状态抖掉。
    /// </summary>
    internal void BeginKeyboard()
    {
        if (_keyboardOn) return;

        _keyboardOn = true;
        WindowChrome.AllowKeyboard(this);
    }

    /// <summary>
    /// 收回键盘状态（点面板空白处时调，见 Init 里那个 Tapped）。
    /// ★ 收回只是"不再抢前台"，**已经输入的文字一个字都不会丢** ——
    ///   点了空白之后想接着打字，再点一下输入框就是。
    /// </summary>
    internal void EndKeyboard()
    {
        if (!_keyboardOn) return;

        _keyboardOn = false;
        WindowChrome.RestoreNoActivate(this);
    }

    /// <summary>
    /// 点到的这个位置是不是"能点的东西"（输入框 / 按钮 / 下拉 / 卡片那层滚动区）。
    ///
    /// ★ 从 OriginalSource **往上找**：点到按钮里的文字时源头是 TextBlock 而不是按钮本身 ——
    ///   不往上走就会把"点按钮"误判成"点空白"，正在记分时把键盘状态收掉。
    /// ★ 卡片那层 ScrollViewer 也算"能点的"：在卡片上按一下是滚动/操作，不是点空白。
    /// </summary>
    private static bool OnInteractive(object? source)
    {
        var node = source as DependencyObject;

        while (node is not null)
        {
            if (node is TextBox or ComboBox or ScrollViewer
                or Microsoft.UI.Xaml.Controls.Primitives.ButtonBase)
            {
                return true;
            }

            node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
        }

        return false;
    }

    /// <summary>只按当前尺寸重摆一次（内容没换、只是尺寸变了时调）。</summary>
    internal void ApplyLayout(int widthDip, int heightDip)
    {
        if (!_ready || _bar is null) return;

        try
        {
            WindowChrome.MakeBarCard(this,
                widthDip,
                heightDip,
                // ★★ 2026-10 按用户要求：面板贴在**它那条栏的左侧**
                //    （右边缘钉在"栏的左边缘 − 一道缝"）：再宽也只往左伸，
                //    既不会盖住那条栏，也不会把它推走。
                HubDock.PanelOffsetFor(_bar),
                // 与那条栏**同一行的顶边**：竖排时上下对齐，不会跑到别的行上去
                marginDip: (int)Math.Round(HubDock.RowTopDip(_bar)),
                anchorBottom: false,                              // 顶边钉住（竖排后不再贴任务栏）
                anchorSide: HubDock.AnchorSide(_bar));            // 右边缘钉住 → 朝左展开
        }
        catch
        {
            // 摆不到位最多是位置不好看
        }

        // ★★ 每次摆位顺手确认一遍"能输入"（2026-10 修 bug）：
        //   用户正打着字、面板又重排了一次的话，万一 NOACTIVATE 被谁装了回去，
        //   键盘就**突然失效**（"打着打着打不进去了"）。
        //   这里只把样式摘掉、**不抢前台** —— 不会打断光标，也不会抖输入法。
        if (_keyboardOn) WindowChrome.KeepKeyboard(this);
    }

    /// <summary>收起面板（内容留着，下次展开直接复用）。</summary>
    internal void HidePanel()
    {
        // ★ 收起 = "还没显示"：下次展开要重新走一次 ShowWithoutFocus（否则它会留在前台）
        _shown = false;

        try { AppWindow.Hide(); } catch { }
    }

    /// <summary>
    /// 重新显示（尺寸没变、只是刚才被别人让位时藏起来了用）。
    /// ★ 场景：这条栏本来是展开的，用户转头去展开了「记分」——
    ///   记分要占满整行，于是把另两条栏连**面板**一起收起来（见 HubDock.SetScoreExpanded）；
    ///   记分收起后要原样还回来。
    /// </summary>
    internal void ReShow(int widthDip, int heightDip)
    {
        ApplyLayout(widthDip, heightDip);
        WindowChrome.ShowWithoutFocus(this);
    }
}
