using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Specialized;
using System.IO;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using HensieyeQuant.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace HensieyeQuant;

/// <summary>
/// 主窗口 = 原生应用外壳。
///
///   · 界面全部由 WinUI 3 原生控件绘制，不是嵌网页
///   · 进门之前必须先在账号窗口登录（见 App 的门禁）
///   · 班级表按账号存在服务器上；本机只留一份断网时用的缓存
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly AppState _state = AppState.Current;
    private string _currentTag = "";

    /// <summary>侧栏 tag → 已构造页面（切换回来不再重新 InitializeComponent）。</summary>
    private readonly Dictionary<string, Page> _navPageCache = new(StringComparer.Ordinal);

    private string _navPendingTag = "";

    private string _navPreviousTag = "sheets";

    private bool _syncingNavSelection;

    /// <summary>
    /// 侧栏底部那一块（显示当前账号）。
    /// 学生面板里要把它摘掉，进班主任面板时原样还原，所以先留一份。
    /// </summary>
    private UIElement? _paneFooter;

    /// <summary>
    /// 学生端消息轮询。
    /// ★ 挂在外壳上而不是页面里：页面切来切去会被销毁，而"缩到托盘也要能弹通知"
    ///   要求它一直跑。
    /// </summary>
    private DispatcherQueueTimer? _msgTimer;

    /// <summary>上一次弹托盘通知的时刻：同一批消息别连弹一串。</summary>
    private DateTime _lastBalloonAt = DateTime.MinValue;

    /// <summary>系统托盘图标。为空表示安装失败（不影响主程序继续用）。</summary>
    private TrayIcon? _tray;

    /// <summary>
    /// 「反馈」层里那一页（<see cref="Views.FeedbackPage"/>），第一次点「反馈」时建。
    /// ★ 建一次就一直留着：关掉再打开时"已附加的文件 / 填到一半的字"还在
    ///   （见 <see cref="ShowFeedback"/>）。
    /// </summary>
    private FeedbackPage? _feedbackPage;

    /// <summary>GG 抽取全屏视频：播完（或失败兜底）时的回调。播放中不可取消。</summary>
    private Action? _ggOnEnded;
    private TypedEventHandler<MediaPlayer, object>? _ggMediaEnded;
    private TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs>? _ggMediaFailed;

    /// <summary>
    /// **登录那一屏**的窗口设计尺寸（有效像素）。
    /// ★ 开窗时用它（见构造函数里的 ResizeToDesignSize）；
    ///   从软件里退回登录层时也用它把窗口缩回来（见 RestoreLoginWindowSize）。
    /// </summary>
    private const int LoginWindowWidth = 1000;
    private const int LoginWindowHeight = 700;

    /// <summary>
    /// **进面板之后**的窗口设计尺寸（有效像素）—— 2026-10 按用户要求加的。
    ///
    /// ★ 为什么：登录那一屏是 1000×700（够用、也秀气），可进到"表格"这种一屏信息很多的
    ///   界面就显得太小。所以进面板时放大到这一档（改造前一直用的 1360×900）。
    /// ★ 想再大一点就改这两个数：会按屏幕有效像素换算、并自动不超出工作区
    ///   （见 WindowChrome.GrowToDesignSize）。
    /// </summary>
    private const int WorkWindowWidth = 1360;
    private const int WorkWindowHeight = 900;

    /// <summary>是否已经进入退出流程（用来放行被拦下的关窗）</summary>
    private bool _exiting;

    /// <summary>
    /// 是不是**我们**把窗口放大到"进面板"那一档了（见 <see cref="EnterPanel"/>）。
    ///
    /// ★ 为什么要记：<see cref="WindowChrome.GrowToDesignSize"/> 的规矩是"只放大、不缩小"
    ///   （用户自己拉大的窗口不能动），所以"收回登录尺寸"这一半必须由我们显式补上，
    ///   而**只收回我们自己放的那一档** —— 用户亲手拉大的窗口一个字都不动
    ///   （与 <see cref="_fittedWindow"/> 是同一个道理）。
    /// </summary>
    private bool _grownWindow;

    /// <summary>
    /// 是不是**我们**把窗口铺满屏幕的（进学生端时，见 Services/UiScale.FitToScreen）。
    /// ★ 只有"我们铺的"才由我们还原：老师自己最大化过的窗口，切回班主任端不该被改小。
    /// </summary>
    private bool _fittedWindow;

    // ============================================================
    //  右上角三个窗口按钮（WinUI 原生按钮自己画，2026-10 按用户要求）
    //  ★ 以前是"系统画的那三个"，它们自带一条底色（用户看到的那条白栏就是它）。
    //    现在自己画：透明背景、原生悬停反馈，窗口内容一直铺到最上面。
    // ============================================================
    private Microsoft.UI.Windowing.OverlappedPresenter? HostPresenter
        => AppWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;

    private void ShellMenuButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var flyout = new Microsoft.UI.Xaml.Controls.MenuFlyout();

            var sheets = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem
            {
                Text = Services.Loc.T("nav.sheets"),
                Icon = new Microsoft.UI.Xaml.Controls.SymbolIcon(Microsoft.UI.Xaml.Controls.Symbol.ViewAll),
            };
            sheets.Click += (_, _) =>
            {
                try
                {
                    Nav.SelectedItem = NavSheets;
                    Nav.IsPaneOpen = true;
                }
                catch { }
            };
            flyout.Items.Add(sheets);

            var settings = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem
            {
                Text = Services.Loc.T("nav.settings"),
                Icon = new Microsoft.UI.Xaml.Controls.SymbolIcon(Microsoft.UI.Xaml.Controls.Symbol.Setting),
            };
            settings.Click += (_, _) =>
            {
                try
                {
                    Nav.SelectedItem = NavSettings;
                    Nav.IsPaneOpen = true;
                }
                catch { }
            };
            flyout.Items.Add(settings);

            flyout.Items.Add(new Microsoft.UI.Xaml.Controls.MenuFlyoutSeparator());

            var quit = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem
            {
                Text = Services.Loc.T("tray.exit"),
                Icon = new Microsoft.UI.Xaml.Controls.SymbolIcon(Microsoft.UI.Xaml.Controls.Symbol.Cancel),
            };
            quit.Click += (_, _) => RequestClose();
            flyout.Items.Add(quit);

            if (sender is Microsoft.UI.Xaml.FrameworkElement fe)
                flyout.ShowAt(fe);
        }
        catch { }
    }

    private void CaptionMin_Click(object sender, RoutedEventArgs e)
    {
        try { HostPresenter?.Minimize(); } catch { }
    }

    private void CaptionMax_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var host = HostPresenter;
            if (host is null) return;

            if (host.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized) host.Restore();
            else host.Maximize();

            SyncCaptionGlyph();
        }
        catch
        {
            // 最大化失败不影响其它操作
        }
    }

    /// <summary>
    /// 右上角那个关闭按钮（自绘的，见 MainWindow.xaml 的 CaptionClose）。
    ///
    /// ★★ 2026-10 修：这里原来直接调 <c>Close()</c> —— 而那个调用**不保证**会走到
    ///    <c>AppWindow.Closing</c> 那套拦截，而"关闭时缩到托盘"的判断全在那一处。
    ///    没走到时的表现就是用户看到的：点了 × 软件直接退出、托盘里什么都没有。
    /// ★ 现在它与系统那条关窗走**同一个决定**（见 <see cref="RequestClose"/>）：
    ///   点 × 、Alt+F4、任务栏右键"关闭窗口"三条路的行为完全一致。
    /// </summary>
    private void CaptionClose_Click(object sender, RoutedEventArgs e) => RequestClose();

    /// <summary>按窗口当前状态把最大化按钮的字形换成 □（可最大化）或 ❐（可还原）。</summary>
    private void SyncCaptionGlyph()
    {
        try
        {
            if (CaptionMaxGlyph is null) return;

            var max = HostPresenter?.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized;

            // ★ E922 最大化 / E923 还原（Segoe Fluent 的标准码位，与系统标题栏同一套字形）；
            //   WinUI 的 Symbol 枚举里没有 ChromeMaximize/ChromeRestore，所以这里直接改 Glyph。
            CaptionMaxGlyph.Glyph = max ? "\uE923" : "\uE922";
        }
        catch
        {
            // 换不成字形不影响使用
        }
    }

    public MainWindow()
    {
        Services.StartupLog.Write("主窗口：开始加载 MainWindow.xaml");
        InitializeComponent();
        ContentFrame.Navigated += ContentFrame_Navigated;
        ContentFrame.NavigationFailed += ContentFrame_NavigationFailed;
        Services.StartupLog.Write("主窗口：XAML 已加载");

        // ★★ 2026-10 按用户要求：去掉系统那条白色标题栏，改成"内容延伸到顶部"。
        //    · 最上面 40px 由我们自己的 TitleBarHost 占住（可拖动、双击最大化/还原）；
        //    · 最小化 / 最大化-还原 / 关闭三个按钮**仍由系统画**在右上角 ——
        //      位置、悬停高亮、贴靠布局、高 DPI 全不用自己实现（见 MainWindow.xaml 的注释）；
        //    · 按钮底色设成透明，于是它与窗口融为一体，不再是一条白栏。
        //    ★ 设不上就退回系统标题栏：难看一点，但窗口照常能用，绝不能因为这条启动不了。
        //  ★★ 兼容模式（见 Services/BootHealth）里**整段跳过**：
        //     自绘标题栏是"锦上添花"，而它同时动 AppWindow / 系统标题栏 / 三个自绘按钮 ——
        //     是"界面出来之前就崩"的常见嫌疑之一。上一次启动已经崩了，这一次就别碰它。
        if (Services.BootHealth.SafeMode)
        {
            Services.StartupLog.Write("主窗口：兼容模式 → 保留系统标题栏（不自绘顶部条）");

            // ★★ 自绘的那套按钮在兼容模式下必须**收掉**（2026-10-15 修，用户截图反馈）：
            //    这一支用的是**系统标题栏**，系统自己会在右上角画最小化/最大化/关闭；
            //    而 TitleBarHost 是 XAML 里的一块普通内容，不会因为"没被 SetTitleBar 选中"
            //    就消失 —— 于是右上角出现**两套窗口按钮**叠在一起，用户点哪个都心里没底。
            //    ★ 顺带把那 40px 的顶部留白归零：它本来是给自绘标题条占位的，
            //      现在上面已经是系统标题栏，再留 40px 就是一条空带。
            try
            {
                HensieyeQuant.Chrome.GeminiShell.ApplySystemTitleBarFallback(
                    TitleBarHost,
                    ShellLayer,
                    FeedbackLayer);
            }
            catch
            {
                // 收不掉也只是难看一点，绝不能让这一点影响启动
            }
        }
        else
        {
            try
            {
                HensieyeQuant.Chrome.GeminiShell.ApplyCustomChrome(
                    TitleBarHost,
                    ShellLayer,
                    FeedbackLayer);

                ExtendsContentIntoTitleBar = true;
                SetTitleBar(TitleBarHost);

                var bar = AppWindow.TitleBar;
                bar.ExtendsContentIntoTitleBar = true;

                // ★★ 2026-10 按用户要求：右上角那三个按钮改成**自己画的 WinUI 原生按钮**
                //    （见 MainWindow.xaml 的 CaptionMin / CaptionMax / CaptionClose）。
                //    所以这里：
                //      ① 不再给系统按钮设底色 —— 那条"白色背景"正是它带来的；
                //      ② 让系统**不要画标题栏**：SetBorderAndTitleBar(边框=true, 标题栏=false)。
                //         边框必须留着 —— 拖动窗口边缘改变大小全靠它；
                //         标题栏不要 —— 系统就不再画它自带的三个按钮（否则会和我们的两套叠在一起）。
                if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter host)
                {
                    host.SetBorderAndTitleBar(true, false);
                }

                // 窗口最大化 / 还原之后，最大化按钮的字形要跟着换（□ ↔ ❐）
                AppWindow.Changed += (_, _) => SyncCaptionGlyph();
                SyncCaptionGlyph();
            }
            catch (Exception ex)
            {
                Services.StartupLog.WriteException("主窗口：自定义顶部条没设上（已退回系统标题栏）", ex);
            }
        }

        WindowChrome.RoundCorners(this);
        WindowChrome.AttachRoundedClientFrame(
            WindowFrame,
            RootGrid,
            HensieyeQuant.Chrome.GeminiChrome.ClientCornerRadiusDip);

        // ★ 窗口尺寸按"**有效像素**"给（1360×900 有效像素），并且不超过屏幕工作区。
        //   · 4K 一体机大屏常是 200%~300% 缩放：按物理像素开窗会只有巴掌大；
        //   · 1366×768 的老机器：写死 900 高会让下沿跑到任务栏下面。
        //   ★ 不能抛异常，也顺带返回一行显示器信息写进启动日志（远程排查用）。
        // ★★ 2026-10 按用户要求：登录这一屏的窗口整体更小（1000×700 有效像素，原来是 1360×900）。
        //    ★ 仍是"有效像素"（高 DPI 一体机上不会开成巴掌大），仍不超过屏幕工作区。
        Services.StartupLog.Write("显示器：" + WindowChrome.ResizeToDesignSize(this, LoginWindowWidth, LoginWindowHeight));

        // ★★ 并且**居中显示**（ResizeToDesignSize 只负责大小与"不越界"，不负责位置）
        CenterOnWorkArea();

        // ★★ 一体机自适应（见 Services/UiScale.cs）：
        //   量一下这块屏，算出"界面缩放系数"，学生首页 / 表格 / 悬浮窗的尺寸与字号都按它放大。
        //   · 4K@100% 的一体机 → 1.75x（字才够大，站在两米外也看得清）
        //   · 4K@150~200%、1920×1080、1366×768 → 1.00x（跟改造前一模一样，老机器不吃亏）
        //   ★ 这里只是"挂上探测"：窗口这时候还没显示出来、XamlRoot 还没有，
        //     真实系数要等窗口内容 Loaded 之后才算得出来（那时会再写一行日志）。
        Services.UiScale.Attach(this);
        Services.StartupLog.Write("自适应：" + Services.UiScale.Report);

        // ★ 窗口标题与左侧栏那几项的文字：按当前语言填一次。
        //   它们不随内容页重建，所以不走 {x:Bind}，由 ApplyChromeText 直接改文字；
        //   语言切换时再调一次（见 ApplyLanguage）。
        ApplyChromeText();

        _ = Services.Native.NativeHost.Ping();

        // ★★ 激活状态：把"接口那一头"接给 Services.Activation（2026-10-15）。
        //   它随后会**立刻问一次服务器**（GET /api/v2/license/state），并把 90 秒轮询开起来。
        //   少了这一步，"恢复上次登录"那条路上客户端永远等不到服务器主动告诉它激活状态
        //   （只有登录响应里才有那个字段），已激活的用户一重启就会看到"未激活"和水印。
        try { Services.Activation.Boot(_state.Auth); } catch { }

        // ★★ 账号头像（2026-12-03）：侧栏底部 / 个人中心入口 / 选身份屏共用一份。
        //    个人中心改完头像会发 Changed，这里接到就刷所有 PersonPicture。
        try
        {
            Services.UserAvatar.Changed += OnUserAvatarChanged;
            if (_state.Auth.IsSignedIn) _ = Services.UserAvatar.RefreshAsync(_state.Auth);
        }
        catch { }

        // ★ 套用主题会碰系统 API（标题栏配色在 Win10 上不支持、个别系统主题资源也可能缺失）。
        //   它失败最多是"颜色不对"，绝不能让它把整个窗口的创建带崩 ——
        //   那用户看到的就是"装完打不开"。
        try
        {
            ApplyTheme();
        }
        catch (Exception ex)
        {
            Services.StartupLog.WriteException("套用主题失败（不影响使用）", ex);
        }

        // ★ 习惯回路（Astra）：每天第一次打开记一笔，算出连续使用天数
        Streak.RecordOpen();

        // 文件选择器需要窗口句柄（非打包应用必须显式绑定，否则会抛异常）
        try
        {
            Shell.MainWindowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        }
        catch
        {
        }

        // 窗口 / 任务栏 / 托盘统一用同一个 assets\Q.ico
        ApplyWindowIcon();

        // ★ 开机静默启动（--background）：这次启动不显示任何界面，
        //   托盘图标就是用户唯一能看见、能点开它的入口 —— 所以**不能等登录之后才装**。
        //   （老规矩是"登录之后才装托盘"：那会儿界面本来就开着、有登录窗，
        //     没有托盘也无所谓；而隐藏启动时不装托盘，等于程序在后台跑着却无从打开。）
        //   已经在登录态的会走下面的 StartSessionFeatures，那里的判断会把这次安装跳过。
        if (Services.StartupArgs.Background)
        {
            InstallTrayIcon();

            // ★ 兜底：这种启动方式**不显示任何界面**，托盘图标是用户唯一能点开它的入口。
            //   万一托盘没装成（通知区异常、被安全软件拦），程序就成了一个
            //   "看不见、也点不开"的幽灵进程 —— 所以宁可直接把窗口显示出来。
            if (_tray is null)
            {
                Services.StartupLog.Write("托盘图标没装成：为避免程序变成隐形进程，改为直接显示窗口");
                try { Activate(); } catch { }
            }
        }

        // ★ 托盘 + 定时自动导出属于"登录之后才该跑起来"的东西。
        //   本窗口现在也可能就停在登录层（冷启动没登录就是这种情况），
        //   所以不能在构造函数里无条件启动 —— 否则会出现
        //   "没登录却在后台往服务器写数据"这种说不清的状态
        //   （原设计把门禁放在 App 层，就是为了避开它）。
        //   已经在登录态（重启后会话还在）就先起；否则等登录成功时再起。
        if (_state.Auth.IsSignedIn)
        {
            StartSessionFeatures();
        }

        // ★ 关窗要能"拦下来"才能实现最小化到托盘。
        //   Window.Closed 是不能取消的，必须用 AppWindow.Closing。
        try { AppWindow.Closing += OnAppWindowClosing; } catch { }
        try { AppWindow.Changed += OnAppWindowChanged; } catch { }

        Closed += OnWindowClosedFinal;

        // 昵称/邮箱改完要立刻反映到侧栏（个人中心页改完会触发这个事件）
        _state.Auth.SessionChanged += OnSessionChanged;

        // ★ 侧栏底部那一块在切换面板时会被摘掉，先留一份原样
        _paneFooter = Nav.PaneFooter;

        // 收起/展开只改头像对齐与名字显隐，不改头像尺寸（避免裁切与跳变）
        try
        {
            Nav.PaneOpened += (_, _) => SyncAccountFooterLayout();
            Nav.PaneClosed += (_, _) => SyncAccountFooterLayout();
        }
        catch { }

        // 消息：侧栏列表直接绑到消息中心，缩到托盘时的通知由 OnMessageArrived 弹。
        // ★ 订阅加在单例（AppState）上，关窗时必须在 UnhookSession 里摘掉。
        MessageList.ItemsSource = _state.Messages.Items;
        _state.Messages.Arrived += OnMessageArrived;
        _state.Messages.Items.CollectionChanged += OnMessagesChanged;
        UpdateMessageEmpty();

        RefreshAccountText();
        SyncAccountFooterLayout();
        RefreshChooserText();

        // ★ 登录面板是主窗口里的**一层**：它报"登录成功"后就地切到"选面板"，
        //   整个过程不换窗口 —— 窗口在桌面上的位置因此全程不变。
        LoginPane.SignedIn += (_, _) => OnSignedIn();

        // ★★ 激活状态的答复（2026-10-15 新增）：服务器**明确**说"这个账号没激活"时，
        //    要把他挡在软件外面（见 OnActivationAnswered）。
        //    ★ 登录那一步本来就有一道门（见 LoginView.EnterWorkspaceOrActivate），
        //      这里补的是**"恢复上次登录"**那条不经过登录的路：
        //      冷启动时会话还留在本机、界面直接进主区，少了这一声就会绕过激活。
        //    ★ 静态事件：关窗时在 UnhookSession 里摘掉。
        try { Services.Activation.Answered += OnActivationAnswered; } catch { }

        // ★ 服务器公告也是**一层**（在 RootGrid 里，声明在最上面）：
        //   用户把它关掉 → 这一层跟着藏起来。
        NoticePane.Closed += (_, _) => NoticeLayer.Visibility = Visibility.Collapsed;

        // 四种开局都在同一个窗口里换层：
        //   没登录（冷启动）  → 登录层
        //   已登录、本地许可证说已激活、没选面板 → 选身份那一屏
        //   已登录、本地许可证说已激活、选过面板 → **直接进那一端**
        //   已登录、但本地看不出已激活（2026-10-15 新增）→ 先停在登录层等服务器答复
        //
        // ★★ 2026-10 按用户要求："**选好身份之后，关掉软件再打开不要再问一遍**"。
        //    身份本来就记在本机（AppState 从 settings.json 的 panel 读回来，见那里的说明），
        //    所以这里照着记忆走即可；换身份走设置页的「切换身份」（SwitchPanel 会清掉它）。
        // ★ 而"**登录成功之后**"那一次仍然**必问**（见 OnSignedIn）——
        //   教室里一台机器换个人用，登录了就该重新选一遍自己那一端。
        if (!_state.Auth.IsSignedIn)
        {
            ShowLoginLayer();
        }
        else
        {
            // 2026-12：登录后即可进入软件。未开通月付时只锁付费能力，不再拦在密钥屏。
            if (_state.Panel is null)
            {
                ShowPanelChooser();
            }
            else
            {
                EnterPanel(_state.Panel.Value);
            }
        }

        // ★★ 到这里才算"启动成功"：窗口建出来了、第一层界面（登录 / 选面板 / 主界面）也切好了。
        //    启动健康据此把"连续失败"计数清零、记下这台机器要不要兼容模式（见 Services/BootHealth）。
        //    ★ 放在构造函数**最后**是刻意的：这一行之前的东西（XAML、顶部条、窗口尺寸、
        //      第一层界面）都成了，才算真的起来；中途崩掉的话这一行不会被执行到。
        Services.BootHealth.MarkUiReady();
    }

    // ============================================================
    //  服务器公告（盖在整个界面之上的一层，内容来自服务器的 notice.json）
    // ============================================================

    /// <summary>
    /// 显示一条（或一批）服务器公告，盖在当前界面之上。
    /// 返回**是否真的显示出来了** —— 调用方（App 里的公告轮询）靠它决定
    /// 要不要把这批公告记为"看过了"，免得窗口还没建好就被记成已读。
    /// </summary>
    public bool ShowNotice(List<Notice> notices)
    {
        try
        {
            if (notices is null || notices.Count == 0) return false;

            NoticePane.Present(notices);
            NoticeLayer.Visibility = Visibility.Visible;
            return true;
        }
        catch
        {
            // 公告显示不出来不该影响主程序
            return false;
        }
    }

    /// <summary>
    /// 标记模式的遮罩：把左侧导航栏那一块也压暗、点不动，并做一次淡入淡出。
    ///
    /// ★ 为什么必须在这里做：页面里那三块遮罩盖的是页面自己的行与列，
    ///   而导航栏在页面**之外**（它是本窗口 ShellLayer 里的 NavigationView），
    ///   不盖住它，标记时仍然能点左侧切换页面 —— 那就不是"只能操作表格"了。
    /// ★ 宽度取导航栏的**当前**宽度：展开时 OpenPaneLength（240）、
    ///   收起时 CompactPaneLength（48）。两处用的是同一个来源，不会对不齐。
    /// ★ 打开时先摆好宽度再淡入；关闭时淡出完再藏起来（见 FadePaneSpot）。
    /// </summary>
    public void SetPaneSpotlight(bool on)
    {
        try
        {
            if (!on)
            {
                FadePaneSpot(0);
                return;
            }

            PaneSpotLayer.Width = Nav.IsPaneOpen ? Nav.OpenPaneLength : Nav.CompactPaneLength;
            PaneSpotLayer.Visibility = Visibility.Visible;

            FadePaneSpot(1);
        }
        catch
        {
            // 遮罩画不出来不该影响标记本身
        }
    }

    /// <summary>
    /// 遮罩的淡入 / 淡出。
    /// ★ 只动 Opacity（合成属性）—— 不触发重新布局，所以是满帧的流畅，
    ///   和旁边那块"页面内遮罩"用的是同一个做法。
    /// </summary>
    private void FadePaneSpot(double to)
    {
        try
        {
            var fade = new DoubleAnimation
            {
                From = PaneSpotLayer.Opacity,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };

            Storyboard.SetTarget(fade, PaneSpotLayer);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var storyboard = new Storyboard();
            storyboard.Children.Add(fade);

            if (to <= 0)
            {
                storyboard.Completed += (_, _) =>
                {
                    // 动画跑完之前又被打开的话，不能顺手把它藏掉
                    if (PaneSpotLayer.Opacity < 0.5) PaneSpotLayer.Visibility = Visibility.Collapsed;
                };
            }

            storyboard.Begin();
        }
        catch
        {
            // 动画出问题就退成瞬间切换，功能不受影响
            PaneSpotLayer.Visibility = to > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ============================================================
    //  账号
    // ============================================================

    /// <summary>
    /// 服务器对"这个账号激活了没"的答复到了（2026-10-15 新增，见 Services.Activation.Answered）。
    ///
    /// ★★ 为什么主窗口要管这件事：激活那道门长在**登录那一步**
    ///    （见 LoginView.EnterWorkspaceOrActivate），而"恢复上次登录"那条路
    ///    （冷启动时会话还在本机）**不经过登录**、直接进软件 ——
    ///    少了这里，未激活的账号只要关掉软件再打开就绕过去了。
    ///
    /// ★ 处理放在 UI 线程上：这一声是从网络响应的续体里来的
    ///   （ConfigureAwait(false) 之后可能在别的线程上），碰 XAML 会抛异常。
    /// </summary>
    private void OnActivationAnswered()
    {
        try
        {
            if (DispatcherQueue is null) return;

            if (DispatcherQueue.HasThreadAccess)
            {
                GuardActivation();
                return;
            }

            DispatcherQueue.TryEnqueue(GuardActivation);
        }
        catch
        {
            // 判断不了就不动 —— 宁可放过这一次，也不能因为一次异常把人关在门外
        }
    }

    /// <summary>
    /// 答复说"没激活" → 把人送回登录层那一屏"输入密钥"
    /// （已经在登录层就地停住，不再来回切）。
    ///
    /// ★★ 只在**服务器明确说没激活**时才会走到（<see cref="Services.Activation.IsOn"/> 为 false）：
    ///   · 断网 / 401：RefreshFromServerAsync 那边保持现状，压根不会发这一声；
    ///   · unknown（服务器还没部署激活模块）：那边当作已激活，也不会走到这里。
    ///   所以不会出现"网络抖一下就把正在用的人踢出去"。
    /// ★ 这一声之后软件里就只剩这一屏：那三块功能本来就进不去，右边那条水印也跟着让位。
    /// </summary>
    private void GuardActivation()
    {
        try
        {
            // ★★ 启动那条"先演加载动画、再等服务器第一句答复"的路（见构造函数）：
            //    · 答复说"已激活" → 这才真正进软件（see EnterAfterStartupWait）；
            //    · 说"没激活" → 这时才露密钥框（动画演完时若答复还没到，不会抢先弹）。
            //    ★ 这一支必须排在下面那句 IsOn 早退**之前**：已激活时要往前走，不是溜走。
            if (_startupWaitingForActivation)
            {
                EnterAfterStartupWait();
                return;
            }

            ApplyActivationState();
        }
        catch
        {
            // 切层失败也不能让软件崩：最坏是停在原处，下一个轮询周期还会再来一次
        }
    }

    /// <summary>
    /// 启动时那遍加载动画演完了（见构造函数里"等激活答复"那条路）。
    ///
    /// ★★ 到这一刻，服务器的答复**可能**已经来了 —— 来了就按它进：
    ///   · 已激活 → 这才真正进软件；
    ///   · 没激活 / 还没答复 → 停在"输入密钥"（**不再重演**动画：刚演完）。
    ///     答复晚一步才说"已激活"也不要紧：那一句会走
    ///     OnActivationAnswered → GuardActivation → <see cref="EnterAfterStartupWait"/> 把人领进去。
    /// </summary>
    private void OnStartupBrandDone()
    {
        try
        {
            if (_state.Auth.IsSignedIn)
            {
                EnterAfterStartupWait();
                return;
            }

            // 会话都没了（启动这几秒里失效了）：停在首屏
            _startupWaitingForActivation = false;
            ShowLoginLayer();
        }
        catch
        {
            // 判断不了就停在登录层：下一个答复周期还会再来
            _startupWaitingForActivation = false;
        }
    }

    /// <summary>
    /// 服务器确认"这个账号已激活" → 把"启动时先停在登录层等答复"的人领进软件。
    ///
    /// ★★ 为什么要**延后一个界面帧**：用户手点「激活」那条路会在同一段代码里紧接着
    ///   发 <c>SignedIn</c>（见 LoginView.ActivateSubmit_Click），那条走
    ///    <see cref="OnSignedIn"/>、自己会把界面切好。抢在它前面切一次，用户就会看到
    ///    "面板闪了一下、又弹出选身份"；延后一帧，让 OnSignedIn 先跑（它会把下面那句
    ///    判断用的标记清掉），这一支就自然让位了。
    /// </summary>
    private void EnterAfterStartupWait()
    {
        var queue = DispatcherQueue;
        if (queue is null)
        {
            EnterAfterStartupWaitNow();
            return;
        }

        queue.TryEnqueue(EnterAfterStartupWaitNow);
    }

    private void EnterAfterStartupWaitNow()
    {
        // 已经被 OnSignedIn（手点激活 / 重新登录）领进去了 → 这一支什么都不做
        if (!_startupWaitingForActivation) return;

        _startupWaitingForActivation = false;

        try
        {
            // ShowLoginLayer 那一趟把会话的后台任务停了（见 StopSessionFeatures），
            // 从"停在登录层"切进软件之前必须补回来 —— 否则托盘与定时自动导出都不会再跑。
            StartSessionFeatures();

            // 与构造函数里那条"会话还在"的路走**同一个判断**：记过身份就直接进，没记过才问
            if (_state.Panel is null)
            {
                ShowPanelChooser();
            }
            else
            {
                EnterPanel(_state.Panel.Value);
            }
        }
        catch
        {
            // 进不去就停在原处：下一次答复还会再来一遍
        }
    }

    /// <summary>
    /// 会话还在、但本地看不出"已激活"时，启动要**先停在登录层等服务器第一句答复**
    /// （见构造函数那条分支）。
    /// ★ 置真期间 GuardActivation 只做一件事：答复说"已激活"就把人领进软件
    ///   （见 <see cref="EnterAfterStartupWait"/>）。
    /// </summary>
    private bool _startupWaitingForActivation;

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        // ★ 会话没了（退出登录 / 被踢失效）→ "启动时停在登录层等答复"那个状态也随之作废：
        //   它描述的是"上一次会话还等着被判定"，人都不在了就没有可判的了。
        //   （留着它只会让 GuardActivation 的这一支继续空转。）
        try
        {
            if (!_state.Auth.IsSignedIn) _startupWaitingForActivation = false;
        }
        catch
        {
        }

        // ★ 这个事件可能在**后台线程**上被触发：登录/刷新令牌的请求续接走了
        //   ConfigureAwait(false)，于是 AuthApi 回写会话（SetSession）时人还在
        //   线程池线程上。而下面两行要改界面 —— 在非 UI 线程改 XAML 会抛
        //   COMException 0x8001010E（RPC_E_WRONG_THREAD），登录流程就断在
        //   "回写会话"这一步：点了登录、界面却停在登录页不动，什么提示都没有。
        //
        //   ★ 单窗口改造之前不会撞上：那时登录期间主窗口是关掉的、没订阅这个事件，
        //     新主窗口是在登录**之后**才创建、自己读会话 —— 正好绕开了这一点。
        void Apply()
        {
            RefreshAccountText();
            RefreshChooserText();
            if (_state.Auth.IsSignedIn) _ = Services.UserAvatar.RefreshAsync(_state.Auth);
            else Services.UserAvatar.Clear();
        }

        if (DispatcherQueue.HasThreadAccess) Apply();
        else DispatcherQueue.TryEnqueue(Apply);
    }

    private void UnhookSession()
    {
        // AppState 是单例，事件订阅必须在这里摘掉，否则关掉的窗口会一直被引用
        try { _state.Auth.SessionChanged -= OnSessionChanged; } catch { }

        // ★ 激活状态那一声也是静态事件（见 OnActivationAnswered）：不摘掉的话，
        //   关掉的窗口会被它一直引用着。
        try { Services.Activation.Answered -= OnActivationAnswered; } catch { }
        try { Services.UserAvatar.Changed -= OnUserAvatarChanged; } catch { }
        try { _state.Messages.Arrived -= OnMessageArrived; } catch { }
        try { _state.Messages.Items.CollectionChanged -= OnMessagesChanged; } catch { }
        try { _msgTimer?.Stop(); } catch { }
    }

    private void RefreshAccountText()
    {
        var user = _state.Auth.Session;
        if (user is null)
        {
            AccountText.Text = Services.Loc.T("nav.notSignedIn");
            Services.UserAvatar.Clear();
            _ = ApplyShellAvatarsAsync();
            return;
        }

        // ★ 只显示昵称（没有昵称就用账号名）。
        //   这里刻意不显示任何身份字样：软件里就是"一个人的账号"，
        //   不是"某个角色"；身份属于服务端内部的事，不该出现在界面上。
        var name = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName;
        AccountText.Text = name;
        ToolTipService.SetToolTip(AccountText, name + "（" + user.Username + "）");
        ToolTipService.SetToolTip(AccountFooterButton, name + "（" + user.Username + "）");

        Services.UserAvatar.SetDisplayName(name);
        _ = ApplyShellAvatarsAsync();
    }

    private void AccountFooter_Click(object sender, RoutedEventArgs e) => ShowProfile();

    /// <summary>
    /// 头像固定在与菜单项 IconColumn 同宽的 40 列里居中，收起/展开不挪位；
    /// 只切换名字显隐（展开时显示）。
    /// </summary>
    private void SyncAccountFooterLayout()
    {
        try
        {
            if (AccountText is null) return;
            AccountText.Visibility = Nav.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Services.StartupLog.WriteException("侧栏头像对齐失败（不影响使用）", ex);
        }
    }

    private void OnUserAvatarChanged()
    {
        try
        {
            if (DispatcherQueue is null) return;
            if (DispatcherQueue.HasThreadAccess) _ = ApplyShellAvatarsAsync();
            else DispatcherQueue.TryEnqueue(() => _ = ApplyShellAvatarsAsync());
        }
        catch { }
    }

    /// <summary>把 UserAvatar 画到侧栏底部与选身份屏（个人中心菜单项只用系统图标，避免被裁切）。</summary>
    private async Task ApplyShellAvatarsAsync()
    {
        try
        {
            // 学生端会暂时卸掉 PaneFooter：控件还在，但别在卸/装中间硬刷，吞掉即可
            await Services.UserAvatar.ApplyFooterAsync(
                FooterAvatarFallback, FooterAvatarEllipse, FooterAvatarBrush);
        }
        catch (Exception ex)
        {
            Services.StartupLog.WriteException("侧栏头像刷新失败（不影响使用）", ex);
        }

        try
        {
            await Services.UserAvatar.ApplyAsync(ChooserAvatar);
        }
        catch (Exception ex)
        {
            Services.StartupLog.WriteException("选身份头像刷新失败（不影响使用）", ex);
        }
    }

    // ============================================================
    //  面板选择（登录后的第一屏）
    // ------------------------------------------------------------
    //  · 学生管理面板：只有表格与加减分，侧栏只有设置
    //  · 班主任管理面板：原来的完整功能
    //
    //  ★ 两个面板用的是同一个账号、同一张表、服务器上同一个 Excel 文件：
    //    学生点一下「＋」，表格页的保存逻辑照常把整张表写回服务器，
    //    服务器再把 Excel 原地重写一遍 —— 班主任那边最多 8 秒后自己就变。
    //    所以这里选的只是"界面露出多少功能"，不是"能看哪份数据"。
    // ============================================================
    private void ShowPanelChooser()
    {
        // ★ 换到这一屏之前把「反馈」层收掉：它盖在整屏之上，留着会把选面板这一屏挡住
        //   ★「支持开发」捐赠层同理，一起收掉。
        CloseFeedback();

        // ★★ 三层互斥（2026-12-03 修闪退/叠层）：
        //    以前这里只亮 Chooser、不关 Login —— 激活等待 / 登录后进选面板时，
        //    登录层仍 Visible 且声明在上层，就会和选身份/主界面叠在一起。
        ShowExclusiveLayer(ChooserLayer);
        Title = Services.Loc.T("app.title.chooser");

        // ★★ 头像走 UserAvatar（2026-12-03）：与侧栏 / 个人中心同一份，改完到处一起变。
        _ = Services.UserAvatar.RefreshAsync(_state.Auth);
    }

    /// <summary>
    /// 主窗口三层（登录 / 选身份 / 主界面）同一时刻只亮一层。
    /// ★ 漏关任何一层都会叠在一起（用户看到「进了教师端/学生端，登录界面还在」）。
    /// </summary>
    private void ShowExclusiveLayer(UIElement layer)
    {
        try
        {
            LoginLayer.Visibility = ReferenceEquals(layer, LoginLayer)
                ? Visibility.Visible : Visibility.Collapsed;
            ChooserLayer.Visibility = ReferenceEquals(layer, ChooserLayer)
                ? Visibility.Visible : Visibility.Collapsed;
            ShellLayer.Visibility = ReferenceEquals(layer, ShellLayer)
                ? Visibility.Visible : Visibility.Collapsed;

            // 进其它层时加载遮罩也必须收掉，否则会盖住半透明一片
            if (!ReferenceEquals(layer, ShellLayer))
                StartupLoadingLayer.Visibility = Visibility.Collapsed;

            UpdateWatermarkVisibility();
            UpdateLoginChrome();
        }
        catch (Exception ex)
        {
            Services.StartupLog.WriteException("切层失败", ex);
        }
    }

    /// <summary>
    /// 把 dataURL（<c>data:image/png;base64,xxxx</c>）里的正文解成字节。
    /// ★ 只认"逗号之后"那一段：前面那截 MIME 声明对解码没用。
    ///   ★ 万一服务器哪天直接存的是裸 base64（没有前缀），这里也照样能解。
    /// ★ 解不出来（空串 / 不是合法 base64）返回 null —— 调用方按"没有头像"处理。
    /// </summary>
    private static byte[]? DecodeDataUrl(string dataUrl)
    {
        try
        {
            if (string.IsNullOrEmpty(dataUrl)) return null;

            var comma = dataUrl.IndexOf(',');
            var payload = comma >= 0 ? dataUrl.Substring(comma + 1) : dataUrl;

            return Convert.FromBase64String(payload.Trim());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 回到"选身份"那一屏（**不登出**）。设置页的「切换身份」调它。
    ///
    /// ★ 必须连"记住的那一份"（settings.json 的 panel）一起清掉 ——
    ///   否则下次打开又会被带回去，用户会觉得"我明明换过了却没生效"。
    /// </summary>
    public void SwitchPanel()
    {
        try
        {
            _state.Panel = null;

            _state.Settings.Panel = "";
            _state.Settings.Save();

            // 回到"选身份"那一屏就等于离开了表格：
            // 窗口尺寸收回登录那一档（学生端铺满屏幕 + 进面板时放过的那一档，见
            // RestoreLoginWindowSize），学生端的桌面悬浮栏也一并收掉
            RestoreLoginWindowSize();
            Views.HubDock.CloseAll();

            ShowPanelChooser();
        }
        catch
        {
            // 切不过去也不该把界面搞乱
        }
    }

    /// <summary>
    /// 把窗口摆到当前显示器工作区的正中间。
    ///
    /// ★ 只负责**位置**（大小是 WindowChrome 那两件事：开窗时的 ResizeToDesignSize、
    ///   进面板时的 GrowToDesignSize）。
    /// ★ 失败只影响位置，绝不能让它把窗口创建（或者进面板）带崩 → 整段单独 try。
    /// </summary>
    private void CenterOnWorkArea()
    {
        try
        {
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
                AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);

            if (area is not null)
            {
                var wa = area.WorkArea;
                var size = AppWindow.Size;

                AppWindow.Move(new Windows.Graphics.PointInt32(
                    wa.X + Math.Max(0, (wa.Width - size.Width) / 2),
                    wa.Y + Math.Max(0, (wa.Height - size.Height) / 2)));
            }
        }
        catch (Exception ex)
        {
            Services.StartupLog.WriteException("主窗口：居中显示没做成（不影响使用）", ex);
        }
    }

    /// <summary>
    /// 还原学生端铺满屏幕的窗口（进学生端时铺的，见 EnterPanel）。
    /// ★ 没铺过就什么都不做；老师自己最大化过的窗口也不会被我们改小。
    /// </summary>
    private void RestoreFittedWindow()
    {
        if (!_fittedWindow) return;

        _fittedWindow = false;
        Services.UiScale.Unfit(this);
    }

    /// <summary>
    /// 回到"登录那一屏"的窗口档位：把窗口收回
    /// <see cref="LoginWindowWidth"/>×<see cref="LoginWindowHeight"/>（有效像素）并重新居中。
    ///
    /// ★★ 2026-10-15 新增（起因：用户报"从表格界面退出登录后，登录界面的窗口大小不变"）：
    ///   进面板时窗口会被 <see cref="WindowChrome.GrowToDesignSize"/> 放大到看表格的那一档
    ///   （见 <see cref="EnterPanel"/>），而那个 API 的规矩是"**只放大、不缩小**"
    ///   （用户自己拉大的窗口不能被我们改小）—— 于是"缩回去"这一半一直没有着落，
    ///   退出登录就顶着一张表格尺寸的大窗口看登录页。
    ///
    /// ★ 两件事都要做，缺一不可：
    ///   ① 撤掉学生端那一下"铺满屏幕"（<see cref="RestoreFittedWindow"/>）；
    ///   ② 收回我们自己放大的那一档（<see cref="_grownWindow"/>）。
    /// ★ 只动**我们自己**放的那一档：用户亲手拉大的窗口一个字都不碰
    ///   （进面板时 GrowToDesignSize 没放大过 → _grownWindow 是 false → 这一支直接返回）。
    /// ★ 用 ResizeToDesignSize 而不是 GrowToDesignSize：后者"只放大、不缩小"，
    ///   正是这里需要反过来做的事。
    /// </summary>
    private void RestoreLoginWindowSize()
    {
        try
        {
            RestoreFittedWindow();

            if (!_grownWindow) return;
            _grownWindow = false;

            Services.StartupLog.Write("回登录层：窗口收回 "
                + LoginWindowWidth + "×" + LoginWindowHeight + " 有效像素");

            WindowChrome.ResizeToDesignSize(this, LoginWindowWidth, LoginWindowHeight);

            // 缩小之后重新居中：不然窗口是"原地不动地瘦下来"，看着偏在右上角
            CenterOnWorkArea();
        }
        catch (Exception ex)
        {
            // 缩不回去最多是"窗口大一点"，绝不能因此不让人登录
            Services.StartupLog.WriteException("回登录层：收回窗口尺寸失败（不影响使用）", ex);
        }
    }

    private void EnterPanel(PanelMode mode)
    {
        _state.Panel = mode;

        // ★ 记到本机（settings.json 的 panel）：下次打开直接进这一端，
        //   不再每次都让用户在两张大卡片里再选一遍。
        //   失败也无所谓 —— 最多是下次多问一遍，不影响这次进入。
        try
        {
            _state.Settings.Panel = AppState.TextOf(mode);
            _state.Settings.Save();
        }
        catch
        {
            // 存不下就下次再问一遍
        }

        // ★★ 先切层再干别的：必须收起登录层，否则会与主界面重合（见 ShowExclusiveLayer）。
        ShowExclusiveLayer(ShellLayer);

        // ★ 进面板时同样把「反馈」层收掉（它盖在整屏之上，留着会挡住刚进的那一屏）
        //   ★「支持开发」捐赠层同理，一起收掉。
        CloseFeedback();

        Title = mode == PanelMode.Student
            ? Services.Loc.T("app.title.student")
            : Services.Loc.T("app.title.teacher");

        // 进面板再确保头像是最新的（侧栏 / 学生首页都靠它）
        // ★ 已拉过就不再强制 Refresh，减少切层瞬间的并发 UI 改动（曾导致闪退）
        if (!Services.UserAvatar.Fetched)
            _ = Services.UserAvatar.RefreshAsync(_state.Auth);
        else
            _ = ApplyShellAvatarsAsync();

        // ★★ 进面板先把窗口放大到"看表格用的尺寸"（2026-10 按用户要求）：
        //    登录那一屏是 1000×700，进到表格就太挤了（一屏信息很多）。
        //    ★ 只放大、不缩小 —— 用户自己拉大了就不动他的（见 WindowChrome.GrowToDesignSize）。
        //    ★ 学生端下面紧接着会被 FitToScreen 铺满，这一步对它只是无害的铺垫。
        if (WindowChrome.GrowToDesignSize(this, WorkWindowWidth, WorkWindowHeight))
        {
            // ★ 记一笔"这是我们放的"：退回登录层时要把这一档收回去
            //   （见 RestoreLoginWindowSize）—— 否则就是"顶着一张表格尺寸的大窗口看登录页"。
            _grownWindow = true;

            // 放大了要重新居中：不然窗口是"往右下角长"的，看着像跑偏了
            CenterOnWorkArea();
        }

        ApplyPanelToShell(mode);

        // ★★ 学生端要**占满整块屏**：教室里那台一体机就是"学生操作台"，
        //   窗口只占中间一小块（4K 屏上尤其夸张：1360×900 只占屏的三分之一）
        //   等于白白浪费大屏 —— 而学生是站着、隔着两米看的。
        //   ★ 这里是"铺满窗口"，不改任何字号；字号由 UiScale 那套系数负责。
        //   ★ 只铺一次、且只在窗口确实偏小的时候铺（见 UiScale.FitToScreen）：
        //     老师自己摆好的窗口尺寸不会被我们反复改动。
        //   ★ 退出学生端（回班主任端 / 回选面板那一屏）会把窗口还原回去。
        if (mode == PanelMode.Student)
        {
            _fittedWindow = Services.UiScale.FitToScreen(this);
        }
        else
        {
            RestoreFittedWindow();
        }

        // ★★ 桌面悬浮栏（学生端首页那两个「桌面悬浮窗」开关，见 Views/HubDockWindow）：
        //   · 进学生端 → 按本机设置把开着的栏建出来（主窗口最小化/缩托盘时它们仍在桌面上）；
        //   · 离开学生端 → 两条都收掉：它们是"学生操作台"上的东西，
        //     老师端的界面上不该一直挂着学生端的两条栏。
        //   ★★ 兼容模式：**不建**这几条桌面悬浮栏（见 Services/BootHealth）——
        //      它们每一扇都是**独立的顶层窗口**，是最"重"、也最容易在怪机器上出问题的一环。
        // 旧三条独立悬浮栏已停用；后台时改走桌面右侧边缘条（DesktopRail）
        Views.HubDock.CloseAll();
        SyncDesktopRail();

        // ★ 学生端落在「入口页」：那一屏中间只有两个圆按钮（量化表 / 设置），
        //   左上角一个头像（见 Views/StudentHubPage）—— 点「量化表」才进表格。
        //   班主任端照旧直接落在表格上。
        SelectNavItem(mode == PanelMode.Student ? "home" : "sheets");

        // 学生端：开始盯着服务器上的缘由记录（有新东西就进侧栏列表 / 弹通知）
        if (mode == PanelMode.Student) StartMessageWatch();

        // 老师端：开始盯着"学生那边刚做了什么"（长条 / 卡片 / 右下角通知）
        if (mode == PanelMode.Head) StartActivityWatch();

        // ★ 新手引导（Astra）：第一次进班主任端时弹一次「三步开始」
        if (mode == PanelMode.Head) ShowOnboardingIfNeeded();
    }

    /// <summary>
    /// 按面板重建侧栏。
    ///
    /// ★★ 学生端**整条左侧栏都不显示**（2026-10 改造）：
    ///   学生界面只剩"左上角一个头像 + 中部消息中心 + 下部两个圆按钮"
    ///   （见 Views/StudentHubPage）—— 没有导航菜单、没有底部账号名，
    ///   连左上角那个三横按钮也收掉。
    ///   · 进表格：首页那个「量化表」圆按钮（表格页工具条上有「首页」回得来）；
    ///   · 进设置：首页那个「设置」圆按钮（设置页左上角有「返回主页」）；
    ///   · 进个人中心：首页左上角的头像（个人中心页左上角有「返回主页」）。
    ///   ★ 消息中心（侧栏里那份列表）**已经搬到学生首页正中了**（见 StudentHubPage）：
    ///     侧栏藏起来后，屏幕上原本再也没有地方能看到它，只能靠右下角通知闪一下。
    ///     右下角那条通知照旧弹（见 OnMessageArrived），两条路互不影响。
    ///
    /// ★ 班主任端：窄图标栏 + 表格 / 设置等；底部只有「头像 + 名字」进个人中心。
    /// </summary>
    private void ApplyPanelToShell(PanelMode mode)
    {
        var paneFooter = _paneFooter;

        Nav.MenuItems.Clear();
        Nav.FooterMenuItems.Clear();

        if (mode == PanelMode.Student)
        {
            Nav.PaneFooter = null;
            MessagePane.Visibility = Visibility.Collapsed;

            // IsPaneVisible=False：侧栏连同它占的那条位置一起收掉，内容区铺满整个窗口。
            // IsPaneToggleButtonVisible=False：连左上角那个三横按钮也不留
            //   —— 留着的话屏幕上会多出一个"点开还是空的"按钮。
            Nav.IsPaneVisible = false;
            Nav.IsPaneToggleButtonVisible = false;
            return;
        }

        // 回到班主任端：侧栏与三横按钮都恢复
        Nav.IsPaneVisible = true;
        Nav.IsPaneToggleButtonVisible = true;
        Nav.PaneDisplayMode = NavigationViewPaneDisplayMode.LeftCompact;
        MessagePane.Visibility = Visibility.Collapsed;

        // ★ 成绩分析放在教师端上方（自研规则引擎，导入成绩单后自动识别与建议）
        Nav.MenuItems.Add(NavItem("grades", Services.Loc.T("nav.grades"), Symbol.Calculator));

        Nav.MenuItems.Add(NavItem("sheets", "班级量化表", Symbol.ViewAll));

        // ★ 惩罚库（2026-11-27 新增）：老师在这里自定义"抽到惩罚后显示什么"，
        //   学生端首页右栏的「惩罚抽取」抽的就是这份库（见 Views/PunishLibraryPage）。
        Nav.MenuItems.Add(NavItem("punish", Services.Loc.T("nav.punishLib"), Symbol.Important));

        Nav.MenuItems.Add(NavItem("seats", Services.Loc.T("nav.seatMap"), Symbol.People));

        Nav.MenuItems.Add(NavItem("settings", "设置", Symbol.Setting));
        // ★ 个人中心不进 FooterMenuItems：只留 PaneFooter 的「头像 + 名字」一个入口
        if (paneFooter is not null) Nav.PaneFooter = paneFooter;
        SyncAccountFooterLayout();
    }

    /// <summary>
    /// 新手引导（Astra）：第一次进班主任端弹一次「三步开始」。
    /// ★ 只看一次（AppSettings.Onboarded 记着）；弹不出来也不挡使用。
    /// ★ 用 ContentDialog：一句话交代三步，不打断"已经落在表格上"这件事。
    /// </summary>
    private async void ShowOnboardingIfNeeded()
    {
        try
        {
            if (_state.Settings.Onboarded) return;
            _state.Settings.Onboarded = true;
            _state.Settings.Save();

            var steps = new StackPanel { Spacing = 10 };
            steps.Children.Add(new TextBlock
            {
                Text = Services.Loc.T("onboard.step1"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
            });
            steps.Children.Add(new TextBlock
            {
                Text = Services.Loc.T("onboard.step2"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
            });
            steps.Children.Add(new TextBlock
            {
                Text = Services.Loc.T("onboard.step3"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
            });

            var dialog = new ContentDialog
            {
                Title = Services.Loc.T("onboard.title"),
                Content = steps,
                PrimaryButtonText = Services.Loc.T("onboard.start"),
                CloseButtonText = Services.Loc.T("common.close"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot,
            };
            await dialog.ShowAsync();
        }
        catch
        {
            // 引导弹不出来不挡使用
        }
    }

    // ============================================================
    //  消息（学生端侧栏列表 + 缩到托盘时的右下角通知）
    // ------------------------------------------------------------
    //  消息内容就是服务器上的缘由记录（谁、什么时候、给谁、加减多少、为什么），
    //  所以老师端一操作，学生端最多 10 秒就会看到。
    // ============================================================
    private void StartMessageWatch()
    {
        if (_msgTimer is null)
        {
            _msgTimer = DispatcherQueue.CreateTimer();
            _msgTimer.Interval = TimeSpan.FromSeconds(10);
            _msgTimer.IsRepeating = true;
            _msgTimer.Tick += (_, _) => _ = _state.Messages.RefreshAsync();
        }
        _msgTimer.Start();

        _ = _state.Messages.RefreshAsync();      // 立刻拉一次，不用等 10 秒
    }

    /// <summary>
    /// 本机这会儿是不是**教室端**（学生面板）。
    ///
    /// ★ 右下角那扇通知窗（Views/ScoreToastWindow）两端共用同一份，
    ///   靠它决定"这条弹给谁看"：
    ///     · 教室端 → 只弹**老师端**的操作；
    ///     · 班主任端（含还没选身份那一屏）→ 只弹**学生端**的操作。
    ///   两边正好相反，见 OnMessageArrived 与 OnActivityArrived。
    /// </summary>
    private bool IsClassroomEnd => _state.Panel == PanelMode.Student;

    /// <summary>
    /// 服务器上的「缘由记录」里来了一条新东西 —— 这条链路上装的都是**老师端做的**操作。
    ///
    /// ★★ 分端规则（2026-10 明确）：**教室端才弹，弹出来的是老师端的操作**。
    ///   教室端（学生面板）屏幕上没有消息列表（整条侧栏都收掉了，见 ApplyPanelToShell），
    ///   老师刚给谁加减了分，只有右下角这条通知能让他们立刻知道 —— 所以界面开着也要弹。
    /// ★ 班主任端不弹：那边侧栏里的消息列表本来就在实时刷新，
    ///   而且记录多半就是他自己刚做的 —— 再弹一次等于打扰自己。
    ///   （"相反同理"的另一半见 OnActivityArrived：班主任端弹的是学生端的操作。）
    /// ★ 只有老师端的操作才走这条：学生自己刚点的那一下不用通知自己
    ///   （每条记录的 `Actor` 由服务端给：head = 老师端、student = 学生端）。
    /// </summary>
    private void OnMessageArrived(object? sender, MessageItem item)
    {
        if (!item.FromTeacher) return;
        if (!IsClassroomEnd) return;

        // 一批消息别连弹一串：3 秒内只弹一条
        if ((DateTime.Now - _lastBalloonAt).TotalSeconds < 3) return;
        _lastBalloonAt = DateTime.Now;

        // ★ 弹的是右下角那扇"仿系统通知"的窗口（Views/ScoreToastWindow）：
        //   左侧紧贴一张动图（Flirting-Dog.gif），**点它才消失** ——
        //   收不收起来由那扇窗自己负责，这里不设任何定时关闭。
        //   （原来这里是托盘气泡 Shell_NotifyIcon(NIF_INFO)：系统气泡会自动收起，
        //     而且左侧只放得下 48×48 的静态图标，做不到"紧贴的动图"。）
        Views.ScoreToastWindow.Show(item);
    }

    // ============================================================
    //  学生端操作提醒（老师端）
    // ------------------------------------------------------------
    //  学生在自己那头动了表格，这里几秒内就会知道：
    //   · 软件开着        → 右上角滑出一张小卡片，几秒后自己收回去；
    //   · 缩到托盘 / 最小化 → 走屏幕右下角那扇通知窗（点一下才消失）。
    //  轮询本身在 Services/ActivityWatch.cs，这里只管"收到之后怎么给人看"。
    // ============================================================

    /// <summary>卡片的收起计时器：来新的就把"该收了"往后推，不叠卡片。</summary>
    private DispatcherQueueTimer? _activityCardTimer;

    private void StartActivityWatch()
    {
        try
        {
            _state.ActivityWatch.Arrived -= OnActivityArrived;
            _state.ActivityWatch.Arrived += OnActivityArrived;
            _state.ActivityWatch.Start();
        }
        catch
        {
            // 起不来只是收不到提醒，不影响表格
        }
    }

    /// <summary>
    /// 学生端刚做了一个操作（这条链路上装的都是**学生端做的**操作）。
    ///
    /// ★★ 分端规则（2026-10 明确）：**班主任端才弹，弹出来的是学生端的操作**
    ///   —— 学生在自己那头动了表格，老师这边几秒内就知道（见 Services/ActivityWatch）。
    /// ★ 教室端不弹：教室端那台机器上，学生刚点的那一下就在自己眼前，
    ///   而且这些操作多半就是**本机**做的 —— 弹出来等于把自己刚做的事又通知自己一遍。
    ///   教室端要的是老师端的通知，见 OnMessageArrived，两边正好相反。
    /// </summary>
    private void OnActivityArrived(object? sender, ActivityEntry entry)
    {
        try
        {
            if (IsClassroomEnd) return;

            if (IsWindowAway())
            {
                // 窗口看不见（缩到托盘 / 最小化到任务栏）→ 走屏幕右下角那条
                // （和"老师刚加减分"用的是同一个窗口）
                ScoreToastWindow.Show(ActivityToast(entry));
                return;
            }

            ShowActivityCard(entry);
        }
        catch
        {
            // 提醒出问题不该影响任何操作
        }
    }

    /// <summary>把一条操作包成右下角通知窗要的形状（标题 = 学生名，正文 = 做了什么）。</summary>
    private static MessageItem ActivityToast(ActivityEntry entry) => new()
    {
        TimeText = entry.At,
        ShortTime = ShortTimeOf(entry.At),
        Student = entry.Student.Length > 0 ? entry.Student : "学生操作",
        Delta = entry.Delta,
        DeltaText = entry.Action(),
        // 正文那行的后缀：写清是哪台机器上做的
        Reason = entry.Actor,
        Actor = "student",
    };

    /// <summary>软件开着时的提醒卡片：右上角滑出来，5 秒后自己收回去。</summary>
    private void ShowActivityCard(ActivityEntry entry)
    {
        ActivityTitle.Text = entry.Student.Length > 0 ? entry.Student : "学生操作";
        ActivityBody.Text = entry.Action();
        ActivityFoot.Text = (entry.Actor.Length > 0 ? entry.Actor + " · " : "") + ShortTimeOf(entry.At);

        ActivityLayer.Visibility = Visibility.Visible;

        // 从右侧滑进来：只动 TranslateTransform.X —— 合成属性，不触发布局
        ActivitySlide.X = 24;

        var slide = new DoubleAnimation
        {
            From = 24,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(200)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        Storyboard.SetTarget(slide, ActivitySlide);
        Storyboard.SetTargetProperty(slide, "X");

        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);
        storyboard.Begin();

        // ★ 5 秒后收回去。学生连点几下时，只是把这张卡的内容换成最新的、
        //   并把"该收了"的时刻往后推 —— 不会叠出一摞卡片。
        _activityCardTimer ??= DispatcherQueue.CreateTimer();
        _activityCardTimer.Stop();
        _activityCardTimer.Interval = TimeSpan.FromSeconds(5);
        _activityCardTimer.IsRepeating = false;
        _activityCardTimer.Tick -= OnActivityCardTick;
        _activityCardTimer.Tick += OnActivityCardTick;
        _activityCardTimer.Start();
    }

    private void OnActivityCardTick(DispatcherQueueTimer sender, object args)
    {
        try { ActivityLayer.Visibility = Visibility.Collapsed; } catch { }
    }

    /// <summary>"2026-10-05 14:03:21" → "14:03"；取不出来就原样返回。</summary>
    private static string ShortTimeOf(string at)
        => at.Length >= 16 ? at.Substring(11, 5) : at;

    /// <summary>
    /// 窗口是不是"看不见"了：缩到托盘，或者最小化到了任务栏。
    ///
    /// ★ 两种都算"看不见"：
    ///   · 缩到托盘 → AppWindow 直接不可见；
    ///   · 点一下最小化（设置里关掉了"最小化到托盘"时，窗口只是缩到任务栏、
    ///     AppWindow 仍然可见）→ 看 Presenter 的状态。
    ///   这两种状态下面界面上的提醒卡片同样看不到，必须走右下角通知，
    ///   否则这条提醒就白丢了。
    /// </summary>
    private bool IsWindowAway()
    {
        try
        {
            if (!AppWindow.IsVisible) return true;

            return AppWindow.Presenter is OverlappedPresenter presenter
                   && presenter.State == OverlappedPresenterState.Minimized;
        }
        catch
        {
            return false;
        }
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        UpdateMessageEmpty();

    /// <summary>消息为空时给一句提示，而不是一片空白。</summary>
    private void UpdateMessageEmpty()
    {
        try
        {
            MessageEmpty.Visibility = _state.Messages.Items.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        catch
        {
        }
    }

    private static NavigationViewItem NavItem(string tag, string text, Symbol symbol)
    {
        var item = new NavigationViewItem
        {
            Tag = tag,
            Content = text,
            Icon = new SymbolIcon(symbol),
        };
        ToolTipService.SetToolTip(item, text);
        return item;
    }

    private void StudentCard_Click(object sender, RoutedEventArgs e) => EnterPanel(PanelMode.Student);

    private void HeadCard_Click(object sender, RoutedEventArgs e) => EnterPanel(PanelMode.Head);

    private void RefreshChooserText()
    {
        var user = _state.Auth.Session;
        var name = user is null
            ? "未登录"
            : (string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName)
              + "（" + user.Username + "）";
        ChooserAccountText.Text = "当前账号：" + name + "　·　两个面板共用同一张表";

        // ★ 给头像那个 PersonPicture 一个名字：**没有头像图时**它就用这个名字的首字
        //   画在圆圈里当兜底。★ 这里传的是**纯净的名字**，不带后面那串"（账号名）"
        //   —— 否则兜底会画出"张（"这种奇怪的首字。
        try
        {
            ChooserAvatar.DisplayName = user is null
                ? "未登录"
                : (string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName);
        }
        catch
        {
            // 设不上就让它自己算，不影响这一屏
        }
    }

    private async void ChooserSignOut_Click(object sender, RoutedEventArgs e)
    {
        ChooserSignOut.IsEnabled = false;

        try
        {
            // ★★ 顺序（2026-10-15 统一修）：先本地退登 → 立刻换界面 → 最后才等网络那一截。
            //   SignOutAsync 的同步部分（清本地凭据 + 通知界面刷新）在第一个 await 之前就跑完了，
            //   所以这一行返回时"已经退登"，任务里只剩"给服务端打招呼"（5 秒硬超时）。
            var signOut = _state.Auth.SignOutAsync();

            // 交给外壳：先开登录窗口，再把这个主窗口收掉
            App.ShowLogin("已退出登录。");

            try { await signOut; } catch { }
        }
        catch
        {
            ChooserSignOut.IsEnabled = true;
        }
    }

    /// <summary>供设置页调用：回到表格（学生面板的侧栏里没有表格入口）。</summary>
    public void ShowSheets() => SelectNavItem("sheets");

    /// <summary>
    /// 供学生端各页调用：回到学生首页（那一屏中间两个圆按钮，见 Views/StudentHubPage）。
    /// ★ 学生端没有左侧栏，表格页 / 个人中心页上的「首页」按钮走的就是这里。
    /// </summary>
    public void ShowStudentHome() => SelectNavItem("home");

    /// <summary>供学生端首页调用：进「设置」（学生端没有侧栏，设置只能从首页进）。</summary>
    /// ★ 2026-12-04：学生端正停在内嵌设置里时（例如从激活页返回），**就地换回设置页** ——
    ///   走 SelectNavItem 会把整个学生端壳（含底栏）换成独立设置页，底栏就消失了。
    public void ShowSettings()
    {
        if (Views.StudentHubPage.Current?.TryShowEmbedded(typeof(SettingsPage)) == true) return;

        SelectNavItem("settings");
    }

    /// <summary>供学生端首页左上角的头像调用：进「个人中心」。</summary>
    public void ShowProfile() => SelectNavItem("profile");

    /// <summary>供表格页调用：进「缘由记录」页（整页界面，不是弹窗）。</summary>
    public void ShowReasonLog() => SelectNavItem("reasons");

    /// <summary>
    /// 供表格页调用：进「消息」**详细页**（整页界面，见 Views/MessageDetailPage）。
    ///
    /// ★ 入口是表格上方汇总条右边那条「学生端动态」长条（见 ClassQuantPage.ActivityBar_Click）——
    ///   长条只显示最新一条，点开才是完整的时间线。
    /// ★ 与学生端那份消息页**同一份数据源**（AppState.Messages），所以两边永远一致。
    /// </summary>
    public void ShowMessages() => SelectNavItem("messages");

    /// <summary>
    /// 供设置页的「激活」卡片调用：进「激活 HSQuant」页（见 Views/ActivationPage）。
    /// ★ 侧栏里**没有**这一条（它不是一类日常功能），所以 SelectNavItem 找不到时会清掉选中态 ——
    ///   行为与「缘由记录 / 每日整理」那两页一致：仍然正常导航过去。
    /// </summary>
    /// ★ 2026-12-04：学生端正停在内嵌设置里时（设置页的「激活」卡片 / 外观锁层的「去激活」），
    ///   **就地换页**，不要整页导航 —— 否则学生端底栏会跟着整个壳一起被换掉。
    public void ShowActivation()
    {
        if (Views.StudentHubPage.Current?.TryShowEmbedded(typeof(ActivationPage)) == true) return;

        SelectNavItem("activate");
    }

    /// <summary>
    /// 供工具条上的「反馈」按钮调用：把**「反馈」层**露出来（盖在当前界面之上）。
    ///
    /// ★★ 2026-10 按用户要求：反馈**既不是整页导航、也不是独立窗口**，
    ///   而是主窗口里的一层浮层（XAML 见 MainWindow.xaml 的 FeedbackLayer）——
    ///   它盖在当前界面之上，关掉就回到原来的地方，窗口位置与大小都不动。
    /// ★ 内容（Views/FeedbackPage）只建一次、一直留着：
    ///   关掉再打开时"已附加的文件 / 填到一半的字"还在（附件本来就是静态的）。
    /// ★ 句柄给的是**主窗口自己的**：FeedbackPage 里「附加文件」那个原生文件选择器
    ///   必须先绑一个窗口句柄，绑主窗口的，选择器才会正常出现在软件之上。
    /// </summary>
    public void ShowFeedback()
    {
        try
        {
            if (_feedbackPage is null)
            {
                _feedbackPage = new FeedbackPage(Shell.MainWindowHandle);
                FeedbackHost.Content = _feedbackPage;
            }

            FeedbackLayer.Visibility = Visibility.Visible;

            // ★★ 每次露出来都放一遍入场动画（2026-10 按用户要求"始终有"）：
            //    用显式 Storyboard 而不是 XAML 里那种隐式过渡 —— 隐式过渡只在
            //    "元素第一次出现"时自己放一遍，第二次打开就没了；这里每次点都跑。
            PlayFeedbackEnter();
        }
        catch (Exception ex)
        {
            // 露不出来最多是"点了没反应"，不能影响软件其它部分
            StartupLog.WriteException("打开反馈层失败（不影响其它功能）", ex);
        }
    }

    /// <summary>
    /// 反馈层露出来时的入场动画：遮罩淡入 + 卡片淡入并轻轻升起。
    ///
    /// ★★ 全部是原生 WinUI 动画（Storyboard + DoubleAnimation + 系统自带的 CubicEase），
    ///   没有第三方动画库、没有逐帧自绘 —— 只是把"隐式过渡"换成"每次显式放一遍"，
    ///   这样**每点一次「反馈」都能看到**（按要求：始终有）。
    /// ★ 动画中途被打断（连点两下）也没有残留：这两段动画自己就跑到底，
    ///   结尾停在 Opacity=1 / Y=0 的目标值上。
    /// ★ 放不出来也只是一次性"硬出现"，绝不能让反馈打不开。
    /// </summary>
    private void PlayFeedbackEnter()
    {
        try
        {
            FeedbackMask.Opacity = 0;
            FeedbackCard.Opacity = 0;
            FeedbackCardSlide.Y = 26;

            var storyboard = new Storyboard();

            storyboard.Children.Add(FadeTo(FeedbackMask, 180));
            storyboard.Children.Add(FadeTo(FeedbackCard, 240));
            storyboard.Children.Add(SlideUp(FeedbackCardSlide, 26, 300));

            storyboard.Begin();
        }
        catch (Exception ex)
        {
            // ★ 关键兜底：动画没放出来时，把两个元素**摆回看得见的样子** ——
            //   否则上面那几行"先设成透明的"会让反馈层露出来却是一片空的。
            try
            {
                FeedbackMask.Opacity = 1;
                FeedbackCard.Opacity = 1;
                FeedbackCardSlide.Y = 0;
            }
            catch
            {
                // 连这个都失败就随它去，下面已经记了日志
            }

            StartupLog.WriteException("反馈层入场动画没放出来（不影响使用）", ex);
        }
    }

    /// <summary>淡入一段：把某个元素的 Opacity 从 0 动到 1。</summary>
    private static DoubleAnimation FadeTo(DependencyObject target, double milliseconds) =>
        Animate(target, "Opacity", 0, 1, milliseconds);

    /// <summary>轻轻升起一段：把某个 TranslateTransform 的 Y 从 <paramref name="from"/> 动到 0。</summary>
    private static DoubleAnimation SlideUp(DependencyObject target, double from, double milliseconds) =>
        Animate(target, "Y", from, 0, milliseconds);

    /// <summary>
    /// 造一段原生 DoubleAnimation（系统缓动 CubicEase / EaseOut）。
    /// ★ 两个调用点只是"目标属性 + 起止值"不同，动画本身是同一套。
    /// </summary>
    private static DoubleAnimation Animate(DependencyObject target, string property,
        double from, double to, double milliseconds)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        return animation;
    }

    /// <summary>
    /// 把「反馈」层收掉。供 FeedbackPage 上的「个人中心」使用 ——
    /// 那一下是"离开反馈去看别的东西"，所以先把这一层收掉，再让主窗口跳过去，
    /// 免得出现"反馈层还盖着、底下的主界面却已经换了页"这种怪状态。
    /// </summary>
    public void CloseFeedback()
    {
        try { FeedbackLayer.Visibility = Visibility.Collapsed; } catch { }
    }

    /// <summary>反馈层右上角那个关闭按钮（自绘的标题条，见 MainWindow.xaml）。</summary>
    private void FeedbackClose_Click(object sender, RoutedEventArgs e) => CloseFeedback();

    // ============================================================
    //  GG 抽取全屏视频（assets\star.mp4）
    // ------------------------------------------------------------
    //  学生端惩罚抽取「GG」模式：铺满主窗口，播完再交给页面展示抽取结果。
    // ============================================================

    /// <summary>
    /// 全屏播放 GG 视频。播完（或文件缺失 / 播放失败）调用 <paramref name="onEnded"/>。
    /// ★ 播放中不可停止：不提供取消入口；仅页面卸载等内部清理可关掉。
    /// </summary>
    public void PlayGgVideo(Action? onEnded)
    {
        try
        {
            StopGgVideo();

            _ggOnEnded = onEnded;

            var path = Path.Combine(AppContext.BaseDirectory, "assets", "star.mp4");
            if (!File.Exists(path))
            {
                StartupLog.Write("GG 视频缺失：" + path);
                var ended = _ggOnEnded;
                _ggOnEnded = null;
                ended?.Invoke();
                return;
            }

            GgVideoLayer.Visibility = Visibility.Visible;

            var player = GgVideoPlayer.MediaPlayer;
            if (player is null)
            {
                player = new MediaPlayer
                {
                    AudioCategory = MediaPlayerAudioCategory.Media,
                    IsLoopingEnabled = false,
                };
                GgVideoPlayer.SetMediaPlayer(player);
            }

            _ggMediaEnded = (_, _) =>
            {
                try
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        var ended = _ggOnEnded;
                        CloseGgVideoInternal();
                        ended?.Invoke();
                    });
                }
                catch { }
            };
            _ggMediaFailed = (_, args) =>
            {
                try
                {
                    StartupLog.Write("GG 视频播放失败：" + args.ErrorMessage);
                    // 播不出来也照样出结果：一旦开始就不能停、不能不给结果
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        var ended = _ggOnEnded;
                        CloseGgVideoInternal();
                        ended?.Invoke();
                    });
                }
                catch { }
            };

            player.MediaEnded += _ggMediaEnded;
            player.MediaFailed += _ggMediaFailed;
            player.Source = MediaSource.CreateFromUri(new Uri(path));
            player.Play();
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("打开 GG 视频失败", ex);
            var ended = _ggOnEnded;
            CloseGgVideoInternal();
            ended?.Invoke();
        }
    }

    /// <summary>内部清理：关掉 GG 视频层（不触发结果回调）。页面卸载时用。</summary>
    public void StopGgVideo() => CloseGgVideoInternal();

    private void CloseGgVideoInternal()
    {
        try
        {
            var player = GgVideoPlayer.MediaPlayer;
            if (player is not null)
            {
                if (_ggMediaEnded is not null) player.MediaEnded -= _ggMediaEnded;
                if (_ggMediaFailed is not null) player.MediaFailed -= _ggMediaFailed;
                try { player.Pause(); } catch { }
                player.Source = null;
            }
        }
        catch { }

        _ggMediaEnded = null;
        _ggMediaFailed = null;
        _ggOnEnded = null;

        try { GgVideoLayer.Visibility = Visibility.Collapsed; } catch { }
    }

    /// <summary>
    /// 供表格页与「今日总结」浮窗调用：进「每日整理」页（左正分、右负分）。
    /// ★ 侧栏在学生面板里没有这一条，SelectNavItem 找不到时会清掉选中态，
    ///   但仍然会把右侧内容导航过去，行为与「缘由记录」一致。
    /// </summary>
    public void ShowDaily() => SelectNavItem("daily");

    // 「退出登录」已挪到个人中心页（Views/ProfilePage.xaml.cs）。
    // 账号相关的操作统一收在那里：改口令、改邮箱、管理登录设备、退出登录、注销账号，
    // 侧栏只负责"进入个人中心"，不再散落会话类按钮。
    //
    // 页面切走时未落盘的改动由 ClassQuantPage.OnUnloaded 负责写回（见那边的说明），
    // 所以退出登录前不需要再补一次 flush。

    /// <summary>托盘 + 定时自动导出是否已经启动（登录成功后才启动，避免重复订阅）。</summary>
    private bool _sessionFeaturesStarted;

    /// <summary>登录之后才该跑起来的东西：系统托盘 + 定时自动导出。</summary>
    private void StartSessionFeatures()
    {
        if (_sessionFeaturesStarted) return;
        _sessionFeaturesStarted = true;

        // 托盘只装一次（失败也不影响主程序）：退出登录时不撤托盘 ——
        // 软件还在跑，用户很可能马上换个账号再登进来
        if (_tray is null) InstallTrayIcon();

        // 定时自动导出：设置页和托盘菜单共用同一个实例
        _state.Exporter.Completed += OnAutoExportCompleted;
        _state.Exporter.Restart();
    }

    /// <summary>
    /// 停掉跟着会话跑的后台任务（退出登录 / 会话失效时调用）。
    ///
    /// ★ 这是单窗口改造带出来的一处必要收尾：
    ///   以前每次退出登录都会把主窗口**关掉**，消息轮询（10 秒一次）与定时自动导出
    ///   随窗口一起结束。现在窗口从始至终开着，不显式停掉的话，它们会继续拿着
    ///   已经作废的令牌去发请求 —— 服务端回 401，AuthApi 据此判定"登录已失效"，
    ///   反过来把界面又踢回登录层。表现就是"刚登录进去、马上又弹回登录界面"，
    ///   怎么都进不去下一个界面。
    /// </summary>
    private void StopSessionFeatures()
    {
        if (!_sessionFeaturesStarted) return;
        _sessionFeaturesStarted = false;

        try { _msgTimer?.Stop(); } catch { }
        try { _state.Exporter.Completed -= OnAutoExportCompleted; } catch { }
        try { _state.Exporter.Stop(); } catch { }
        try { Views.DesktopRail.Close(); } catch { }
    }

    // ============================================================
    //  登录层（账号界面已经不是一个独立窗口，而是本窗口里的一层）
    // ============================================================

    /// <summary>登录成功（转发自登录层）。App 收到后做一次会话校验。</summary>
    public event EventHandler? SignedIn;

    /// <summary>
    /// 切到登录层：冷启动未登录、退出登录、会话被服务端判失效 —— 三处都走这里。
    ///
    /// ★ 关键是**不关窗口**：本窗口就是那个"唯一容器"，
    ///   关掉它等于把容器一起收走。改成换层之后，
    ///   窗口在桌面上的位置不会跳（原来关一个窗、再开一个窗，位置就跳了）。
    /// ★ 窗口**大小**则要按当前该停在哪一屏来算：从表格退回来时必须收回登录那一档
    ///   （见 <see cref="RestoreLoginWindowSize"/>）。
    /// </summary>
    public void ShowLoginLayer(string message = "")
    {
        // ★ 先停掉跟着会话跑的后台任务（消息轮询 / 定时导出），
        //   否则它们会拿着已经作废的令牌继续请求、触发 401，
        //   把刚刚重新登录成功的界面又踢回登录层（见 StopSessionFeatures 的说明）。
        StopSessionFeatures();

        // ★★ 窗口尺寸也要跟着回到"登录那一屏"（2026-10-15 修：用户报
        //    "从表格界面（老师端 / 学生端）退出登录后，登录界面的窗口大小不变"）。
        //    ★ 放在切层之前：先把它缩回登录档位，再让登录那一屏按新尺寸排版。
        RestoreLoginWindowSize();

        // ★ 身份**不清**：用户选过一次就记住（下次登录 / 下次打开直接进那端）。
        //   想换身份走设置页的「切换身份」—— SwitchPanel 会把它清掉。
        // 消息要清空：换账号后不能看到上一个人的消息。
        _state.Messages.Reset();

        // ★ 反馈层也要收掉：浮层开着的时候换到登录层，它会把整屏盖住（连登录界面都看不见）
        //   ★「支持开发」捐赠层同理，一起收掉。
        CloseFeedback();

        ShowExclusiveLayer(LoginLayer);

        // ★★ 登录层每次露面都回到**首屏**（「请选择你的操作」+ 三项）——
        //    否则"退出登录"回来时会停在上一次那一张（比如扫码页）上。
        //    ★ 必须在下面的 ShowNotice **之前**调：它会先清掉旧提示，
        //      顺序反过来会把刚写上去的那句警告抹掉。
        LoginPane.ShowStartMenu();

        if (!string.IsNullOrWhiteSpace(message))
        {
            LoginPane.ShowNotice(InfoBarSeverity.Warning, message);
        }
    }

    /// <summary>
    /// 登录成功：收起登录层，进**身份选择**那一屏。
    ///
    /// ★★ 2026-10 按用户要求：**一律先选身份**（选完才进主界面）。
    ///    原来这里会看"上次选过的面板"（_state.Panel，来自 settings.json）直接跳进去，
    ///    于是那两张大卡片经常不出现 —— 教室里一台机器换个人用，
    ///    就很容易落到上一个人选的界面里。
    /// ★ 清成 null = "这一次还没选身份"（与构造函数里那处同一个道理）：
    ///    别处分端时会按"还没选身份"来算（见 IsClassroomEnd）。
    /// </summary>
    private void OnSignedIn()
    {
        // ★ 登录 / 激活成功由这一条路自己把界面切好 ——
        //   顺手清掉"启动时停在登录层等答复"那个标记，免得 EnterAfterStartupWait
        //   再多切一次（见那里的说明）。
        _startupWaitingForActivation = false;

        // 到这里才真正"登录了"：托盘与定时自动导出现在起（冷启动没登录时它们没启动过）
        StartSessionFeatures();

        _state.Panel = null;
        // ShowPanelChooser 内部会 ShowExclusiveLayer(Chooser) —— 顺带关掉登录层
        ShowPanelChooser();

        SignedIn?.Invoke(this, EventArgs.Empty);
    }

    // ============================================================
    //  图标（任务栏 / 窗口标题栏 / 系统托盘 用同一个文件）
    // ============================================================
    private void ApplyWindowIcon()
    {
        try
        {
            var path = IconPath();
            if (path is not null) AppWindow.SetIcon(path);
        }
        catch
        {
            // 设不上图标无关紧要，不能影响启动
        }
    }

    /// <summary>
    /// 图标文件路径。优先输出目录（随 Content 一起复制过去）。
    /// public static：登录窗口也要用同一张图标（它比主窗口先开）。
    ///
    /// ★ 统一用 Q.ico（exe / 窗口 / 任务栏 / 托盘）。
    /// </summary>
    public static string? IconPath()
    {
        try
        {
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "assets", "Q.ico"),
                Path.Combine(AppContext.BaseDirectory, "Q.ico"),
            };
            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch
        {
        }
        return null;
    }

    // ============================================================
    //  系统托盘
    // ============================================================
    private void InstallTrayIcon()
    {
        // ★ 兼容模式：不装托盘图标（见 Services/BootHealth）。
        //   它是纯 Win32 交互（Shell_NotifyIcon + 子类化窗口过程），
        //   在"怪环境"的机器上是启动崩溃的另一个常见嫌疑 —— 先不碰它。
        //   ★ 代价：关窗不再缩到托盘（会真的退出）—— 这是降级模式该有的取舍。
        if (Services.BootHealth.SafeMode)
        {
            Services.StartupLog.Write("托盘：兼容模式 → 不装托盘图标");
            return;
        }

        try
        {
            if (Shell.MainWindowHandle == IntPtr.Zero)
            {
                try { Shell.MainWindowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this); }
                catch { }
            }

            // ★ 装不上要留一行日志（2026-10 加）：托盘是这个软件"关窗之后还活着"的唯一入口，
            //   它悄无声息地失败一次，用户看到的就是"关掉之后托盘里什么都没有"——
            //   而那种现象在事后完全查不出来。日志里那几行能一眼看出是哪一步没成。
            if (Shell.MainWindowHandle == IntPtr.Zero)
            {
                Services.StartupLog.Write("托盘：拿不到主窗口句柄，装不了（关窗就不会缩到托盘）");
                return;
            }

            var tray = new TrayIcon();
            if (!tray.Install(Shell.MainWindowHandle, IconPath(), BuildTrayTooltip()))
            {
                tray.Dispose();
                Services.StartupLog.Write("托盘：Install 失败（图标文件读不到 / 系统不让登记）");
                return;
            }

            tray.LeftClick += ShowMainWindow;
            tray.DoubleClick += ShowMainWindow;
            tray.MenuRequested += ShowTrayMenu;
            _tray = tray;
            Services.StartupLog.Write("托盘：图标已装上（关窗会缩到托盘，可从图标点开）");
        }
        catch
        {
            _tray = null;
        }
    }

    private string BuildTrayTooltip()
    {
        var export = _state.Settings.AutoExportEnabled ? Services.Loc.T("tray.tooltipExportOn") : Services.Loc.T("tray.tooltipExportOff");
        return Services.Loc.T("tray.tooltipTitle") + "\n" + _state.DeviceName + " · " + export;
    }

    /// <summary>
    /// 托盘图标右键：弹出**悬浮窗**（WinUI 原生窗口 + 系统主题画刷 + 大字号），
    /// 不再用系统那种 Win32 灰底小字菜单。
    /// </summary>
    /// <summary>
    /// 重建当前这一页 —— 界面字号改完要立刻见效。
    ///
    /// ★ 文字样式是按 {StaticResource} 在**页面解析时**取用的：
    ///   改完样式只对"之后新建的页面"生效，所以这里把当前页重新创建一遍，
    ///   当前这屏（连同按钮、说明文字）跟着就变了，不用重启软件。
    /// </summary>
    public void RebuildShell()
    {
        try
        {
            var type = ContentFrame.CurrentSourcePageType;
            if (type is not null) ContentFrame.Navigate(type);
        }
        catch
        {
            // 重建失败不影响其它功能
        }
    }

    /// <summary>
    /// 弹出托盘菜单（右键图标走这里）。
    ///
    /// ★★ 菜单内容**跟着当前停在哪一层走**（2026-10-15 按用户要求）：
    ///    停在登录界面时，"立即导出 / 定时自动导出 / 导出位置 / 检查更新"一个都用不了 ——
    ///    没有班级数据、也没有导出位置，所以那时候**只给"退出软件"这一条**
    ///    （见 TrayMenuWindow 的 compact 模式：连窗口高度都会跟着缩成一条那么高）。
    /// ★ 登录进来之后（OnSignedIn 把登录层收起来），菜单自动恢复完整的六条 ——
    ///   不需要在这里额外记录"上次是什么状态"，每次弹之前现判一次就行。
    /// </summary>
    private void ShowTrayMenu() => TrayMenuWindow.ShowAtCursor(this, compact: OnLoginLayer());

    /// <summary>
    /// 此刻是不是停在登录界面。
    ///
    /// ★ 判据就是登录层的 Visibility —— 与 UpdateWatermarkVisibility / GuardActivation
    ///   用的是同一个（切层只有 ShowLoginLayer 与 OnSignedIn 两处，两处都会改它）。
    /// </summary>
    private bool OnLoginLayer()
    {
        try { return LoginLayer.Visibility == Visibility.Visible; }
        catch { return false; }
    }

    /// <summary>登录界面不显示右上角主菜单快捷按钮；进入主界面后再露出来。</summary>
    private void UpdateLoginChrome()
    {
        try
        {
            ShellMenuButton.Visibility = OnLoginLayer()
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        catch
        {
            // 标题栏按钮显隐失败不影响登录
        }
    }

    // ============================================================
    //  悬浮窗用的六个动作
    //  ★ 统一收在这里公开出去：悬浮窗只负责"点"，具体做什么与软件里其它入口完全一致，
    //    免得同一个功能在两处各写一套、日后改一处忘一处。
    // ============================================================

    /// <summary>悬浮窗：定时自动导出当前是否开着（勾选态）。</summary>
    public bool TrayAutoExportEnabled => _state.Settings.AutoExportEnabled;

    /// <summary>悬浮窗：当前设置的导出位置（空串 = 未设置）。</summary>
    public string TrayExportFolder => _state.Settings.AutoExportFolder;

    /// <summary>
    /// 悬浮窗：问一下**托盘图标自己的屏幕矩形**（物理像素）。
    ///
    /// ★ 菜单要"摆在图标上方"，就得先知道图标在哪 —— 锚点越准，菜单位置越稳
    ///   （见 Views/TrayMenuWindow.ShowAtCursor）。
    /// ★ 问不到（图标没装成 / 系统只按 uID 认它）→ 返回 false，
    ///   菜单退回"按光标位置"定位，绝不因此不弹。
    /// </summary>
    public bool TryGetTrayIconBounds(out Windows.Graphics.RectInt32 bounds)
    {
        bounds = default;
        try { return _tray?.TryGetIconBounds(out bounds) == true; } catch { return false; }
    }

    /// <summary>悬浮窗：显示主界面。</summary>
    public void TrayShowMain() => ShowMainWindow();

    /// <summary>悬浮窗：立刻导出一次。</summary>
    public void TrayExportNow() => _ = ExportFromTrayAsync();

    /// <summary>
    /// 悬浮窗：开关定时自动导出。
    ///
    /// ★★ 2026-10 按用户要求：托盘菜单里点「定时自动导出」**不再直接翻这个开关**，
    ///   而是**紧贴菜单左侧**展开一块设置面板（Views/TrayExportWindow，里面是与
    ///   设置页同一个控件 Views/ExportSettingsPanel，只露"定时"那一段）——
    ///   用户在那一整块界面里改，和软件里的操作完全一样、而且实时同步。
    ///   所以这个入口现在**没有调用方**了，留着是为了别处（比如将来托盘菜单
    ///   想加一条"快速开关"）还能一行接上。
    /// </summary>
    public void TrayToggleAutoExport() => ToggleAutoExportFromTray();

    /// <summary>
    /// 悬浮窗：改导出位置。
    ///
    /// ★★ 2026-10 按用户要求：托盘菜单里点「导出位置」**不再跳进软件设置页**，
    ///   同样是在菜单左侧紧贴展开那块面板，只是露的是"导出位置"那一段
    ///   （ExportPanelSection.Location）。
    ///   所以这个入口现在**没有调用方**了，留着的原因同上。
    /// </summary>
    public void TrayOpenExportLocation() => OpenSettingsFromTray();

    /// <summary>悬浮窗：退出程序（照旧先补一次导出）。</summary>
    public void TrayExit() => _ = ExitAfterExportAsync();

    /// <summary>
    /// 悬浮窗：立刻检查更新。
    /// ★ 走的是与自动检查、设置页那个按钮**同一个** CheckDetailedAsync —— 三处入口一套逻辑。
    ///   结果显示在托盘气泡里（悬浮窗点完就关了，没有能放文字的地方）：
    ///   有新版 → 弹右下角那个更新提示窗；已是最新 → 气泡说一句；失败 → 气泡说失败原因。
    /// </summary>
    public void TrayCheckUpdate() => _ = CheckUpdateFromTrayAsync();

    private void OpenSettingsFromTray()
    {
        ShowMainWindow();
        SelectNavItem("settings");
    }

    /// <summary>
    /// 把主窗口显示出来并激活（托盘菜单、总结浮窗的「查看详情」都会用它）。
    /// public：DailyToastWindow 在另一个类里调用。
    /// </summary>
    public void ShowMainWindow()
    {
        // ★ 已经在退出的收尾里了（见 ExitAfterExportAsync：窗口那一刻就已经收掉）：
        //   这时候被"单实例叫醒"再把它显示出来，用户看到的就是
        //   "点了退出、窗口又闪回来一下" —— 直接不理。
        if (_exiting) return;

        try
        {
            AppWindow.Show();
            Activate();

            if (AppWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Minimized)
            {
                presenter.Restore();
            }
        }
        catch
        {
        }

        SyncDesktopRail();
    }

    private void HideToTray()
    {
        try
        {
            // ★★ 缩起来之前先把图标补登记一次（2026-10 修）：图标可能已经被系统清掉了
            //    （Explorer 重启那一下，见 Services/TrayIcon 的 TaskbarCreatedMessage）。
            //    图标已经在时这一下不会有副作用；不在时它就是"唯一的入口"。
            //    ★ 顺序要紧：**先补图标再藏窗口** —— 反过来的话，中间这一瞬
            //      用户既看不到窗口也看不到图标。
            _tray?.ReAdd();

            AppWindow.Hide();
            _tray?.SetTooltip(BuildTrayTooltip());
        }
        catch
        {
        }

        SyncDesktopRail();
    }

    /// <summary>
    /// 桌面右侧边缘条：仅学生端 + 主窗口后台时出现；前台立刻收起。
    /// </summary>
    private void SyncDesktopRail()
    {
        try
        {
            if (_exiting
                || !_sessionFeaturesStarted
                || Services.BootHealth.SafeMode
                || _state.Panel != PanelMode.Student
                || !IsWindowAway())
            {
                Views.DesktopRail.Close();
                return;
            }

            Views.DesktopRail.Show();
        }
        catch
        {
        }
    }

    private void ToggleAutoExportFromTray()
    {
        var s = _state.Settings;
        s.AutoExportEnabled = !s.AutoExportEnabled;
        s.Save();
        _state.Exporter.Restart();

        var noFolder = s.AutoExportEnabled && s.AutoExportFolder.Length == 0;
        _tray?.ShowBalloon(Services.Loc.T("tray.appTitle"),
            s.AutoExportEnabled
                ? (noFolder ? Services.Loc.T("tray.autoExport.onNoFolder")
                            : Services.Loc.T("tray.autoExport.on"))
                : Services.Loc.T("tray.autoExport.off"),
            warning: noFolder);
    }

    private async Task ExportFromTrayAsync()
    {
        var result = await _state.Exporter.ExportAsync();
        _tray?.ShowBalloon(Services.Loc.T("tray.balloonExport"), result.Message, warning: !result.Ok);
    }

    /// <summary>托盘菜单「检查更新」的实际动作。手点一次，所以三种结果都要有回话。</summary>
    private async Task CheckUpdateFromTrayAsync()
    {
        try
        {
            _tray?.ShowBalloon(Services.Loc.T("tray.balloonUpdate"), Services.Loc.T("settings.update.checking"));

            var result = await Services.UpdateService.CheckDetailedAsync();

            if (result.Info is not null)
            {
                // 有新版：弹右下角那个更新提示窗 —— 与后台自动检查弹的是**同一个**
                Views.UpdateWindow.Prompt(result.Info);
                return;
            }

            // ★ "确实是"最新版 与 "这次没查成" 要分开说，否则用户会以为服务器没问题
            _tray?.ShowBalloon(
                Services.Loc.T("tray.balloonUpdate"),
                result.Failed
                    ? Services.Loc.T("settings.update.failed", result.Error)
                    : Services.Loc.T("settings.update.latest", Services.AppVersion.Text),
                warning: result.Failed);
        }
        catch (Exception ex)
        {
            _tray?.ShowBalloon(Services.Loc.T("tray.balloonUpdate"),
                Services.Loc.T("settings.update.failed", ex.Message), warning: true);
        }
    }

    /// <summary>自动导出完成回调。可能来自后台线程，碰界面必须先切回 UI 线程。</summary>
    private void OnAutoExportCompleted(string message, bool isError)
    {
        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    _tray?.SetTooltip(BuildTrayTooltip());
                    if (isError) _tray?.ShowBalloon(Services.Loc.T("tray.autoExportFailed"), message, warning: true);
                }
                catch
                {
                }
            });
        }
        catch
        {
        }
    }

    // ============================================================
    //  关窗 / 最小化 / 退出
    // ============================================================
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // ★ 与那个自绘的 × 按钮共用同一套判断 —— 三条关窗路径行为一致（见 RequestClose）
        if (RequestClose()) args.Cancel = true;
    }

    /// <summary>
    /// **关窗请求的唯一出口**：自绘的 × 按钮 与 <c>AppWindow.Closing</c>（Alt+F4、
    /// 任务栏右键"关闭窗口"、系统菜单…）都走这里，免得三条路各有一套行为。
    ///
    /// 判断顺序：
    ///   ① 正在退出（<c>_exiting</c>）→ 返回 false：这次关窗**不拦**，让它真正生效；
    ///   ② 勾了「关闭时缩到托盘」→ 先确认托盘图标在（不在就再装一遍；HideToTray
    ///      里还会补登记一次）→ 收起窗口、弹个气泡 → 返回 true（这次关窗拦下）；
    ///   ③ 其余情况 → 先落盘 + 必要时导出一次，然后真正退出 → 也返回 true。
    ///
    /// ★ ③ 返回 true 是有意的：退出要走 <see cref="ExitAfterExportAsync"/> 收尾
    ///   （页面里是 400 毫秒防抖保存，改完最后一个数字立刻点叉就会丢掉那次改动），
    ///   而不是让窗口当下就消失。
    /// </summary>
    private bool RequestClose()
    {
        if (_exiting) return false;

        // 关窗 = 缩到托盘（程序继续跑，定时导出照常）
        if (_state.Settings.CloseToTray)
        {
            // ★★ 先确认图标真的在：**绝不能在"图标不在"的情况下把窗口藏起来** ——
            //    那样用户既看不到窗口、也没有托盘入口，软件就成了一个叫不回来的后台进程。
            //    ★ 没装上就再装一遍（原因会写进启动日志）；HideToTray 里还会再补登记一次
            //      （对付"图标被系统清掉"那一种，见 Services/TrayIcon）。
            if (_tray is null) InstallTrayIcon();

            if (_tray is not null)
            {
                Services.StartupLog.Write("关窗：缩到托盘（图标已确认在）");
                HideToTray();
                _tray.ShowBalloon(Services.Loc.T("tray.appTitle"), Services.Loc.T("tray.hidden"));
                return true;
            }

            Services.StartupLog.Write("关窗：勾了缩到托盘，但图标装不上 → 按正常关闭处理（见上面托盘那几行日志）");
        }
        else
        {
            Services.StartupLog.Write("关窗：没勾「关闭时缩到托盘」 → 正常关闭（退出程序）");
        }

        _ = ExitAfterExportAsync();
        return true;
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        try
        {
            // 勾了「最小化到托盘」且仍可见：说明刚缩到任务栏，改藏进托盘
            if (_state.Settings.MinimizeToTray
                && _tray is not null
                && sender.IsVisible
                && sender.Presenter is OverlappedPresenter presenter
                && presenter.State == OverlappedPresenterState.Minimized)
            {
                HideToTray();
                return;
            }

            SyncDesktopRail();
        }
        catch
        {
        }
    }

    /// <summary>
    /// 退出收尾的**硬预算**：到了这个时刻，无论收尾活干完没有都往下走
    /// （见 <see cref="ExitAfterExportAsync"/>）。
    ///
    /// ★ 5 秒是怎么定出来的：本地落盘是**毫秒级**的（见 <see cref="FinishExitWorkAsync"/> 第一步），
    ///   真正可能慢的只有网络 —— 而这几件网络活每一件都已经有"本机副本"兜底
    ///   （表在本机、偏好在本机、导出文件在本机渲染）。
    ///   所以宁可牺牲一次"从容的收尾"，也不能让用户对着退不掉的窗口等 ——
    ///   两条都慢（网络半死）时最坏就是 5 秒，而不是十几秒甚至 90 秒超时。
    /// </summary>
    private static readonly TimeSpan ExitBudget = TimeSpan.FromSeconds(5);

    private async Task ExitAfterExportAsync()
    {
        if (_exiting) return;
        _exiting = true;

        // ★★ 第一步：**立刻**把窗口收掉、托盘图标摘掉（2026-10-15 修：用户报"托盘退出要等很久"）。
        //    用户按了退出，桌面上的东西就该在下一帧消失 —— 后面的收尾活
        //    （落盘 / 导出）没有理由让他盯着一个"点了没反应"的窗口等。
        //    ★ 进程还要再过一小会儿才真正结束，但那时桌面上已经什么都看不到了。
        HideForExit();

        // ★★ 第二步：收尾活整体套上硬预算 —— 最坏情况（网络半死）也只是等 ExitBudget。
        try
        {
            var work = FinishExitWorkAsync();

            if (await Task.WhenAny(work, Task.Delay(ExitBudget)).ConfigureAwait(true) != work)
            {
                Services.StartupLog.Write("退出：收尾（落盘 / 导出）超过 "
                    + ExitBudget.TotalSeconds + " 秒，不再等它，直接退出");
            }
        }
        catch (Exception ex)
        {
            Services.StartupLog.WriteException("退出：收尾出错（照常退出）", ex);
        }

        // ★ 主界面真退出前拉起更新监测：关掉软件后仍在后台轮询更新。
        try { Services.UpdateAgent.EnsureRunning(); } catch { }

        Shutdown();
    }

    /// <summary>
    /// 退出前的收尾活（2026-10-15 从 <see cref="ExitAfterExportAsync"/> 整段搬出来，
    /// 好让调用方给它套一个硬预算）。逻辑一字未改。
    /// </summary>
    private async Task FinishExitWorkAsync()
    {
        // ① 先把当前页还没落盘的改动写回本机数据文件
        //   ★★ 这一步的**本机落盘是同步发生的**：ClassSheetStore.SaveSheetAsync 是
        //      "先 LocalData.Write，再发请求"。所以哪怕下面的网络那一截被预算掐掉，
        //      用户刚改的数字也已经在本机了，不会丢。
        try
        {
            foreach (var cached in _navPageCache.Values.Distinct())
            {
                if (cached is IReloadable r)
                {
                    try { await r.FlushPendingAsync(); } catch { }
                }
            }

            if (ContentFrame.Content is IReloadable page) await page.FlushPendingAsync();
        }
        catch
        {
        }

        // ② 需要的话，导出的应当是刚刚落盘的那一版
        if (_state.Settings.AutoExportOnExit)
        {
            try { await _state.Exporter.ExportAsync(); } catch { }
        }
    }

    /// <summary>
    /// 退出第一步：让界面**立刻**消失 —— 收窗口 + 摘托盘图标。
    ///
    /// ★ 与 <see cref="HideToTray"/> 的区别：那一个是"藏起来但还在跑"
    ///   （图标留着当入口，还弹个气泡说"软件仍在后台运行"）；
    ///   这里是"真的要走了"，所以图标也必须摘掉 —— 否则会留下一个
    ///   "点了没反应"的死图标（Shell_NotifyIcon 注册的图标不会随进程自动消失，
    ///   见 OnWindowClosedFinal 的说明）。
    /// </summary>
    private void HideForExit()
    {
        try { AppWindow.Hide(); } catch { }

        try { _tray?.Dispose(); } catch { }
        _tray = null;
    }

    private void Shutdown()
    {
        _exiting = true;

        try { _state.Exporter.Completed -= OnAutoExportCompleted; } catch { }
        try { _state.Exporter.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        _tray = null;

        try { Application.Current.Exit(); } catch { }
    }

    /// <summary>
    /// 窗口真的销毁时把托盘图标摘干净。
    /// Shell_NotifyIcon 注册的图标不会随进程退出自动消失，
    /// 不显式删除的话会在托盘里留一个"点了没反应"的死图标，直到鼠标划过。
    /// </summary>
    private void OnWindowClosedFinal(object sender, WindowEventArgs args)
    {
        UnhookSession();

        // ★ 桌面悬浮栏（学生端）：退出时先把它们收掉 ——
        //   收掉的动作里会把"用户最后摆的位置"存下来，
        //   进程直接结束的话那一次拖动就白拖了（见 Views/HubDockWindow）。
        try { Views.HubDock.CloseAll(); } catch { }
        try { Views.DesktopRail.Close(); } catch { }

        try { _tray?.Dispose(); } catch { }
        _tray = null;
    }

    // ============================================================
    //  主题
    // ============================================================
    /// <summary>
    /// 按设置里的主题给整个窗口上色。
    /// ★ public：设置页切换主题后要立刻看到效果，不必重启程序。
    /// </summary>
    public void ApplyTheme()
    {
        RootGrid.RequestedTheme = _state.Settings.Theme switch
        {
            "light" => ElementTheme.Light,
            "dark"  => ElementTheme.Dark,
            _       => ElementTheme.Default,
        };

        // ★ 顺序要紧：**先定主题，再套外观**。
        //   强调色 / 字号 / 侧栏 / 按钮那套覆写是"按主题分支"的 ——
        //   浅色模式要把侧栏与按钮的深色覆写删掉、交还给系统（见 Appearance 的说明）。
        //   ★ 表格不受影响：它用的是自己那套中性画刷与自己的字号。
        var dark = IsDarkNow();

        Appearance.Apply(_state.Settings.AccentPreset, _state.Settings.UiFontScale, dark);

        // ★★ 2026-11-27 修「从深色切到浅色后文字还是白的，鼠标悬停才变深」：
        //    深色分支里 Own 进应用级资源的那几只按钮画刷（ButtonForeground 等），
        //    切浅色时是**删键**交还系统（见 Appearance.Drop）——
        //    可删键不会让已经解析过的控件回头重查：它们手里还攥着深色模式那支白画刷，
        //    只有悬停（VisualState 重新查字典）才拿到系统的新值，于是"浅底白字"。
        //    RefreshResources 把 RequestedTheme 翻一次再翻回来，逼整棵树重新求值一遍；
        //    两次赋值在同一帧内完成，看不到闪烁。
        Appearance.RefreshResources(RootGrid);

        // ★ 标题栏是**窗口级**的，不会跟着 RootGrid 的主题走 ——
        //   应用内切到浅色时，系统标题栏可能还是深色底，配白字就看不见了；
        //   所以每次切主题都重设一次：浅色 → 浅灰底黑字，深色 → 纯黑底白字。
        //   （"跟随系统"那一档要看应用**实际生效**的主题，不能只看设置里的值。）
        WindowChrome.SetTitleBarColors(this, dark);
    }

    // ============================================================
    //  界面语言
    // ============================================================
    /// <summary>
    /// 界面语言变了（设置页里选完）：更新那些**不随页面重建**的文案，
    /// 再把当前这一页重建一遍 —— 页面里的文案都是构造时取词的。
    ///
    /// ★ 为什么要分两步：内容页里的文字走 {x:Bind}，重建页面就会重新取词；
    ///   而窗口标题、左侧栏那几项不在 Frame 里，重建页面管不到它们，
    ///   所以要先直接改一次文字。
    /// </summary>
    public void ApplyLanguage()
    {
        ApplyChromeText();
        RebuildShell();

        // ★★ 登录层也要自己重取一遍文案（2026-10 修）：
        //    它**不在** Frame 里（是 MainWindow.xaml 里的一层，整个运行期只建一次），
        //    所以 RebuildShell 重建不到它；而它那些 {x:Bind} 文案只在加载时算过一次
        //    —— 少了这一句，在登录页右上角换了语言，界面文字一动不动。
        try { LoginPane.ReapplyLanguage(); } catch { }
    }

    /// <summary>
    /// 窗口标题 + 左侧栏几项的文字与悬停提示（按当前语言）。
    /// ★ 这些控件只在窗口构造时建一次、之后不会重建，所以只能直接改文字。
    /// </summary>
    private void ApplyChromeText()
    {
        try
        {
            Title = Services.Loc.T("app.title");

            // ★ 顶部标题条左侧：软件名称 + 版本号。
            //   名称走词条（跟随界面语言），版本取自 csproj 的 <Version>（见 AppVersion）。
            TitleBarVersion.Text = "v" + Services.AppVersion.Text;
            ToolTipService.SetToolTip(ShellMenuButton, Services.Loc.T("shell.menu"));

            NavSheets.Content = Services.Loc.T("nav.sheets");
            ToolTipService.SetToolTip(NavSheets, Services.Loc.T("nav.sheets"));

            NavSettings.Content = Services.Loc.T("nav.settings");
            ToolTipService.SetToolTip(NavSettings, Services.Loc.T("nav.settings"));

            MessagesTitle.Text = Services.Loc.T("nav.messages");
            MessageEmpty.Text = Services.Loc.T("nav.messagesEmpty");

            // ★ 「反馈」层那条标题条同理：它是窗口里的一层、不随页面重建，
            //   所以切语言时也要主动改一次（见 MainWindow.ShowFeedback）。
            FeedbackTitle.Text = Services.Loc.T("feedback.button");
            ToolTipService.SetToolTip(FeedbackCloseButton, Services.Loc.T("common.close"));

            ApplyActivationState();
        }
        catch
        {
            // 文案没取到不影响功能：窗口照样能用
        }

        // 账号那一行的文字（含"未登录"）也按语言刷一次
        RefreshAccountText();
    }

    /// <summary>
    /// 按"有没有激活"决定右下角那条水印露不露 —— 未激活时显示
    /// （2026-10 按用户要求，模仿 Windows 未激活时的那句话）。
    ///
    /// ★ 谁调它：
    ///   · 启动 / 切语言 → 由 ApplyChromeText 顺手带一次（水印文字也是那里按语言填的）；
    ///   · 用户在「激活 HSQuant」页里激活成功 → 那一页直接调它（见 ActivationPage.SubmitActivation），
    ///     水印**立刻**消失，不用重启。
    /// ★ 文字按当前语言取（词条 activate.watermark）；取不到也不会让窗口出问题 ——
    ///   最坏情况是水印留着（未激活本来就该显示它）。
    /// </summary>
    public void ApplyActivationState()
    {
        try
        {
            ActivationWatermark.Text = Services.Loc.T("activate.watermark");

            UpdateWatermarkVisibility();
        }
        catch
        {
            // 水印出错绝不能影响窗口本身：最坏就是"没显示"或"多显示一句字"
        }
    }

    /// <summary>
    /// 水印到底露不露 —— 两件事一起看：
    ///   ① **有没有激活**：看服务器最近一次答复（Services.Activation 里那个内存标记），
    ///      不看本机设置（本机已经不存激活状态了，见 2026-10-15 那轮改动）；
    ///   ② **现在是不是停在登录层**（2026-10-15 按用户要求新增）：
    ///      登录层上**不显示**这条水印 —— 人还没登录，就先在右下角甩一句
    ///      "激活HSQuant 转到设置以激活HSQuant"，既突兀又难看。
    ///      登录成功、进了主界面之后，未激活照样在右下角提示。
    ///
    /// ★ 两处切层的地方（ShowLoginLayer / OnSignedIn）都要喊它一次，
    ///   否则水印会"跟着上一屏的状态"留在屏幕上。
    /// </summary>
    private void UpdateWatermarkVisibility()
    {
        try
        {
            var onLoginLayer = LoginLayer.Visibility == Visibility.Visible;

            ActivationWatermark.Visibility = Services.Activation.IsOn || onLoginLayer
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        catch
        {
            // 水印出错绝不能影响窗口本身
        }
    }

    /// <summary>
    /// 设置页改完**强调色**后调用：重写强调族资源，并让可视树重新取一遍资源。
    ///
    /// ★ 为什么不能只写资源：{ThemeResource} 是在属性解析那一刻定下来的，
    ///   已经解析过的控件**不会**因为字典里换了画刷而回头重查 ——
    ///   表现就是"点了主题色没反应，切到别的页面才变色"。
    ///   所以这里比 Apply 多走一步 RefreshResources（把整棵树重取一遍）。
    ///
    /// ★ 主题（浅色/深色）不需要走这里：ApplyTheme 里改 RootGrid.RequestedTheme
    ///   本身就会触发整棵树重取资源。
    /// </summary>
    public void RefreshAppearance()
    {
        Appearance.Apply(_state.Settings.AccentPreset, _state.Settings.UiFontScale, IsDarkNow());
        Appearance.RefreshResources(RootGrid);
    }

    /// <summary>当前**实际生效**的是不是深色主题（"跟随系统"那一档看系统设置）。</summary>
    private bool IsDarkNow() => RootGrid.RequestedTheme switch
    {
        ElementTheme.Dark => true,
        ElementTheme.Light => false,
        _ => Application.Current.RequestedTheme == ApplicationTheme.Dark,
    };

    // ============================================================
    //  导航
    // ============================================================
    private void Nav_SelectionChanged(NavigationView sender,
                                      NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingNavSelection) return;
        if (args.SelectedItemContainer is not NavigationViewItem item) return;
        Navigate(item.Tag as string ?? "");
    }

    private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
    {
        if (e.Content is not Page page) return;

        if (string.IsNullOrEmpty(_navPendingTag))
        {
            if (_currentTag.Length > 0)
                _navPageCache[_currentTag] = page;
            return;
        }

        var pending = _navPendingTag;
        var revisiting = _navPageCache.TryGetValue(pending, out var prior)
                         && ReferenceEquals(prior, page);
        _navPageCache[pending] = page;
        _currentTag = pending;
        _navPendingTag = "";
        if (page is INavRefreshable refresh)
            refresh.OnNavigatedTo(firstTime: !revisiting);
    }

    private void ContentFrame_NavigationFailed(object sender, NavigationFailedEventArgs e)
    {
        Services.StartupLog.WriteException(
            $"导航失败：{e.SourcePageType?.Name ?? "?"}",
            e.Exception);
        _navPendingTag = "";
        _currentTag = _navPreviousTag;
        try { SyncNavSelectionHighlight(_navPreviousTag); } catch { /* ignore */ }
        e.Handled = true;
    }

    private void SyncNavSelectionHighlight(string tag)
    {
        _syncingNavSelection = true;
        try
        {
            foreach (var entry in Nav.MenuItems.Concat(Nav.FooterMenuItems))
            {
                if (entry is NavigationViewItem item && (item.Tag as string) == tag)
                {
                    Nav.SelectedItem = item;
                    return;
                }
            }

            Nav.SelectedItem = null;
        }
        finally
        {
            _syncingNavSelection = false;
        }
    }

    private static NavigationTransitionInfo CreateNavTransition(bool revisiting)
    {
        return revisiting
            ? new SuppressNavigationTransitionInfo()
            : new EntranceNavigationTransitionInfo();
    }

    private static void PreparePageForShellCache(Page? page)
    {
        if (page is IShellCachedPage cached)
            cached.SuspendForShellCache();
    }

    private void ActivateCachedPage(Page page, string tag)
    {
        if (_currentTag == tag && ReferenceEquals(ContentFrame.Content, page))
            return;

        PreparePageForShellCache(ContentFrame.Content as Page);

        _navPreviousTag = _currentTag;
        _currentTag = tag;
        _navPendingTag = "";
        _navPageCache[tag] = page;

        ContentFrame.Content = page;

        if (page is INavRefreshable refresh)
            refresh.OnNavigatedTo(firstTime: false);
    }

    private void Navigate(string tag)
    {
        tag = string.IsNullOrEmpty(tag) ? "sheets" : tag;

        var pageType = tag switch
        {
            "settings" => typeof(SettingsPage),
            "profile"  => typeof(ProfilePage),
            // 缘由记录：整页界面（不是弹窗），从表格页顶部的「缘由记录」按钮进来
            "reasons"  => typeof(ReasonLogPage),
            // 学生端首页：中间两个圆按钮那一屏（学生端进面板后先落在这里）
            "home"     => typeof(Views.StudentHubPage),
            // 每日整理：今天的总结（左正分右负分）
            "daily"    => typeof(DailyViewPage),
            // 激活 HSQuant：设置页里那张「激活」卡片点进来的（侧栏里没有这一条）
            "activate" => typeof(ActivationPage),
            // ★ 这里原来有一条 "feedback" => typeof(FeedbackPage) —— 2026-10 按用户要求，
            //   反馈改成**独立弹窗**（Views/FeedbackWindow）之后就不再走整页导航了，
            //   所以从这张表里去掉（留着也只会在运行时因 FeedbackPage 需要窗口句柄而崩）。
            // 消息详细页：表格上方那条「学生端动态」长条点进来的（2026-10 新增）
            "messages" => typeof(MessageDetailPage),
            // 惩罚库（老师端，2026-11-27 新增）：卡片式管理，学生端从同一份库里抽
            "punish"   => typeof(PunishLibraryPage),
            // 成绩分析（老师端）：导入成绩单，规则引擎识别 / 分析 / 建议（无 AI）
            "grades"   => typeof(GradeAnalysisPage),
            "seats"    => typeof(SeatMapPage),
            "sheets"   => typeof(ClassQuantPage),
            _          => typeof(ClassQuantPage),
        };

        if (_currentTag == tag && ContentFrame.Content is Page cur && cur.GetType() == pageType)
            return;

        if (_navPageCache.TryGetValue(tag, out var cached) && cached.GetType() == pageType)
        {
            ActivateCachedPage(cached, tag);
            return;
        }

        PreparePageForShellCache(ContentFrame.Content as Page);

        _navPreviousTag = _currentTag;
        _navPendingTag = tag;
        ContentFrame.Navigate(pageType, null, CreateNavTransition(revisiting: false));
    }

    private void SelectNavItem(string tag)
    {
        // 个人中心那一条在 FooterMenuItems 里，两处都要找
        var found = false;
        _syncingNavSelection = true;
        try
        {
            foreach (var entry in Nav.MenuItems.Concat(Nav.FooterMenuItems))
            {
                if (entry is NavigationViewItem item && (item.Tag as string) == tag)
                {
                    Nav.SelectedItem = item;
                    found = true;
                    break;
                }
            }

            // ★ 学生面板的侧栏里没有"班级量化表"这一条：找不到就把选中态清掉，
            //   免得侧栏亮着「设置」而右边其实是表格。
            if (!found) Nav.SelectedItem = null;
        }
        finally
        {
            _syncingNavSelection = false;
        }

        // 已经是选中项时 SelectionChanged 不会触发，这里补一次保证一定导航到目标页
        Navigate(tag);
    }
}
