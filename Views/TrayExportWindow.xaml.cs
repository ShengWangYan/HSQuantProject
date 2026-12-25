using System;
using System.Runtime.InteropServices;
using HensieyeQuant.Core;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.System;

namespace HensieyeQuant.Views;

/// <summary>
/// 托盘菜单里点「定时自动导出」/「导出位置」时，**紧贴菜单左侧**展开的那块设置面板
/// （界面见 TrayExportWindow.xaml）。
///
/// ★★ 2026-10 按用户要求：
///   · 点「定时自动导出」→ 在托盘菜单**左侧紧贴**展开，露出"定时"那部分设置；
///   · 点「导出位置」    → 同样在菜单左侧紧贴展开，露出"导出位置"那部分设置；
///   · 两处装的都是与软件设置页**同一个面板**（Views/ExportSettingsPanel，
///     只是分区不同），而且是实时同步的（同步机制见那个控件的说明）。
///
/// ★★ 与托盘菜单是**并排同时显示**的两块（像系统菜单往左展开的子面板）：
///   菜单那边为此做了两件事（见 TrayMenuWindow）：开着这块面板时不因为
///   "系统托盘浮出面板收起了"而自关；判"点在窗口外"时把这块面板的矩形也算进去。
///   所以两边能一直并排摆着，用户点到面板里改设置，菜单不会消失。
///
/// ★ 它是一扇**普通可激活窗口**（不像托盘菜单那样带 NOACTIVATE）：
///   里面要打字（间隔分钟数、保留份数），不激活就收不到键盘。
///
/// ★ 同一时刻只留一扇：点另一条会把当前这扇换成对应的分区重新展开。
/// </summary>
public sealed partial class TrayExportWindow : Window
{
    /// <summary>已经开着的那一扇（同一时刻只留一扇）。</summary>
    private static TrayExportWindow? _current;

    /// <summary>与托盘菜单之间留的缝（逻辑像素）。
    /// ★ 0 = 紧贴（用户要求"紧贴托盘菜单的左侧"）。面板自带一圈窗口描边，
    ///   两块之间那条细线正好说明"这是两块"，不会糊成一片。</summary>
    private const int GapDesign = 0;

    /// <summary>设计宽度（逻辑像素）。够放下"导出位置"那一行：路径框 + 「打开」+「固定」。</summary>
    private const int DesignWidth = 400;

    /// <summary>
    /// 设计高度按分区给（逻辑像素）：
    /// ★ 宁可给宽一点也别给窄了 —— 给窄了内容会被裁；给宽了只是底部多一小块空白。
    ///   而且里面那层 ScrollViewer 是兜底：万一系统字号放大导致装不下，还能滚。
    /// </summary>
    private const int DesignHeightAutoExport = 380;

    private const int DesignHeightLocation = 290;

    /// <summary>这一扇现在露的是哪个分区。</summary>
    private readonly ExportPanelSection _section;

    /// <summary>XAML 里 {x:Bind L('key')} 的入口（与其它页面 / 窗口同一套）。</summary>
    public string L(string key) => Loc.T(key);

    private TrayExportWindow(ExportPanelSection section)
    {
        _section = section;

        InitializeComponent();

        // ★ 先按分区把面板摆好（哪几段露出、标题说明写什么），再显示窗口
        Panel.Configure(section);

        Title = Loc.T(SectionTitleKey());
        TitleText.Text = Loc.T(SectionTitleKey());

        // ★ 独立窗口不在主窗口的可视树里，主窗口设的主题管不到它 ——
        //   必须显式按软件里选的浅色 / 深色套一次（与菜单窗、主窗口同一套做法）。
        Appearance.ApplyThemeTo(Root, AppState.Current.Settings.Theme);

        try
        {
            // ★ 自绘顶部条（与主窗口同一套，只是这里没有最小化/最大化）
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(TitleBarHost);
            AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;

            // 不在任务栏 / Alt+Tab 留条目：它是"贴着小菜单的一块设置面板"
            AppWindow.IsShownInSwitchers = false;

            if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(true, false);   // 边框留着、系统标题栏不要
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsAlwaysOnTop = true;                // 贴着托盘，压在最上面
            }
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("导出设置面板：窗口样式没设上（已退回系统标题栏）", ex);
        }

        // ★ 按有效像素定尺寸并夹进工作区（失败只影响大小，不影响功能）
        var height = section == ExportPanelSection.Location ? DesignHeightLocation : DesignHeightAutoExport;
        StartupLog.Write("导出设置面板：" + WindowChrome.ResizeToDesignSize(this, DesignWidth, height));

        // ---- Esc 关闭 ----
        if (Content is UIElement root)
        {
            var escape = new KeyboardAccelerator { Key = VirtualKey.Escape };
            escape.Invoked += (_, e) => { e.Handled = true; Close(); };
            root.KeyboardAccelerators.Add(escape);
        }

        // 关掉之后：
        //   ① 把"当前那一扇"清空（★ 只在自己仍是"当前那一扇"时清 ——
        //      换分区时会先关旧的再建新的，旧的那扇晚一步触发 Closed，
        //      不加这个判断就会把**新的**那扇从记录里抹掉）；
        //   ② 面板要显式摘掉"设置变了"的订阅 —— 独立窗口关闭时不一定触发控件的
        //      Unloaded，不摘的话每开一次就多一份死订阅（见 ExportSettingsPanel.Detach）。
        Closed += (_, _) =>
        {
            if (ReferenceEquals(_current, this)) _current = null;
            try { Panel.Detach(); } catch { }
        };
    }

    /// <summary>这块面板顶上的标题取哪条词条。</summary>
    private string SectionTitleKey() => _section == ExportPanelSection.Location
        ? "tray.exportLocation"
        : "tray.autoExport";

    /// <summary>
    /// 打开（或叫出 / 换成别的分区）这块面板，并把它**紧贴**在
    /// <paramref name="anchor"/>（= 托盘菜单那扇窗）的左侧。
    ///
    /// ★ 底边与菜单**对齐**：两块一起"坐"在托盘上方那一行上，看起来就是菜单往左长出来一块。
    /// ★ 已经开着**同一分区** → 直接叫到前面来，不重建（免得闪一下）。
    /// ★ 开着**别的分区** → 关掉旧的、按新分区重开一扇。
    /// ★ 问不到 anchor 的位置 → 退回**光标位置**，绝不因此不弹。
    /// </summary>
    public static void OpenBeside(Window? anchor, ExportPanelSection section)
    {
        try
        {
            if (_current is not null)
            {
                if (_current._section == section)
                {
                    _current.Activate();
                    return;
                }

                _current.Close();
                _current = null;
            }

            var window = new TrayExportWindow(section);
            _current = window;

            window.PlaceLeftOf(anchor);
            window.Activate();
        }
        catch (Exception ex)
        {
            // 开不出来最多是"点了没反应"，不能影响软件其它部分
            _current = null;
            StartupLog.WriteException("打开导出设置面板失败（不影响其它功能）", ex);
        }
    }

    /// <summary>当前有没有开着这块面板（托盘菜单据此决定"别自己关掉"）。</summary>
    public static bool IsOpen => _current is not null;

    /// <summary>
    /// 光标是不是落在这块面板里。
    /// ★ 托盘菜单那边判"点在窗口外面"时要连这一块一起算 ——
    ///   否则用户一点进面板改设置，菜单就先自己关掉了。
    /// </summary>
    public static bool CursorInsidePanel()
    {
        var window = _current;
        if (window is null) return false;

        try
        {
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (!GetWindowRect(handle, out var rect)) return false;
            if (!GetCursorPos(out var point)) return false;

            return point.X >= rect.Left && point.X <= rect.Right
                && point.Y >= rect.Top && point.Y <= rect.Bottom;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把这块面板收掉（托盘的「退出软件」等动作顺手收一下）。</summary>
    public static void CloseCurrent()
    {
        try { _current?.Close(); } catch { }
    }

    /// <summary>这块面板左上角之外的右上角那个关闭按钮（自绘的，见 TrayExportWindow.xaml）。</summary>
    private void Close_Click(object sender, RoutedEventArgs e)
    {
        try { Close(); } catch { }
    }

    /// <summary>面板里的「个人中心」之类的跳转不做：这里只有设置，关掉就回到菜单旁边。</summary>

    /// <summary>
    /// 把面板摆到锚点窗口的左侧（**紧贴**：缝 = 0；底边对齐）。
    /// 锚点用不了时退回光标位置。
    /// </summary>
    private void PlaceLeftOf(Window? anchor)
    {
        try
        {
            var size = AppWindow.Size;
            if (size.Width <= 0 || size.Height <= 0) return;

            // 逻辑像素 → 物理像素：AppWindow.Move 认物理像素
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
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

            var gap = (int)Math.Round(GapDesign * scale);

            // ---- 锚点：优先托盘菜单那扇窗，问不到就用光标 ----
            var anchorX = 0;
            var anchorTop = 0;
            var anchorBottom = 0;
            var haveAnchor = false;

            if (anchor is not null)
            {
                try
                {
                    var anchorHandle = WinRT.Interop.WindowNative.GetWindowHandle(anchor);
                    if (anchorHandle != IntPtr.Zero && GetWindowRect(anchorHandle, out var rect))
                    {
                        anchorX = rect.Left;
                        anchorTop = rect.Top;
                        anchorBottom = rect.Bottom;
                        haveAnchor = rect.Right > rect.Left;
                    }
                }
                catch
                {
                }
            }

            if (!haveAnchor && GetCursorPos(out var cursor))
            {
                anchorX = cursor.X;
                anchorTop = cursor.Y;
                anchorBottom = cursor.Y;
                haveAnchor = true;
            }

            if (!haveAnchor) return;

            // 用"锚点所在那块屏"的工作区（多显示器下取托盘那块屏）
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromPoint(
                new PointInt32(anchorX, anchorTop),
                Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;

            var maxX = Math.Max(area.X, area.X + area.Width - size.Width);
            var maxY = Math.Max(area.Y, area.Y + area.Height - size.Height);

            // 左：面板的**右边缘**贴着菜单左边缘（紧贴，缝 0）
            // 下：底边与菜单**底边对齐**（两块一起"坐"在托盘上方那一行上）
            var x = Math.Clamp(anchorX - gap - size.Width, area.X, maxX);
            var y = Math.Clamp(anchorBottom - size.Height, area.Y, maxY);

            AppWindow.Move(new PointInt32(x, y));
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("导出设置面板：定位没做成（不影响使用）", ex);
        }
    }

    // ============================================================
    //  Win32（只用来问位置：锚点窗口的矩形 / 光标位置 / 屏幕缩放）
    // ============================================================

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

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
