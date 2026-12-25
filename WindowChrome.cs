using System;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace HensieyeQuant;

/// <summary>
/// 窗口外壳（系统画的那一圈）上的两件小事，全部走系统窗口 API（AppWindow）：
///
///   ① 标题栏配色：把标题栏固定成浅色 / 恢复跟随系统。
///      —— 登录窗口与"选面板"那一屏要求**强制浅色**：内容固定浅色了，
///         标题栏要是还跟着系统变深，一条深色横条压在浅色界面上会很割裂。
///
///   ② 改窗口大小，并保证放大后窗口仍在屏幕工作区内，不会一半跑到屏幕外。
///
/// ★ 这里与"界面里的自绘"无关：改的是窗口本身（尺寸、系统标题栏主题），
///   界面内容依旧全部是 WinUI 原生控件。
/// </summary>
internal static class WindowChrome
{
    /// <summary>
    /// 窗口最多占显示器工作区的多少（0.90 = 九成）。
    ///
    /// ★★ 2026-12-05 修"不同分辨率上窗口大小不合适"：
    ///   以前只把窗口夹到工作区（Math.Min），在 1366×768 这种小屏上
    ///   1360×900 的设计尺寸会被压成 1360×728 —— 宽高都顶满整块屏幕，
    ///   用户感觉就是"窗口化之后还是铺满大半屏"。
    ///   现在统一按这个比例封顶，超了就**等比缩小**，任何分辨率下都留出边距。
    /// ★ 1080p 上 1360×900 仍小于 1920×1040 的九成，所以显示效果与以前完全一致。
    /// </summary>
    private const double MaxWorkAreaCoverage = 0.90;

    /// <summary>
    /// 让标题栏配色与给定主题一致。
    ///
    /// ★ 用 AppWindowTitleBar.PreferredTheme：系统会连**按钮的悬停 / 按下 / 非激活色**
    ///   一起按这个主题给，所以不需要我们写任何颜色值。
    /// ★ 这个 API 只提供浅色 / 深色两档，**没有"跟随系统"这一档** ——
    ///   所以调用方把自己**实际生效**的主题传进来（界面根元素的 ActualTheme：
    ///   用户选"跟随系统"时，它本身就是系统当前的深浅色），效果等同于跟随。
    /// ★ Windows 10 不支持自定义标题栏配色：那里 IsCustomizationSupported() 为 false，
    ///   直接跳过（不报错），标题栏保持系统原样。
    /// </summary>
    public static void SetTitleBarTheme(Window? window, ElementTheme theme)
    {
        try
        {
            var bar = window?.AppWindow?.TitleBar;
            if (bar is null || !AppWindowTitleBar.IsCustomizationSupported()) return;

            bar.PreferredTheme = theme == ElementTheme.Dark
                ? TitleBarTheme.Dark
                : TitleBarTheme.Light;
        }
        catch
        {
            // 标题栏改不了不影响任何功能
        }
    }

    /// <summary>
    /// 把标题栏的底色与文字色**按主题**钉死（主窗口用）。
    ///
    /// ★ 为什么不能只靠 PreferredTheme：它只有浅色 / 深色两档，
    ///   而**应用内的主题切换**（设置里选浅色 / 深色）只作用于界面内容（RootGrid），
    ///   系统标题栏是窗口级的、不会跟着变 —— 于是会出现
    ///   "浅色标题栏配白字"（看不见）或者"深色标题栏配黑字"这种对不上的组合。
    ///   这里直接把底色与文字色写死，两种主题下都清楚：
    ///       深色模式 → 纯黑底 + 白字
    ///       浅色模式 → 浅灰底 + 黑字（原来是深灰底白字，浅色模式下等于一条黑横条）
    ///
    /// ★ 三个窗口按钮（最小化 / 最大化 / 关闭）的四种状态一起配色，
    ///   否则按钮区会是一块"底和字一个色"的方块。
    ///
    /// ★ Windows 10 不支持自定义标题栏配色：那里 IsCustomizationSupported() 为 false，
    ///   直接跳过（保持系统原样，不报错）。
    /// </summary>
    /// <param name="dark">true = 深色模式（纯黑底白字）；false = 浅色模式（浅灰底黑字）。</param>
    public static void SetTitleBarColors(Window? window, bool dark)
    {
        try
        {
            var bar = window?.AppWindow?.TitleBar;
            if (bar is null || !AppWindowTitleBar.IsCustomizationSupported()) return;

            // ★ 这里刻意**不**动 bar.PreferredTheme：
            //   PreferredTheme 与下面这些显式颜色会互相打架（实测：设了它之后，
            //   显式颜色在浅色模式下不生效，标题栏仍是系统那套深色）。
            //   只设颜色即可 —— 下面每一档颜色都是成对给的，两种主题下都清楚。

            var back = dark
                ? Microsoft.UI.Colors.Black
                : Windows.UI.Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3);

            var hover = dark
                ? Windows.UI.Color.FromArgb(0xFF, 0x38, 0x38, 0x38)
                : Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xE5, 0xE5);

            var pressed = dark
                ? Windows.UI.Color.FromArgb(0xFF, 0x48, 0x48, 0x48)
                : Windows.UI.Color.FromArgb(0xFF, 0xD8, 0xD8, 0xD8);

            var fore = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;

            var inactiveFore = dark
                ? Windows.UI.Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0x99, 0x00, 0x00, 0x00);

            // ---- 非激活态（点了别的窗口之后）----
            //   ★ 这一档必须**显式给**。不给的话系统会拿它自己那套默认值来画
            //     "非激活标题栏"，于是出现：
            //        三个按钮左侧那一截 = 系统默认色（浅色模式下是一条深色）
            //        按钮那一块        = 我们给的浅灰
            //    一条栏两种颜色，看着就像画错了 —— 这就是之前那半个深色块的来源。
            //   ★ 现在整条（标题栏底色 + 三个按钮）用**同一个**非激活色，
            //     只是比激活时略沉一点、文字变淡一点：
            //        浅色模式 → #EAEAEA（比 #F3F3F3 略沉）
            //        深色模式 → #1F1F1F（比纯黑略亮）
            //     这正是 Windows 自己的"失焦"表现，整条一致、不再是半深半浅。
            //   ★ 想改成"失焦时整条明显变深/变彩色"，只改下面这两个常量即可。
            var inactiveBack = dark ? InactiveDark : InactiveLight;

            bar.BackgroundColor = back;
            bar.ForegroundColor = fore;

            bar.ButtonBackgroundColor = back;
            bar.ButtonForegroundColor = fore;
            bar.ButtonHoverBackgroundColor = hover;
            bar.ButtonHoverForegroundColor = fore;
            bar.ButtonPressedBackgroundColor = pressed;
            bar.ButtonPressedForegroundColor = fore;

            // 整条统一：标题栏那一截（按钮左侧）与三个按钮用同一个非激活色
            bar.InactiveBackgroundColor = inactiveBack;
            bar.InactiveForegroundColor = inactiveFore;
            bar.ButtonInactiveBackgroundColor = inactiveBack;
            bar.ButtonInactiveForegroundColor = inactiveFore;
        }
        catch
        {
            // 标题栏改不了不影响任何功能
        }
    }

    /// <summary>
    /// 去掉窗口那圈**由系统画的 1px 描边**。
    ///
    /// ★ 为什么需要它：Win11 会给每个窗口自己画一圈 1px 边框 ——
    ///   浅色主题下看着就是一条白边，深色主题下是一条灰白边。
    ///   无边框窗口（托盘悬浮窗、右下角通知）外面多出这一圈就很难看：
    ///   明明是一块平铺的底色，边上却有一条亮线。
    ///
    /// ★ 只关掉"边框颜色"这一个属性：圆角、投影、拖动、缩放都不受影响。
    /// ★ Win10 及更早版本没有这个属性：DwmSetWindowAttribute 会返回非零错误，
    ///   这里直接忽略 —— 不报错，窗口照常显示（只是仍然带着系统那圈边）。
    /// </summary>
    public static void RemoveWindowBorder(Window? window)
    {
        try
        {
            if (window is null) return;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;

            var none = unchecked((int)0xFFFFFFFE);   // DWMWA_COLOR_NONE：不画边框
            DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref none, sizeof(int));
        }
        catch
        {
            // 去不掉也只是留一条边，不影响功能
        }
    }

    /// <summary>
    /// 把"设计尺寸（有效像素）"换算成"窗口实际该用的物理像素"，并保证在**任何分辨率**下
    /// 都不超过工作区的 <see cref="MaxWorkAreaCoverage"/>；超了就按原比例等比缩小。
    ///
    /// ★★ 为什么必须**等比**而不是分别夹宽高：
    ///   分别夹（旧的 Math.Min）会在 1366×768 上得到 1360×728 这种"宽顶满、高顶满"的形状，
    ///   窗口铺满整屏；等比缩小则得到约 990×655，四周自然留出边距。
    /// ★ 1080p 及以上屏幕：设计尺寸本来就小于九成工作区 → ratio = 1.0，尺寸与以前一致。
    /// </summary>
    private static (int Width, int Height) FitDesignToWorkArea(
        int designWidth, int designHeight, double scale, RectInt32 work)
    {
        // 按系统缩放把有效像素换成物理像素（300% 缩放的屏上窗口才不会只有巴掌大）
        var designW = Math.Max(1.0, Math.Round(designWidth * scale));
        var designH = Math.Max(1.0, Math.Round(designHeight * scale));

        // 这块屏最多允许窗口占多大（扣掉任务栏后的工作区）
        var maxW = Math.Max(1.0, work.Width * MaxWorkAreaCoverage);
        var maxH = Math.Max(1.0, work.Height * MaxWorkAreaCoverage);

        // 只缩小、不放大：设计尺寸放得下就保持 1.0，放不下就按最紧的那一维等比缩
        var ratio = Math.Min(1.0, Math.Min(maxW / designW, maxH / designH));
        ratio = Math.Max(ratio, 0.1);      // 极端小屏也不至于算出 0

        var width = (int)Math.Round(designW * ratio);
        var height = (int)Math.Round(designH * ratio);

        // 浮点误差兜底：绝不超出工作区（1366×768 上不能把下沿顶到任务栏下面）
        width = Math.Min(width, work.Width);
        height = Math.Min(height, work.Height);

        return (Math.Max(1, width), Math.Max(1, height));
    }

    /// <summary>
    /// 按"**有效像素**（DIP）"给窗口定尺寸，并保证不超过当前显示器的工作区。
    ///
    /// ★★ 为什么不能直接 AppWindow.Resize(1360, 900)：
    ///   那对参数是**物理像素**。教室里的一体机（海康等品牌的大屏）几乎都是
    ///   4K 面板 + 200%~300% 缩放 —— 在 300% 缩放的屏上按 1360×900 物理像素开窗，
    ///   窗口只有巴掌大（约 453×300 有效像素），登录界面会被挤得七零八落，
    ///   用户的感觉就是"软件打不开 / 界面是坏的"。
    ///   这里先问系统当前缩放比，把设计尺寸换算成物理像素再开。
    ///
    /// ★ 同时夹到显示器工作区内（已扣掉任务栏）：1366×768 的老教室里，
    ///   写死 900 高会让窗口下沿跑到任务栏下面、够都够不着。
    ///
    /// 返回一行描述（工作区 / 缩放比 / 最终尺寸），写进启动日志 ——
    /// 远程排查"一体机上界面看着不对"时，这一行就是关键信息。
    /// </summary>
    public static string ResizeToDesignSize(Window? window, int designWidth, int designHeight)
    {
        try
        {
            if (window is null) return "窗口为空，未调整尺寸";

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            var scale = DpiScale(hwnd);                 // 1.0 = 100%

            var work = DisplayArea
                .GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary)
                .WorkArea;

            // ★ 先按系统缩放换算，再保证不超过工作区的九成（超了等比缩小，见 FitDesignToWorkArea）
            var (width, height) = FitDesignToWorkArea(designWidth, designHeight, scale, work);

            window.AppWindow.Resize(new SizeInt32(width, height));

            return string.Format(
                "工作区 {0}×{1} 物理像素，缩放 {2:0.##}x，设计尺寸 {3}×{4} 有效像素，实际窗口 {5}×{6} 物理像素（最多占工作区 {7:0}%）",
                work.Width, work.Height, scale, designWidth, designHeight, width, height,
                MaxWorkAreaCoverage * 100);
        }
        catch (Exception ex)
        {
            // 拿不到显示器信息（极少见）就退回固定尺寸，绝不能影响启动
            try { window?.AppWindow.Resize(new SizeInt32(designWidth, designHeight)); } catch { }
            return "调整窗口尺寸失败（已退回默认尺寸）：" + ex.GetType().Name;
        }
    }

    /// <summary>
    /// 把窗口放大到 designWidth×designHeight（**有效像素**）；**只放大、不缩小**。
    ///
    /// ★★ 2026-10 按用户要求：登录那一屏的窗口是 1000×700（够用、也秀气），
    ///   可进到"表格"这种一屏信息很多的界面就显得太小 —— 所以**进面板时**把它放大到
    ///   1360×900（改造前一直用的那一档）。
    /// ★ 与 <see cref="ResizeToDesignSize"/> 的唯一区别：比目标大就**什么都不做**
    ///   —— 用户自己拉大的窗口绝不能被我们改小（这是这个软件一贯的原则：
    ///   老师摆好的尺寸不反复动）。
    /// ★ 换算方式、越界保护都与开窗那一处**同一个 API**：
    ///   按屏幕缩放把有效像素换算成物理像素，并且不超过工作区
    ///   （1366×768 的老机器不会把下沿顶到任务栏下面）。
    /// ★ 某一维已经够大、另一维还小的时候，只补小的那一维。
    ///
    /// 返回 true = 这次**确实放大了**（调用方多半要重新居中，见 MainWindow.CenterOnWorkArea）。
    /// </summary>
    public static bool GrowToDesignSize(Window? window, int designWidth, int designHeight)
    {
        try
        {
            if (window is null) return false;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            var scale = DpiScale(hwnd);                 // 1.0 = 100%

            var work = DisplayArea
                .GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary)
                .WorkArea;

            // ★ 与开窗那一处同一套算法：按九成工作区封顶、超了等比缩小
            var (width, height) = FitDesignToWorkArea(designWidth, designHeight, scale, work);

            var size = window.AppWindow.Size;

            // ★ 已经不小于目标 → 一动都不动（"只放大、不缩小"就在这一行）
            if (size.Width >= width && size.Height >= height) return false;

            var grown = new SizeInt32(Math.Max(size.Width, width), Math.Max(size.Height, height));
            window.AppWindow.Resize(grown);

            Services.StartupLog.Write(string.Format(
                "进面板：窗口 {0}×{1} → {2}×{3} 物理像素（设计尺寸 {4}×{5} 有效像素）",
                size.Width, size.Height, grown.Width, grown.Height, designWidth, designHeight));

            return true;
        }
        catch (Exception ex)
        {
            // 放不大只是"看着小一点"，绝不能因为这一下不让人进面板
            Services.StartupLog.WriteException("把窗口放大到工作尺寸失败（不影响使用）", ex);
            return false;
        }
    }

    /// <summary>
    /// 窗口所在显示器的缩放比（1.0 = 100%）。取不到按 1.0 算。
    /// ★ GetDpiForWindow 的声明在下面（右下角卡片窗口那段也用它），这里只包一层兜底。
    /// </summary>
    private static double DpiScale(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return 1.0;

            var dpi = GetDpiForWindow(hwnd);            // Win10 1607+ 的系统 API
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    /// <summary>
    /// 非激活（点了别的窗口）时，标题栏整条的底色 —— 浅色模式。
    /// ★ 要"失焦时更明显地变深/变浅"，只改这两个常量就行（两处一起改才整齐）。
    /// </summary>
    private static readonly Windows.UI.Color InactiveLight =
        Windows.UI.Color.FromArgb(0xFF, 0xEA, 0xEA, 0xEA);

    /// <summary>非激活时标题栏整条的底色 —— 深色模式。</summary>
    private static readonly Windows.UI.Color InactiveDark =
        Windows.UI.Color.FromArgb(0xFF, 0x1F, 0x1F, 0x1F);

    /// <summary>
    /// 让窗口**不切圆角**（四角是直角）。专给"右下角通知"那种平铺底色的无边框窗口用。
    ///
    /// ★ 为什么必须显式关掉：
    ///   Win11 默认会给每个窗口的四角切一刀（半径 8）。切掉的这四块不属于窗口，
    ///   露出的是**窗口后面的东西**（桌面 / 底下那个窗口），而卡片底色本身是浅灰 ——
    ///   于是在浅色桌面上就是四个显眼的**白角**，看着像没画满。
    ///   WinUI 里做不到"窗口按圆角透明"（要用分层窗口那套），
    ///   所以这一类"整块平铺底色"的窗口要的是**直角**：矩形四角都涂上底色就没有空白了。
    ///
    /// ★ 与界面里的 CornerRadius 是一对：那边也要一起去掉（见 ScoreToastWindow.xaml），
    ///   只改一边的话，四角要么是白的（XAML 切）、要么是缺的（系统切）。
    ///
    /// ★ Win10 及更早版本没有这个属性：DwmSetWindowAttribute 返回非零错误，这里直接忽略。
    /// </summary>
    public static void SquareCorners(Window? window)
    {
        try
        {
            if (window is null) return;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;

            var doNotRound = DwmcpDoNotRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref doNotRound, sizeof(int));
        }
        catch
        {
            // 关不掉最多还是那四个圆角，不影响功能
        }
    }

    /// <summary>DWMWA_BORDER_COLOR：窗口边框颜色（Win11 起有效）</summary>
    private const int DwmwaBorderColor = 34;

    /// <summary>DWMWA_WINDOW_CORNER_PREFERENCE：窗口圆角偏好（Win11 起有效）</summary>
    private const int DwmwaWindowCornerPreference = 33;

    /// <summary>DWMWCP_DONOTROUND：四角不切（直角）</summary>
    private const int DwmcpDoNotRound = 1;

    /// <summary>DWMWCP_ROUND：系统圆角（Win11，对照 Gemini 桌面窗口）</summary>
    private const int DwmcpRound = 2;

    /// <summary>
    /// Win10/11：圆角外框 + Composition 裁剪客户区（Win10 无 DWM 圆角）。
    /// </summary>
    public static void AttachRoundedClientFrame(
        Microsoft.UI.Xaml.Controls.Border frame,
        Microsoft.UI.Xaml.FrameworkElement contentRoot,
        double cornerRadiusDip)
    {
        if (frame is null || contentRoot is null) return;

        frame.CornerRadius = new Microsoft.UI.Xaml.CornerRadius(cornerRadiusDip);

        Microsoft.UI.Composition.CompositionRoundedRectangleGeometry? round = null;

        void UpdateClip()
        {
            try
            {
                var w = (float)frame.ActualWidth;
                var h = (float)frame.ActualHeight;
                if (w < 1 || h < 1) return;

                var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(contentRoot);
                var compositor = visual.Compositor;
                var r = (float)cornerRadiusDip;

                round ??= compositor.CreateRoundedRectangleGeometry();
                round.CornerRadius = new System.Numerics.Vector2(r, r);
                round.Size = new System.Numerics.Vector2(w, h);

                visual.Clip ??= compositor.CreateGeometricClip(round);
            }
            catch
            {
                // 裁切失败不影响使用
            }
        }

        frame.SizeChanged += (_, _) => UpdateClip();
        frame.Loaded += (_, _) => UpdateClip();
        if (frame.IsLoaded) UpdateClip();
    }

    /// <summary>主窗口使用圆角边框（Win11 DWM）。</summary>
    public static void RoundCorners(Window? window)
    {
        try
        {
            if (window is null) return;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;

            var round = DwmcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
        }
        catch
        {
            // 不支持时保持系统默认
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// 开关窗口的系统材质（毛玻璃）：
    ///   on  = Mica（Win11 支持）/ 不支持就退到 Acrylic，两者都是**系统材质**
    ///   off = 关掉（回到普通实底窗口）
    /// ★ 界面那层强调色渐变是半透明的，所以材质能透出来 —— 这两者配合才是"彩色玻璃"。
    /// ★ 全是系统 API/系统控件，没有任何自绘。
    /// </summary>
    public static void ApplyGlass(Window? window, bool on)
    {
        try
        {
            if (window is null) return;

            window.SystemBackdrop = on
                ? (MicaController.IsSupported() ? new MicaBackdrop() : new DesktopAcrylicBackdrop())
                : null;
        }
        catch
        {
            // 材质开不出来不影响使用
        }
    }

    /// <summary>
    /// 把窗口做成"贴在屏幕右下角的小卡片"：无边框无标题栏、不进任务栏、置顶、
    /// 去掉系统画的那圈 1px 描边，并按屏幕 DPI 换算成物理像素摆位。
    /// ★ 尺寸参数都用**逻辑像素**（XAML 单位）：高分屏上不换算的话卡片会缩成一小块。
    /// ★ WorkArea 本身已排除任务栏，所以贴的是"任务栏之上"的右下角。
    /// </summary>
    public static void MakeBottomRightCard(Window? window, int widthDip, int heightDip, int marginDip = 16)
    {
        try
        {
            if (window is null) return;

            PrepareCardChrome(window);

            var (width, height, gap, _) = MeasureCard(window, widthDip, heightDip, marginDip);
            window.AppWindow.Resize(new SizeInt32(width, height));

            var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest);
            if (area is not null)
            {
                var wa = area.WorkArea;
                window.AppWindow.Move(new PointInt32(
                    wa.X + wa.Width - width - gap,
                    wa.Y + wa.Height - height - gap));
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 更新提示：主界面打开时，把卡片贴在主窗口客户区中下部（像软件内弹层）。
    /// 拿不到主窗口时退回右下角。
    /// </summary>
    public static void MakeCenteredNearMain(Window? window, int widthDip, int heightDip, int marginDip = 24)
    {
        try
        {
            if (window is null) return;

            PrepareCardChrome(window);

            var (width, height, gap, _) = MeasureCard(window, widthDip, heightDip, marginDip);
            window.AppWindow.Resize(new SizeInt32(width, height));

            var main = App.Main;
            if (main is not null)
            {
                try
                {
                    var bounds = main.AppWindow.Position;
                    var size = main.AppWindow.Size;
                    var x = bounds.X + Math.Max(gap, (size.Width - width) / 2);
                    var y = bounds.Y + Math.Max(gap, size.Height - height - gap * 2);
                    window.AppWindow.Move(new PointInt32(x, y));
                    return;
                }
                catch
                {
                }
            }

            MakeBottomRightCard(window, widthDip, heightDip, marginDip);
        }
        catch
        {
        }
    }

    private static void PrepareCardChrome(Window window)
    {
        window.AppWindow.IsShownInSwitchers = false;

        if (window.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }

        RemoveWindowBorder(window);
    }

    private static (int Width, int Height, int Gap, double Scale) MeasureCard(
        Window window, int widthDip, int heightDip, int marginDip)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var scale = hwnd == IntPtr.Zero ? 1.0 : GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0) scale = 1.0;

        var width = (int)Math.Round(widthDip * scale);
        var height = (int)Math.Round(heightDip * scale);
        var gap = (int)Math.Round(marginDip * scale);
        return (width, height, gap, scale);
    }

    /// <summary>
    /// 把窗口做成"贴在屏幕边上的窄栏"：无边框无标题栏、不进任务栏、置顶，
    /// 并按屏幕 DPI 换算成物理像素摆位。
    ///
    /// ★ 与 <see cref="MakeBottomRightCard"/> 是一套（同样是系统的
    ///   OverlappedPresenter + 去掉系统描边），区别只是贴的边不同：
    ///   那个贴右下角、这个贴屏幕正中（默认顶部，也可以贴任务栏上沿）。
    /// ★ <paramref name="anchorBottom"/> = true 时**贴任务栏上沿**：
    ///   WorkArea 已经排除任务栏，"工作区下沿 - 窗口高 - 边距"就正好是任务栏上方；
    ///   并且**窗口变大时向上长**（底边不动）—— 这就是"展开窗口向上方展开"。
    /// ★ <paramref name="centerOffsetDip"/> 是相对"屏幕正中"的横向偏移：
    ///   学生端可以同时开两条栏（消息 / 班级数据），各给一个偏移就能并排摆在正中。
    /// ★ <paramref name="anchorSide"/> 决定"**哪条边固定不动**"（见 <see cref="BarAnchorSide"/>）：
    ///   并排的两条栏各把自己的**外侧边**钉住，展开时只朝远离对方的方向长 ——
    ///   这样任何一条展开都不会推动另一条，两条栏上的按钮自始至终停在同一个位置。
    /// ★ 尺寸与偏移都用**逻辑像素**（XAML 单位）；WorkArea 已排除任务栏。
    /// ★ 位置是**算出来的、固定的**：调用方不能指定坐标 —— 悬浮栏不能拖动、
    ///   也不记忆位置（见 Views/HubDockWindow 的说明），所以这里不留任何"自定义位置"的口子。
    /// </summary>
    public static void MakeBarCard(Window? window, int widthDip, int heightDip,
                                   int centerOffsetDip = 0, int marginDip = 6,
                                   bool anchorBottom = false,
                                   BarAnchorSide anchorSide = BarAnchorSide.Center)
    {
        try
        {
            if (window is null) return;

            window.AppWindow.IsShownInSwitchers = false;

            if (window.AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;

                // ★★ **不再置顶**（2026-10 按用户要求）：悬浮栏与它的面板现在是普通窗口，
                //    任何程序窗口都能从上面盖住它们 —— 这是"不遮挡别的软件"的**根上的保证**：
                //    不必指望我们算得准，别的窗口一出来就在我们上面。
                //    ★ 配套的"只在桌面空闲时露出来"见 Views/HubDockWindow 的「桌面守候」。
                //    ★ 原来这里是 true：那会儿栏是"永远浮在所有人上面"的，
                //      别的软件一开就被压住一角（用户明确不要这个）。
                presenter.IsAlwaysOnTop = false;
            }

            RemoveWindowBorder(window);

            // 尺寸与位置交给 PlaceBarCard —— 那一份也是逐帧动画（HubDockWindow）用的，
            // 两条路径同一个算法，不会出现"动画结束后位置跟静态摆放不一样"。
            PlaceBarCard(window, widthDip, heightDip, centerOffsetDip, marginDip,
                         anchorBottom, anchorSide);
        }
        catch
        {
            // 摆不到位最多是"位置不好看"，不能影响功能
        }
    }

    /// <summary>
    /// **只摆位**：按屏幕 DPI 换算，Resize 到指定尺寸并挪到该在的位置。
    ///
    /// ★ 为什么单独拆出来：悬浮栏的展开 / 收起要做成动画
    ///   （见 Views/HubDockWindow.AnimateWindow）—— 那需要**每帧**改一次窗口尺寸与位置。
    ///   而 <see cref="MakeBarCard"/> 里那些"设样式"的活儿（无边框、置顶、不进任务栏、
    ///   去系统描边）设一次就够了，每帧重设一遍既浪费、也容易闪。
    ///
    /// ★ 参数含义与 <see cref="MakeBarCard"/> 完全一致（同一个锚点算法）。
    /// </summary>
    public static void PlaceBarCard(Window? window, int widthDip, int heightDip,
                                    int centerOffsetDip = 0, int marginDip = 6,
                                    bool anchorBottom = false,
                                    BarAnchorSide anchorSide = BarAnchorSide.Center)
    {
        try
        {
            if (window is null) return;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            var scale = hwnd == IntPtr.Zero ? 1.0 : GetDpiForWindow(hwnd) / 96.0;
            if (scale <= 0) scale = 1.0;

            var width = (int)Math.Round(widthDip * scale);
            var height = (int)Math.Round(heightDip * scale);
            var offset = (int)Math.Round(centerOffsetDip * scale);
            var gap = (int)Math.Round(marginDip * scale);

            window.AppWindow.Resize(new SizeInt32(width, height));

            var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest);
            if (area is null) return;

            var wa = area.WorkArea;

            // ★ 锚点 = 屏幕正中 + 偏移。三种锚法共用这一个点，区别只是
            //   "窗口的哪条边落在这个点上"：
            //     · Center → 窗口中心（只开一条栏时：展开时左右对称地长，按钮不动）
            //     · Left   → 窗口左边缘（并排时右边那条：只向右长）
            //     · Right  → 窗口右边缘（并排时左边那条：只向左长）
            var anchor = wa.X + wa.Width / 2 + offset;

            var x = anchorSide switch
            {
                BarAnchorSide.Left => anchor,
                BarAnchorSide.Right => anchor - width,
                _ => anchor - width / 2,
            };

            // ★ 贴底（悬浮栏）：紧贴工作区下沿 —— WorkArea 已排除任务栏，
            //   所以"工作区下沿 - 窗口高 - 边距"就是"任务栏上方"。
            //   ★ 窗口变高（展开）时 y 自动往上走、底边不动：这就是"向上展开"。
            var y = anchorBottom ? wa.Y + wa.Height - height - gap : wa.Y + gap;

            // 夹回工作区：窗口很宽或屏幕很小时，别让栏跑到屏幕外面去
            x = Math.Max(wa.X, Math.Min(x, wa.X + Math.Max(0, wa.Width - width)));
            y = Math.Max(wa.Y, Math.Min(y, wa.Y + Math.Max(0, wa.Height - height)));

            window.AppWindow.Move(new PointInt32(x, y));
        }
        catch
        {
            // 摆不到位最多是"位置不好看"，不能影响功能
        }
    }

    /// <summary>
    /// 当前窗口所在那块屏的**工作区**（逻辑像素、屏幕坐标，已排除任务栏）。
    ///
    /// ★ 用途：悬浮栏要算三件事 ——
    ///   ① 展开最多能多大（不超过屏幕）；
    ///   ② 自己的"槽位"锚点在哪（两条并排时各贴屏幕中线的哪一侧）；
    ///   ③ 朝哪边展开还剩多少空间（见 Views/HubDockWindow）。
    /// ★ 逻辑像素是为了调用方能直接跟 XAML 里的尺寸相加减；
    ///   物理像素的换算与 <see cref="MakeBarCard"/> 同一支写法（GetDpiForWindow）。
    /// ★ 拿不到（窗口还没建好 / 没有显示器信息）→ 返回全 0，
    ///   调用方按"没有上限"处理：宁可窗口大一点，也不要算出个 0 把内容压没。
    /// </summary>
    public static Windows.Foundation.Rect WorkAreaRectDip(Window? window)
    {
        try
        {
            if (window is null) return default;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            var scale = hwnd == IntPtr.Zero ? 1.0 : GetDpiForWindow(hwnd) / 96.0;
            if (scale <= 0) scale = 1.0;

            var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest);
            if (area is null) return default;

            var wa = area.WorkArea;
            return new Windows.Foundation.Rect(
                wa.X / scale, wa.Y / scale, wa.Width / scale, wa.Height / scale);
        }
        catch
        {
            return default;
        }
    }

    /// <summary>
    /// 悬浮栏的**横向锚点**：窗口的哪一条边（或中心）固定不动，另一边随展开往外长。
    ///
    /// ★ 为什么需要它：两条悬浮栏并排（消息在左、数据在右）。如果一律"按屏幕正中摆"，
    ///   那么一条变宽时另一条就会被推着横向挪位置 —— 而用户要的是
    ///   **按钮始终不动**。所以改成"各自的贴边固定住，只朝远离对方的那一侧长"。
    /// </summary>
    public enum BarAnchorSide
    {
        /// <summary>窗口中心放在锚点上（只开一条栏时用）。</summary>
        Center,

        /// <summary>窗口**左边缘**放在锚点上：向右长（并排时右边那条）。</summary>
        Left,

        /// <summary>窗口**右边缘**放在锚点上：向左长（并排时左边那条）。</summary>
        Right,
    }

    /// <summary>
    /// 显示窗口但**不抢键盘焦点**（右下角通知、更新提示都用它）。
    /// ★ 鼠标点击照常有效；只是键盘焦点仍留在用户原来那个窗口上，
    ///   不会因为弹了个通知就把正在全屏看课件/打字的操作打断。
    /// </summary>
    public static void ShowWithoutFocus(Window? window)
    {
        try
        {
            if (window is null) return;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero)
            {
                window.Activate();
                return;
            }

            var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle | WsExNoActivate));

            ShowWindow(hwnd, SwShowNoActivate);
        }
        catch
        {
            // 兜底：万一 P/Invoke 失败，至少用 WinUI 自己的方式显示
            try { window?.Activate(); } catch { }
        }
    }

    /// <summary>
    /// 让一扇"显示但不抢焦点"的窗**暂时可以接受键盘输入**（点到输入框时调）。
    ///
    /// ★★ 为什么必须有这一步：<see cref="ShowWithoutFocus"/> 给窗口装了
    ///   `WS_EX_NOACTIVATE`，这种窗口**根本收不到键盘输入** ——
    ///   在它里面放个 TextBox，能点、能看到光标，就是打不进字
    ///   （悬浮栏记分面板的"找人"框就是这么被打不了字的）。
    ///   所以：点到输入框 → 去掉这个样式 + 把前台要过来；离开输入框 →
    ///   <see cref="RestoreNoActivate"/> 装回去，回到"不打扰别人"的状态。
    ///
    /// ★ 代价：这一刻它会短暂成为前台窗口，系统托盘面板会自己收起 ——
    ///   用户既然在打字，这个代价是应该的（不这样根本打不了字）。
    /// </summary>
    public static void AllowKeyboard(Window? window)
    {
        try
        {
            if (window is null) return;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;

            var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle & ~WsExNoActivate));

            // 前台要过来：不激活的话键盘输入没有去处（还是打不进字）
            try { window.Activate(); } catch { }
        }
        catch
        {
            // 放不开最多是"这一下打不了字"，不会把窗口弄坏
        }
    }

    /// <summary>
    /// 只把 `WS_EX_NOACTIVATE` **摘掉**、但**不去激活**（见 <see cref="AllowKeyboard"/>）。
    ///
    /// ★★ 用途（2026-10 修"打着打着突然打不进去"）：
    ///   用户正在输入的状态下，面板还会重新摆位 / 重填内容（换卡片、重排…），
    ///   万一哪一步（或系统自己）又把那个样式装了回去，键盘就**当场失效** ——
    ///   表现就是"点进去能打，打一会儿突然打不动了"。
    ///   每次摆位顺手确认一遍，输入状态就一直是通的。
    /// ★ 故意**不** Activate()：这里只是"保持可输入"，反复抢前台会把光标/输入法状态抖乱。
    /// ★ 已经是"能输入"的状态就什么都不做（不写注册表式的无谓调用）。
    /// </summary>
    public static void KeepKeyboard(Window? window)
    {
        try
        {
            if (window is null) return;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;

            var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            if ((exStyle & WsExNoActivate) == 0) return;      // 已经能输入，不用动

            SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle & ~WsExNoActivate));
        }
        catch
        {
            // 摘不掉也只是"这一次打不进字"，下一次摆位还会再试
        }
    }

    /// <summary>
    /// 输入结束：把 `WS_EX_NOACTIVATE` 装回去（见 <see cref="AllowKeyboard"/>）——
    /// 回到"点击照常响应、但不抢焦点"的常态。
    /// </summary>
    public static void RestoreNoActivate(Window? window)
    {
        try
        {
            if (window is null) return;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;

            var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle | WsExNoActivate));
        }
        catch
        {
            // 装不回去最多是"它以后会抢焦点"，不影响功能
        }
    }

    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const int SwShowNoActivate = 4;

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetClassNameW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder className, int maxCount);

    /// <summary>
    /// 桌面这会儿是不是"空着"（没有被任何**别人的**程序窗口挡着）。
    ///
    /// ★ 用途：桌面悬浮栏只在桌面空闲时露出来（见 Views/HubDockWindow 的「桌面守候」）——
    ///   用户要求"打开一个程序的窗口时，悬浮按钮在该窗口的下层，不遮挡别的软件"。
    ///   ★ 另一半靠 <see cref="MakeBarCard"/> 里的 `IsAlwaysOnTop = false`（不再置顶）。
    /// ★ 判据（任一成立就算空着）：
    ///   ① 取不到前台窗口（刚开机 / 锁屏 / 切换桌面）；
    ///   ② 前台是**桌面本体或任务栏这一类**（按类名判，见 <see cref="IsDesktopShellWindow"/>）；
    ///   ③ 前台窗口属于**本进程** —— 本软件自己的窗口不算"别的程序"挡着；
    ///      而且点一下面板里的输入框，面板自己就会被提到前台（见 <see cref="AllowKeyboard"/>），
    ///      不认下来的话，正打着字就会被自己的前台事件把面板藏掉。
    /// ★ 判断不了时返回 false（当"被挡着"）：宁可先藏起来，也不要压着别人的窗口。
    /// </summary>
    public static bool IsDesktopIdle()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return true;

            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == (uint)Environment.ProcessId) return true;

            return IsDesktopShellWindow(hwnd);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 这扇窗是不是"桌面那一层"：桌面本体（Progman / WorkerW —— 不同 Windows 版本用哪个不一定）、
    /// 主任务栏 / 副屏任务栏、任务栏上那个缩略图预览窗。
    /// ★ 开始菜单用的是 UWP 那一套类名（跟普通 UWP 应用同款），没法只看类名区分，故不列入 ——
    ///   打开开始菜单时悬浮栏会藏起来，无害（它也挡不着谁）。
    /// </summary>
    private static bool IsDesktopShellWindow(IntPtr hwnd)
    {
        try
        {
            var buffer = new System.Text.StringBuilder(256);
            if (GetClassName(hwnd, buffer, buffer.Capacity) <= 0) return false;

            return buffer.ToString() switch
            {
                "Progman" => true,
                "WorkerW" => true,
                "Shell_TrayWnd" => true,
                "Shell_SecondaryTrayWnd" => true,
                "TaskListThumbnailWnd" => true,

                // 系统菜单（桌面右键那份菜单就是它）—— 也算"桌面这一层"，
                // 否则在桌面上点一下右键，悬浮栏就藏了。
                "#32768" => true,

                _ => false,
            };
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 改窗口大小，并把窗口挪回屏幕工作区内。
    /// 用 Math.Max 兜底是为了防止工作区比窗口还小时 Math.Clamp 的参数顺序反过来。
    /// </summary>
    public static void Resize(Window? window, int width, int height)
    {
        try
        {
            var appWindow = window?.AppWindow;
            if (appWindow is null) return;

            appWindow.Resize(new SizeInt32(width, height));

            var area = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            var size = appWindow.Size;
            var at = appWindow.Position;

            var x = Math.Clamp(at.X, area.X, Math.Max(area.X, area.X + area.Width - size.Width));
            var y = Math.Clamp(at.Y, area.Y, Math.Max(area.Y, area.Y + area.Height - size.Height));

            if (x != at.X || y != at.Y) appWindow.Move(new PointInt32(x, y));
        }
        catch
        {
            // 尺寸调不动就维持原样，不能影响使用
        }
    }
}
