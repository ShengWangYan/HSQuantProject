using System;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace HensieyeQuant.Services;

/// <summary>
/// 一体机自适应：**按这台机器的屏幕算一个"界面缩放系数"**，各页面拿它放大尺寸与字号。
///
/// ★ 要解决的问题（教室里的一体机五花八门）：
///   · 3840×2160（4K）**系统缩放 100%** —— 这种机器上"有效像素"就等于物理像素，
///     窗口里 17 号的字只有 17 个物理像素高，学生站在两米外根本看不清；
///     而窗口按 1360 有效像素开出来，在 3840 宽的屏上只占中间三分之一，四周全浪费。
///   · 3840×2160 但系统缩放 150%~200% —— 系统自己已经把所有东西放大过了，
///     这时**一点都不能再放大**，否则界面会大得离谱。
///   · 1366×768 的老教室机 —— 有效像素只有 1366 宽，系数必须是 1.0，
///     再放大连一行表格都放不下。
///
/// ★ 唯一的判断依据就是"**有效像素（DIP）**下了多大的屏"：
///     有效宽 = 物理宽 ÷ 系统缩放。3840@100% → 3840；3840@200% → 1920；1366@100% → 1366。
///   然后拿它跟参考屏（1920×1080，这个软件的界面就是按它设计的）比：
///     系数 = clamp(min(有效宽/1920, 有效高/1080), 1.00, 1.75)
///   · 1366×768  → 0.71 → **被夹到 1.00**（跟改造前一模一样，老机器不吃亏）
///   · 1920×1080 → 1.00（标准屏，一格不变）
///   · 2560×1440 → 1.33（4K@150% 就是这一档）
///   · 3840×2160 → 2.00 → **被夹到 1.75**（4K@100%，字放大约 1.75 倍）
///
/// ★ 为什么上限是 1.75 而不是 2.0：
///   再大下去表格一屏就剩两三列了 —— 这个软件是"一屏看一个班"的，
///   字大和看得全之间要有个取舍。想调就改 <see cref="MaxFactor"/>（一个数字）。
///
/// ★ 系数取 0.05 的整数倍：1.33、1.4 这种值会让每个尺寸都变成一堆小数，
///   对不齐、也难排查；取整到 1.35 之类反而好读。
///
/// ★ 探测失败 / 窗口还没显示出来（--smoke 自检就是这样）→ 一律按 1.00 处理，
///   绝不抛异常：最糟糕的结果只是"没放大"，而不是打不开。
///
/// ★ 跨屏拖动、系统缩放被改都会重算：XamlRoot.Changed 与 AppWindow.Changed 两处都听着，
///   系数真的变了就通过 <see cref="Changed"/> 通知已经打开的页面重新套一遍。
/// </summary>
internal static class UiScale
{
    /// <summary>参考屏（这个软件的界面就是按 1920×1080 有效像素设计的）。</summary>
    private const double ReferenceWidth = 1920;
    private const double ReferenceHeight = 1080;

    /// <summary>系数下限：**1.0 = 不放大**。老机器（1366×768）就停在这里，不做任何缩小。</summary>
    private const double MinFactor = 1.0;

    /// <summary>系数上限（4K@100% 会顶到这里）。调这一个数字就能整体变大 / 变小。</summary>
    private const double MaxFactor = 1.75;

    /// <summary>系数的取整步长（见类注释：避免一堆零碎小数）。</summary>
    private const double Step = 0.05;

    private static Window? _window;
    private static XamlRoot? _hintRoot;
    private static bool _hooked;
    private static bool _rootHooked;
    private static string _lastReport = "";

    /// <summary>
    /// 事件驱动的重探所排的"尾单"（见 <see cref="ScheduleRefresh"/>）。
    /// ★ 拖动窗口时系统每帧都会通知"尺寸变了"，而每次探测都要问一遍系统显示器信息
    ///   （<c>DisplayArea.GetFromWindowId</c> 是跨进程调用）—— 那点开销乘以每秒 60 次，
    ///   在低配一体机上就是实打实的卡顿来源之一。
    /// </summary>
    private static DispatcherQueueTimer? _settle;

    private static double _factor = 1.0;
    private static string _report = "尚未探测（按 1.00 处理）";

    /// <summary>当前的界面缩放系数（1.00 = 原样，1.35 = 放大三成半）。</summary>
    public static double Factor => _factor;

    /// <summary>一行可读的探测结果（写进启动日志，远程排查"一体机上界面不对"就看它）。</summary>
    public static string Report => _report;

    /// <summary>
    /// 系数变了。已经打开的页面挂这个事件重新套一遍尺寸（比如老师把窗口拖到另一台显示器）。
    /// ★ 只在**真的变了**的时候触发，拖动窗口的过程中不会反复触发。
    /// </summary>
    public static event Action? Changed;

    /// <summary>
    /// 把一个"按 1920 设计"的尺寸换算成这台机器该用的尺寸。
    /// 页面里的尺寸与字号统一走这里，别自己乘系数 —— 将来改换算规则只用改这一处。
    /// </summary>
    public static double D(double design) => Math.Round(design * _factor, 2);

    /// <summary>
    /// 挂上自适应（主窗口创建时调一次就够）。
    /// ★ 构造窗口时 XamlRoot 还不存在，所以这里除了立刻探测一次，
    ///   还要等窗口内容 Loaded 之后再探一次（那时才拿得到真实的缩放比）。
    /// </summary>
    public static void Attach(Window? window)
    {
        _window = window;

        // 先按"拿不到屏幕信息"探一次：能拿到就有值，拿不到就是 1.00，都不影响启动
        Refresh();

        if (_hooked) return;
        _hooked = true;

        try
        {
            if (window?.Content is FrameworkElement root)
            {
                if (root.XamlRoot is not null)
                {
                    HookXamlRoot(root.XamlRoot);
                }
                else
                {
                    // 窗口内容进可视树之后 XamlRoot 才有效 —— 那时再挂、再探
                    root.Loaded += (_, _) =>
                    {
                        HookXamlRoot(root.XamlRoot);
                        Refresh();
                    };
                }
            }

            // 拖到另一台显示器、或系统缩放被改：AppWindow 会报尺寸 / 位置变化
            // ★ 走合帧那条路（拖动窗口时这个事件每帧都来，见 ScheduleRefresh）
            window!.AppWindow.Changed += (_, args) =>
            {
                if (args.DidSizeChange || args.DidPositionChange) ScheduleRefresh();
            };
        }
        catch (Exception ex)
        {
            // 探测不到就永远是 1.00：界面跟改造前一模一样，只是没放大
            StartupLog.WriteException("挂载一体机自适应探测失败（界面按 1.00 处理）", ex);
        }
    }

    /// <summary>
    /// 页面加载时调一次：把自己的 XamlRoot 交给探测。
    ///
    /// ★ 为什么需要这一条：
    ///   主窗口构造函数里调 <see cref="Attach"/> 那一刻，窗口还没显示出来、
    ///   拿不到 XamlRoot，所以那时只能按 1.00 处理。而**页面 Loaded 时一定有 XamlRoot**
    ///   —— 由页面把这块"屏"交进来，系数就在学生真正看到界面之前算准了。
    ///   （实测：主窗口构造 + Loaded 两处都可能拿不到，页面这里最稳。）
    /// </summary>
    public static void Refresh(XamlRoot? root)
    {
        if (root is not null)
        {
            _hintRoot = root;
            HookXamlRoot(root);
        }

        Refresh();
    }

    /// <summary>
    /// 事件驱动（窗口尺寸/位置变化、系统缩放变化）时的重探：**合并到停手后再探一次**。
    ///
    /// ★★ 为什么要合帧（2026-10-15 修"拖动窗口卡顿"）：
    ///   按住窗口边缘拖大拖小时，<c>AppWindow.Changed</c> 与 <c>XamlRoot.Changed</c>
    ///   都是**每帧一次**。而每次 <see cref="Refresh"/> 都要问系统"这块屏的工作区多大"
    ///   （<c>DisplayArea.GetFromWindowId</c>，跨进程调用）再拼一行说明文字 ——
    ///   每秒 60 次这样的调用，在低配一体机上光这一件事就能吃掉可观的 CPU，
    ///   表现就是"拖窗口时整台机器都发涩"。
    ///
    /// ★ 合帧是安全的：系数只取决于"这块屏有效像素多大"，
    ///   而**改变窗口大小并不会改变这个值** —— 只有换显示器 / 改系统缩放才会。
    ///   那两种情况在用户停手之后照样会被探到（200ms 的延迟根本感知不到）。
    /// </summary>
    private static void ScheduleRefresh()
    {
        try
        {
            var queue = _window?.DispatcherQueue;
            if (queue is null)
            {
                Refresh();      // 拿不到队列就只能照旧（慢一点，但结果一样）
                return;
            }

            if (_settle is null)
            {
                _settle = queue.CreateTimer();
                _settle.Interval = TimeSpan.FromMilliseconds(200);
                _settle.IsRepeating = false;
                _settle.Tick += (_, _) =>
                {
                    try { _settle?.Stop(); } catch { }
                    Refresh();
                };
            }

            // 重新计时：手不停就一直往后推，停手 200ms 后探一次
            _settle.Stop();
            _settle.Start();
        }
        catch
        {
            Refresh();
        }
    }

    /// <summary>
    /// 重新探测一次屏幕（**入口**：<see cref="Attach"/> 时、页面 Loaded 时、
    /// 以及 <see cref="ScheduleRefresh"/> 合帧之后的尾单）。
    ///
    /// ★★ 2026-10-15：窗口尺寸 / 位置变化**不再直接调这里**，改走 <see cref="ScheduleRefresh"/> ——
    ///   那个事件在拖动窗口时每帧都来，而这里每次都要问一遍系统（跨进程调用），
    ///   在低配一体机上是很实在的开销。
    /// ★ 系数没变就什么都不做（不通知页面、也不刷日志）—— 所以多调几次也不会重复干活。
    /// </summary>
    public static void Refresh()
    {
        var (factor, report) = Detect();
        var changed = Math.Abs(factor - _factor) > 0.001;

        _factor = factor;
        _report = report;

        if (changed || report != _lastReport)
        {
            _lastReport = report;

            StartupLog.Write(string.Format(
                "一体机自适应：{0}{1}",
                report,
                changed ? string.Format("（界面系数 {0:0.00}x）", factor) : ""));
        }

        if (changed)
        {
            try { Changed?.Invoke(); }
            catch (Exception ex)
            {
                StartupLog.WriteException("重新套用界面缩放失败（不影响功能）", ex);
            }
        }
    }

    /// <summary>
    /// 把学生端窗口铺满屏幕（已经占了工作区 <paramref name="coverage"/> 以上就什么都不做）。
    ///
    /// ★ 为什么学生端要铺满：教室里那台一体机就是"学生操作台"，
    ///   窗口只占中间一小块（4K 屏上尤其夸张）等于白白浪费大屏、字还显小。
    /// ★ 返回 true = **这次是我们铺开的**，退出学生端时要还原回去（见 <see cref="Unfit"/>）——
    ///   老师自己摆好的窗口尺寸不能被我们改完就不管了。
    /// ★ 用"最大化"而不是"改尺寸"：最大化是系统的标准行为，
    ///   还原也有一条现成的路（Restore），而且不会出现"窗口比屏幕还大一点点"这种怪状态。
    /// </summary>
    public static bool FitToScreen(Window? window, double coverage = 0.85)
    {
        try
        {
            if (window is null) return false;

            // ★ 自检（--smoke）模式下不碰窗口：
            //   诊断工具不该改变用户的窗口状态，而且自检报告里那行
            //   "OK MainWindow 窗口 1360x900"要跟平时可比（见 App.RunSmokeTest）。
            if (StartupArgs.Has("--smoke")) return false;

            var work = DisplayArea
                .GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary)
                .WorkArea;

            var size = window.AppWindow.Size;

            // 已经占了工作区大半 → 别动它（用户可能就喜欢这个尺寸）
            if (size.Width >= work.Width * coverage && size.Height >= work.Height * coverage) return false;

            if (window.AppWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State != OverlappedPresenterState.Maximized)
            {
                presenter.Maximize();

                StartupLog.Write(string.Format(
                    "学生端：窗口 {0}×{1} 不足工作区 {2}×{3} 的 {4:0}%，已铺满屏幕",
                    size.Width, size.Height, work.Width, work.Height, coverage * 100));

                return true;
            }
        }
        catch (Exception ex)
        {
            // 铺不满只是"看着小一点"，绝不能影响学生端进得去
            StartupLog.WriteException("把学生端窗口铺满屏幕失败（不影响使用）", ex);
        }

        return false;
    }

    /// <summary>把 <see cref="FitToScreen"/> 铺开的窗口还原回原来的大小（退出学生端时调）。</summary>
    public static void Unfit(Window? window)
    {
        try
        {
            if (window?.AppWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Maximized)
            {
                presenter.Restore();
            }
        }
        catch
        {
            // 还原不了就保持最大化：不影响任何功能
        }
    }

    // ============================================================
    //  内部
    // ============================================================

    private static void HookXamlRoot(XamlRoot? root)
    {
        if (root is null || _rootHooked) return;
        _rootHooked = true;

        try
        {
            // 系统缩放变了（老师改了显示设置、或窗口被拖到另一台不同缩放的屏）：
            // 这个事件是 XAML 层最准的入口
            // ★ 同样走合帧那条路（尺寸变化也会让它触发，见 ScheduleRefresh）
            root.Changed += (_, _) => ScheduleRefresh();
        }
        catch
        {
            // 挂不上就靠 AppWindow.Changed 那条路
        }
    }

    /// <summary>量屏幕。返回（系数，给人看的一行说明）。任何一步失败都退回 1.00。</summary>
    private static (double Factor, string Report) Detect()
    {
        try
        {
            var window = _window;
            if (window is null) return (1.0, "没有窗口，按 1.00 处理");

            // ★ 优先用页面交进来的那块（见 Refresh(XamlRoot)）；没有才去问窗口内容
            var root = _hintRoot ?? (window.Content as FrameworkElement)?.XamlRoot;
            if (root is null) return (1.0, "窗口还没显示出来，暂按 1.00 处理");

            var scale = root.RasterizationScale;        // 1.0 = 100%
            if (scale <= 0) scale = 1.0;

            var work = DisplayArea
                .GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary)
                .WorkArea;                              // 物理像素，已扣掉任务栏

            var logicalWidth = work.Width / scale;      // = 这块屏"有效像素"下有多宽
            var logicalHeight = work.Height / scale;

            var raw = Math.Min(logicalWidth / ReferenceWidth, logicalHeight / ReferenceHeight);
            var factor = Math.Clamp(raw, MinFactor, MaxFactor);

            factor = Math.Round(Math.Round(factor / Step) * Step, 2);   // 取整到 0.05

            return (factor, string.Format(
                "工作区 {0}×{1} 物理像素 / 系统缩放 {2:0.##}x → 有效像素 {3:0}×{4:0}，界面系数 {5:0.00}x",
                work.Width, work.Height, scale, logicalWidth, logicalHeight, factor));
        }
        catch (Exception ex)
        {
            return (1.0, "探测屏幕失败（按 1.00 处理）：" + ex.GetType().Name);
        }
    }
}
