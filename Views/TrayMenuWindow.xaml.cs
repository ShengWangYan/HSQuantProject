using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.System;

namespace HensieyeQuant.Views
{
    /// <summary>
    /// 悬浮窗（托盘图标）的展开窗口。
    ///
    /// ★ 为什么不用系统那种 Win32 弹出菜单：那是"灰底小字"的系统样式，
    ///   和软件的浅色 / 深色主题对不上，字号也小。这里用 WinUI 自己的窗口 + 原生控件，
    ///   底色、描边、悬停态全部走系统主题画刷 —— 主题色和软件天然一致。
    /// ★ 六枚图标是项目自带的 .ico（assets 下），随程序一起输出，按绝对路径加载。
    ///
    /// ★★ 与"任务栏 / 托盘面板"的关系（这是本窗口最容易做错的地方）：
    ///   1) 窗口带 WS_EX_NOACTIVATE，且弹出后把前台窗口还给原来的那一个 ——
    ///      否则它一抢焦点，系统自己那个托盘面板就会立刻收起。
    ///      ★ 但还前台的**副作用**是：系统会把新的前台窗口排到同一条 z 序带的最上面，
    ///        于是托盘面板反过来盖住菜单（"弹在托盘后面"）。
    ///        所以还完前台必须再显式 SetWindowPos(HWND_TOPMOST) 把自己抬回去
    ///        （见 ShowAtCursor 里那段说明：图标在隐藏图标面板里时必现，在任务栏上时不出现）。
    ///   2) 反过来：托盘面板收起（那个浮出窗消失）时，本窗口也跟着关 ——
    ///      由一个 120ms 的看门狗盯着，另外"点窗口外面"也一并关掉。
    /// </summary>
    public sealed partial class TrayMenuWindow : Window
    {
        private readonly MainWindow _owner;

        /// <summary>
        /// 精简模式：菜单里**只有"退出软件"**（停在登录界面时用，2026-10-15 按用户要求）。
        ///
        /// ★ 为什么该这样：还没登录进来的时候，"立即导出 / 定时自动导出 / 导出位置 /
        ///   检查更新"这几条一个都用不了 —— 没有班级数据、没有导出位置，
        ///   它们列在那儿只会让人点了个寂寞，还平白多出一块菜单遮住屏幕。
        /// ★ 怎么判断当前在不在登录界面：见 MainWindow.ShowTrayMenu。
        /// </summary>
        private readonly bool _compact;

        /// <summary>看门狗：替"失焦即关"干活 —— 本窗口不激活，所以收不到失焦事件。</summary>
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _watch;

        /// <summary>弹出时系统托盘浮出窗是否开着（开着才需要"它关我也关"）。</summary>
        private bool _trayFlyoutWasOpen;

        /// <summary>XAML 里 {x:Bind L('key')} 的入口：取当前语言的文案。</summary>
        public string L(string key) => Services.Loc.T(key);

        private TrayMenuWindow(MainWindow owner, bool compact)
        {
            _owner = owner;
            _compact = compact;
            InitializeComponent();

            // ★ 本窗口是**独立窗口**，不继承主窗口的主题：
            //   不显式套一次，它只跟随**系统**主题 —— 用户选浅色、系统是深色时，
            //   这扇悬浮窗仍然是深色，与"全软件浅色"对不上。
            Services.Appearance.ApplyThemeTo(Content as FrameworkElement, Core.AppState.Current.Settings.Theme);

            // ---- 图标：按绝对路径取 assets 下的 .ico ----
            //   ★ 六条**全部**是项目自带的 .ico、走同一支 Icon()：
            //     "检查更新"那一条原来是原生 SymbolIcon(Sync)，现已换成 assets\update.ico。
            //   ★ 每加一枚，csproj 里必须同时有对应的 Content Include（否则运行时读不到，
            //     那一格就是空的 —— 图片读不出来的表现是"悄没声地少一个图标"，不报错）。
            ShowMainIcon.Source = Icon("screen.ico");
            ExportIcon.Source = Icon("generate.ico");
            AutoIcon.Source = Icon("time.ico");
            LocationIcon.Source = Icon("location.ico");
            UpdateIcon.Source = Icon("update.ico");
            ExitIcon.Source = Icon("out.ico");

            // ★★ 精简模式：**只留"退出软件"**（2026-10-15 按用户要求）。
            //    连那条分隔线一起收 —— 不然顶上会孤零零挂着一条横线，像是出了错。
            if (_compact)
            {
                UIElement[] hidden =
                {
                    ShowMainButton,     // 显示主界面（登录界面时左键点托盘图标就能回来，这条多余）
                    ExportButton,       // 立即导出（还没有班级数据）
                    AutoButton,         // 定时自动导出（同上）
                    LocationButton,     // 导出位置（同上）
                    UpdateButton,       // 检查更新
                    ExitDivider,        // 分隔线
                };

                foreach (var item in hidden)
                {
                    item.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                // ---- 「立即导出」：没有导出位置就没有意义，置灰 ----
                var folder = _owner.TrayExportFolder;
                ExportButton.IsEnabled = folder.Length > 0;
                if (folder.Length == 0)
                {
                    ToolTipService.SetToolTip(ExportButton, Services.Loc.T("tray.exportNoFolderTip"));
                }

                // 紧凑列表里这行不能太长：路径放进提示里，标签本身保持短。
                LocationText.Text = folder.Length == 0
                    ? Services.Loc.T("tray.exportSetLocation")
                    : Services.Loc.T("tray.exportLocation");

                ToolTipService.SetToolTip(LocationButton, folder.Length == 0
                    ? Services.Loc.T("tray.exportNoFolderHint")
                    : folder);

                RefreshAutoCheck();

                // ★ 菜单开着的时候，用户在左边那块面板里把"定时自动导出"一拨，
                //   这一条上的勾要跟着亮/灭 —— 订阅"设置保存了"事件（与面板同一套机制）。
                _hookedSettings = true;
                Core.AppState.Current.Settings.Saved += OnSettingsSaved;
            }

            // ---- Esc 关闭 ----
            if (Content is UIElement root)
            {
                var escape = new KeyboardAccelerator { Key = VirtualKey.Escape };
                escape.Invoked += (_, e) => { e.Handled = true; Close(); };
                root.KeyboardAccelerators.Add(escape);
            }

            // ---- 看门狗 ----
            _watch = DispatcherQueue.CreateTimer();
            _watch.Interval = TimeSpan.FromMilliseconds(120);
            _watch.IsRepeating = true;
            _watch.Tick += (_, _) => Watchdog();
            _watch.Start();

            Closed += (_, _) =>
            {
                try { _watch.Stop(); } catch { }

                // ★ 摘掉"设置保存了"的订阅（Settings 是长期活着的对象，不摘会攥着这扇窗）
                if (_hookedSettings)
                {
                    try { Core.AppState.Current.Settings.Saved -= OnSettingsSaved; } catch { }
                }

                // ★ 左边那块面板跟着一起收：在用户眼里这两块是一件事
                //   （反过来也成立 —— 面板自己关掉后，看门狗那条"浮出面板关了"的规则
                //     会让这扇菜单也收起来，见 Watchdog）。
                TrayExportWindow.CloseCurrent();
            };
        }

        /// <summary>是否已经挂上"设置保存了"事件（精简模式下这几条本来就不显示，不挂）。</summary>
        private bool _hookedSettings;

        /// <summary>
        /// 设置一保存（不管是在软件设置页改的、还是在左边那块面板里改的）就重新画一下勾。
        /// ★ 事件可能从别的线程抛（服务器设置套用、后台同步等），所以必要时回界面线程。
        /// </summary>
        private void OnSettingsSaved(object? sender, EventArgs e)
        {
            try
            {
                if (DispatcherQueue.HasThreadAccess)
                {
                    RefreshAutoCheck();
                    return;
                }

                DispatcherQueue.TryEnqueue(RefreshAutoCheck);
            }
            catch
            {
                // 勾没刷新到最多是显示的是旧状态，不影响能不能点
            }
        }

        /// <summary>
        /// 弹出菜单（托盘图标右键走这里）。
        ///
        /// ★★ 定位规则（用户要求："必须显示在托盘图标**上方**，不能被托盘区域遮住"）：
        ///
        ///   ① **锚点** = 托盘图标自己的屏幕矩形（TrayIcon.TryGetIconBounds，走
        ///      Shell_NotifyIconGetRect）。问不到（图标是按 uID 登记的、系统没给矩形）
        ///      → 退回**光标位置**（用户刚在图标上右键，光标本来就在图标上，差不了几像素）。
        ///   ② **向上偏移**：菜单的**下沿**留在锚点上方 <see cref="GapDesign"/> 像素 ——
        ///      所以整块菜单都落在托盘图标上方，不会钻进任务栏/托盘区域里。
        ///      水平方向：菜单**右边缘**对齐锚点右边缘（和系统自己的托盘菜单一致，往左上展开）。
        ///   ③ **夹进工作区**：WorkArea 是"已扣掉任务栏"的矩形。夹一下之后，
        ///      无论任务栏在下/上/左/右、无论几个显示器、无论图标贴着哪个屏幕角，
        ///      菜单都不会跑出屏外、也不会落进托盘区域里。
        ///   ④ **显示层级**：显示后用 SetWindowPos(HWND_TOPMOST) 抬到置顶带最上面 ——
        ///      光有 IsAlwaysOnTop 还不够，会被托盘浮出面板反过来压住（见下面那段说明）。
        /// </summary>
        public static void ShowAtCursor(MainWindow owner, bool compact = false)
        {
            var window = new TrayMenuWindow(owner, compact);

            // 设计尺寸（逻辑像素 DIP，也就是 XAML 里看到的尺寸）。
            // ★ 每一条约占 32 DIP（WinUI 按钮的默认最小高度）+ 分隔线 + 上下各 4 DIP 留白；
            //   改条目数时这个高度要跟着改，否则窗口比内容矮，最后一条会被裁掉半行。
            const int designWidth = 196;
            const int fullHeight = 208;        // 6 条 + 分隔线
            const int compactHeight = 44;      // ★ 只剩"退出软件"一条

            // ★★ 高度必须跟着条目数走（2026-10-15 按用户要求"大小也合适"）：
            //    精简模式下若仍按 208 开窗，下面会拖着一大块空白 ——
            //    一块空窗比"多几条菜单"更难看，还会平白遮住底下的东西。
            var designHeight = compact ? compactHeight : fullHeight;

            var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);

            // ★ 逻辑像素 → 物理像素：AppWindow.Resize / Move 认的是物理像素，
            //   而上面那两个数是逻辑像素。不换算的话，在高分屏（150% 缩放的一体机等）上
            //   窗口会**比内容小**，最后一条被裁掉半行。
            var scale = 1.0;
            try
            {
                var dpi = GetDpiForWindow(handle);
                if (dpi > 0) scale = dpi / 96.0;
            }
            catch
            {
            }
            if (scale <= 0) scale = 1.0;

            var width = (int)Math.Round(designWidth * scale);
            var height = (int)Math.Round(designHeight * scale);
            var gap = (int)Math.Round(GapDesign * scale);

            try
            {
                // ★ 不在任务栏留条目：从托盘弹出时，不该因此给主进程多出一个任务栏按钮
                window.AppWindow.IsShownInSwitchers = false;

                var presenter = window.AppWindow.Presenter as OverlappedPresenter;
                if (presenter is not null)
                {
                    presenter.SetBorderAndTitleBar(false, false);   // 无边框、无标题栏：就是一块菜单
                    presenter.IsResizable = false;
                    presenter.IsMaximizable = false;
                    presenter.IsMinimizable = false;
                    presenter.IsAlwaysOnTop = true;                 // 托盘旁边的小窗要压在最上面
                }

                window.AppWindow.Resize(new SizeInt32(width, height));

                // ★ 去掉系统画的那圈 1px 描边（浅色主题下就是一条白边）：
                //   悬浮窗整块是平铺的底色，边上不该再有一条亮线。
                WindowChrome.RemoveWindowBorder(window);

                if (window.AnchorBounds() is { } anchor)
                {
                    // 用"锚点中心所在的那块屏"的工作区（多显示器下取图标/光标那块屏）
                    var area = DisplayArea.GetFromPoint(
                        new PointInt32(anchor.X + anchor.Width / 2, anchor.Y + anchor.Height / 2),
                        DisplayAreaFallback.Nearest).WorkArea;

                    // 水平：右边缘对齐锚点右边缘；垂直：**整块压在锚点上方**（留 gap 的空隙）
                    var maxX = Math.Max(area.X, area.X + area.Width - width);
                    var maxY = Math.Max(area.Y, area.Y + area.Height - height);

                    var x = Math.Clamp(anchor.X + anchor.Width - width, area.X, maxX);
                    var y = Math.Clamp(anchor.Y - gap - height, area.Y, maxY);

                    window.AppWindow.Move(new PointInt32(x, y));
                }
            }
            catch
            {
                // 定位 / 样式失败也要能弹出来，功能不受影响
            }

            // ★ 记下"弹出前谁在前台"：系统托盘面板就是靠它自己前台才一直开着的。
            var frontBefore = GetForegroundWindow();

            // ★ 弹出时托盘浮出窗是否开着（开着才需要"它关我也关"）
            window._trayFlyoutWasOpen = TrayFlyoutOpen();

            window.Activate();

            try
            {
                // ★ 关键：本窗口不激活。
                //   否则它一抢焦点，系统那个托盘面板会立刻收起 ——
                //   表现就是"刚弹出来，任务栏那边就关了"。
                var exStyle = GetWindowLongPtr(handle, GWL_EXSTYLE).ToInt64();
                SetWindowLongPtr(handle, GWL_EXSTYLE, new IntPtr(exStyle | WS_EX_NOACTIVATE));

                // 再把前台还给原来的窗口（托盘面板），并"显示但不激活"地显示本窗口
                if (frontBefore != IntPtr.Zero) SetForegroundWindow(frontBefore);
                ShowWindow(handle, SW_SHOWNOACTIVATE);

                // ★★ 显示层级：把本窗口重新抬到**置顶带的最上面**。
                //
                //   为什么非抬不可 —— 就是"有时弹在系统托盘后面"的真正原因：
                //   上面那行刚把**前台**还给了托盘面板，而系统会把"当前前台窗口"
                //   排在同一条 z 序带（置顶窗口是同一带）的最上面 ——
                //   于是面板反过来盖住我们的菜单。
                //   · 什么时候必现：图标在**隐藏图标面板**（那个向上的小箭头里）时 ——
                //     那时 frontBefore 就是那个面板本身，还前台 = 把它抬到我们上面；
                //   · 什么时候没事：图标直接在任务栏上，frontBefore 是别的普通窗口
                //     （普通窗口压不过置顶窗口）—— 所以这个毛病是"有时"才出现。
                //
                //   SetWindowPos(HWND_TOPMOST) 只动 z 序：位置尺寸不变（SWP_NOMOVE/NOSIZE），
                //   也不抢焦点（SWP_NOACTIVATE）—— 抢了的话托盘面板会立刻自己收起。
                SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0,
                    SwpNomove | SwpNosize | SwpNoactivate | SwpShowwindow);
            }
            catch
            {
            }

            // ★ 一进来得有个"已经选中的条目"（键盘操作的起点）。
            //   ★★ 精简模式下"显示主界面"那条是隐藏的，对着一个 Collapsed 的控件
            //      Focus 等于白做 —— 所以要挑当前**真正露着**的那一条。
            try
            {
                var first = compact ? (Control)window.ExitButton : window.ShowMainButton;
                first.Focus(FocusState.Programmatic);
            }
            catch
            {
                // 聚焦失败无所谓：鼠标点就好
            }
        }

        /// <summary>菜单下沿与托盘图标之间留的空隙（逻辑像素，会按屏幕缩放换算）。</summary>
        private const double GapDesign = 6;

        /// <summary>
        /// 定位锚点：优先用**托盘图标自己的矩形**（最准），问不到就退回**光标位置**。
        /// ★ 两者都是物理像素、屏幕坐标系，与 AppWindow.Move 一致。
        /// </summary>
        private Windows.Graphics.RectInt32? AnchorBounds()
        {
            try
            {
                if (_owner.TryGetTrayIconBounds(out var icon) && icon.Width > 0 && icon.Height > 0)
                {
                    return icon;
                }
            }
            catch
            {
                // 问不到图标矩形不是错误：退回光标即可
            }

            try
            {
                return GetCursorPos(out var cursor)
                    ? new Windows.Graphics.RectInt32(cursor.X, cursor.Y, 0, 0)
                    : null;
            }
            catch
            {
                return null;
            }
        }

        // ============================================================
        //  看门狗：本窗口不激活，收不到"失焦"事件，所以自己盯两件事
        // ============================================================

        private void Watchdog()
        {
            // ① 托盘浮出窗关了（用户把它收了，或点到别处）→ 跟着关
            //
            //   ★★ 例外（2026-10 按用户要求"面板与菜单并排"）：左边那块导出设置面板
            //      开着的时候**不要关**。因为面板是普通可激活窗口，它一露脸系统托盘
            //      浮出面板就会收起 —— 这条规则照旧生效的话，菜单会在面板刚展开的
            //      瞬间消失，只剩面板孤零零一块，就不是"紧贴菜单左侧展开"了。
            if (!TrayExportWindow.IsOpen && _trayFlyoutWasOpen && !TrayFlyoutOpen())
            {
                Close();
                return;
            }

            // ② 鼠标在窗口外按下 → 关（不管按到哪个程序上）
            //
            //   ★★ 例外：左边那块面板要算作"窗口内" —— 用户点进面板改设置时
            //      菜单不该关掉（它就在旁边摆着）。
            if (IsKeyDown(VK_LBUTTON) || IsKeyDown(VK_RBUTTON))
            {
                if (!CursorInside() && !TrayExportWindow.CursorInsidePanel()) Close();
            }

            // ③ ★★ 保持在最上面（弹出时抬一次不够，见下）：
            //    系统托盘那个浮出面板（"隐藏的图标"那个小面板）**也是置顶窗口**，
            //    而且它比我们能折腾 —— 鼠标移进去、或它自己刷新一下，
            //    就会再把"当前前台窗口"（它自己）抬到置顶带最上面，于是又盖住我们的菜单。
            //    用户截图里"菜单右下角被面板盖住一块"就是这么来的。
            //    所以这里每次看门狗补抬一下：只动 z 序（SWP_NOMOVE|SWP_NOSIZE）、
            //    不抢焦点（SWP_NOACTIVATE，抢了面板会自己收起）。
            //    120ms 一次、不带重绘，代价可忽略；效果是"菜单始终压在托盘面板之上"。
            try
            {
                var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
                SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0,
                    SwpNomove | SwpNosize | SwpNoactivate);
            }
            catch
            {
                // 抬不动最多是被面板压住一角，不影响菜单能不能用
            }
        }

        private static bool IsKeyDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

        /// <summary>鼠标是否在本窗口范围内。</summary>
        private bool CursorInside()
        {
            try
            {
                var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (!GetWindowRect(handle, out var rect)) return false;
                if (!GetCursorPos(out var cursor)) return false;

                return cursor.X >= rect.Left && cursor.X <= rect.Right
                    && cursor.Y >= rect.Top && cursor.Y <= rect.Bottom;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 系统托盘那个浮出面板是否开着。
        /// ★ 它是"按需创建、关了就销毁"的窗口，所以直接找它的窗口类：
        ///   Win11 是 TopLevelWindowForOverflowXamlIsland，Win10 是 NotifyIconOverflowWindow。
        /// </summary>
        private static bool TrayFlyoutOpen() =>
            FindWindow("TopLevelWindowForOverflowXamlIsland", null) != IntPtr.Zero
            || FindWindow("NotifyIconOverflowWindow", null) != IntPtr.Zero;

        // ============================================================
        //  六个动作：一律转给主窗口，不在这里各写一套逻辑
        // ============================================================

        private void ShowMain_Click(object sender, RoutedEventArgs e)
        {
            Close();
            _owner.TrayShowMain();
        }

        private void Export_Click(object sender, RoutedEventArgs e)
        {
            Close();
            _owner.TrayExportNow();
        }

        /// <summary>
        /// 「定时自动导出」：**紧贴本菜单左侧展开一块面板**，里面是"定时"那部分设置
        /// （2026-10 按用户要求 —— 不再是"点一下只翻个开关"，也不再跳到软件设置页）。
        ///
        /// ★ 面板里装的是与软件设置页**同一个控件**（Views/ExportSettingsPanel），
        ///   只是分区不同（ExportPanelSection.AutoExport），而且是实时同步的。
        /// ★ 点完**菜单不关**：面板与菜单并排摆着，用户点进面板改设置也不会把菜单弄没
        ///   （看门狗那两条规则为此各加了一个例外，见 Watchdog）。
        /// </summary>
        private void Auto_Click(object sender, RoutedEventArgs e)
        {
            RefreshAutoCheck();
            TrayExportWindow.OpenBeside(this, ExportPanelSection.AutoExport);
        }

        /// <summary>
        /// 「导出位置」：同样**紧贴本菜单左侧展开一块面板**，里面是"导出位置"那部分
        /// （文件夹路径 + 打开 + 固定到侧边栏 + 保留份数）。
        /// ★ 2026-10 按用户要求：以前这一条是跳进软件设置页；现在就在托盘旁边就地改，
        ///   与点「定时自动导出」是同一套面板、只是露出的是另一段（ExportPanelSection.Location）。
        /// </summary>
        private void Location_Click(object sender, RoutedEventArgs e)
        {
            TrayExportWindow.OpenBeside(this, ExportPanelSection.Location);
        }

        private void Update_Click(object sender, RoutedEventArgs e)
        {
            // 点完就收起：检查结果用托盘气泡回话（这扇窗已经关了，没有能显示文字的地方）
            Close();
            _owner.TrayCheckUpdate();
        }

        private void Exit_Click(object sender, RoutedEventArgs e)
        {
            Close();
            _owner.TrayExit();
        }

        /// <summary>勾选态跟着"定时自动导出"的开关走。</summary>
        private void RefreshAutoCheck()
        {
            AutoCheck.Visibility = _owner.TrayAutoExportEnabled
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        /// <summary>按绝对路径取 assets 下的 .ico（找不到就返回 null，那一格只是没图标）。</summary>
        private static ImageSource? Icon(string fileName)
        {
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, "assets", fileName);
                return File.Exists(path) ? new BitmapImage(new Uri(path)) : null;
            }
            catch
            {
                return null;
            }
        }

        // ============================================================
        //  Win32
        // ============================================================

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int VK_LBUTTON = 0x01;
        private const int VK_RBUTTON = 0x02;

        /// <summary>SetWindowPos 的"置顶带最上面"句柄（-1）。</summary>
        private static readonly IntPtr HwndTopmost = new(-1);

        private const int SwpNosize = 0x0001;
        private const int SwpNomove = 0x0002;
        private const int SwpNoactivate = 0x0010;
        private const int SwpShowwindow = 0x0040;

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        /// <summary>
        /// 调整窗口的 z 序 / 位置尺寸（这里只用来把菜单抬到置顶带最上面，见 ShowAtCursor）。
        /// </summary>
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter,
            int x, int y, int width, int height, int flags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out RECT rect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string? className, string? windowName);

        /// <summary>这块屏的 DPI（96 = 100%）。菜单尺寸/间距要按它从逻辑像素换算成物理像素。</summary>
        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr window);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }
    }
}
