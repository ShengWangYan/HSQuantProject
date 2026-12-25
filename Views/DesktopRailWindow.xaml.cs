using System;
using System.Runtime.InteropServices;
using HensieyeQuant.Core;
using HensieyeQuant.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace HensieyeQuant.Views;

/// <summary>
/// 桌面右侧边缘条。
/// 展开/收起：尺寸跳变在 DWM Cloak 下完成，可见阶段只滑窗，避免改窗闪烁；
/// 内容一次挂载，收起不再拆建 HubDock。
/// </summary>
public sealed partial class DesktopRailWindow : Window
{
    private const int CollapsedWidthDip = 24;
    private const int CollapsedHeightDip = 48;
    private const int ExpandedWidthDip = 400;
    private const int VertMarginDip = 48;
    private const int SlideFrames = 14;
    private const int SlideFrameMs = 14;

    private bool _expanded;
    private bool _mounted;
    private bool _busy;
    private bool _popupStyleApplied;

    private static readonly Color EdgeFill = Color.FromArgb(255, 32, 32, 32);

    public DesktopRailWindow()
    {
        InitializeComponent();
        Title = "Hensieye";

        BuildCollapsedButton();
        BuildCollapseButton();
        ApplyChrome();
        ApplyLabels();

        if (Content is FrameworkElement root)
        {
            root.Loaded += (_, _) =>
            {
                BuildCollapsedButton();
                if (!_expanded) PlaceCollapsed(show: true);
            };
        }

        Closed += (_, _) =>
        {
            try { HubDock.CloseAll(); } catch { }
            DesktopRail.OnWindowClosed(this);
        };
    }

    public void PresentCollapsed()
    {
        ApplyChrome();
        ApplyLabels();
        BuildCollapsedButton();
        BuildCollapseButton();
        SetCollapsedVisual();
        PlaceCollapsed(show: true);
    }

    private void BuildCollapsedButton()
    {
        var fill = new SolidColorBrush(EdgeFill);
        Shell.Background = fill;
        EdgeButton.Background = fill;
        EdgeButton.BorderBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        EdgeButton.BorderThickness = new Thickness(0);
        EdgeButton.CornerRadius = new CornerRadius(0);
        EdgeButton.Padding = new Thickness(0);
        EdgeButton.Margin = new Thickness(0);
        EdgeButton.Content = new SymbolIcon
        {
            Symbol = Symbol.OpenPane,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
        };
    }

    private void BuildCollapseButton()
    {
        CollapseButton.Content = new SymbolIcon { Symbol = Symbol.ClosePane };
    }

    private void SetCollapsedVisual()
    {
        _expanded = false;

        EdgeButton.Visibility = Visibility.Visible;
        EdgeButton.IsEnabled = true;
        EdgeButton.IsHitTestVisible = true;
        EdgeButton.Opacity = 1;

        ExpandedRoot.Visibility = Visibility.Collapsed;
        ExpandedRoot.IsHitTestVisible = false;
        ExpandedRoot.Opacity = 1;
    }

    private void SetExpandedVisual()
    {
        EdgeButton.Visibility = Visibility.Collapsed;
        EdgeButton.IsHitTestVisible = false;

        ExpandedRoot.Visibility = Visibility.Visible;
        ExpandedRoot.IsHitTestVisible = true;
        ExpandedRoot.Opacity = 1;
    }

    private void ApplyLabels()
    {
        try
        {
            RailTitle.Text = Loc.T("hub.railTitle");
            MessagesItem.Header = Loc.T("nav.messages");
            ScoreItem.Header = Loc.T("hub.score");
            DataItem.Header = Loc.T("hub.data");

            // ★ 2026-12-04：快捷工具还没进语言包，先固定中文（和 XAML 里的初始值一致）
            ToolsItem.Header = "快捷工具";
        }
        catch
        {
            RailTitle.Text = "Desktop";
            MessagesItem.Header = "Messages";
            ScoreItem.Header = "Score";
            DataItem.Header = "Data";
            ToolsItem.Header = "快捷工具";
        }
    }

    private void ApplyChrome()
    {
        try
        {
            AppWindow.IsShownInSwitchers = false;
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsAlwaysOnTop = true;
            }
        }
        catch { }

        try
        {
            if (Content is FrameworkElement root)
                Appearance.ApplyThemeTo(root, AppState.Current.Settings.Theme);
        }
        catch { }

        BuildCollapsedButton();
        WindowChrome.RemoveWindowBorder(this);
        WindowChrome.SquareCorners(this);
        try { SystemBackdrop = null; } catch { }
    }

    private void ApplyPopupStyle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _popupStyleApplied) return;

        var style = WS_POPUP | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN;
        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(unchecked((int)style)));

        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        ex |= WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
        ex &= ~WS_EX_APPWINDOW;
        ex &= ~WS_EX_NOACTIVATE;
        ex &= ~WS_EX_TRANSPARENT;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));

        // 关掉系统改窗过渡，避免放大/缩小时 DWM 白闪
        var disable = 1;
        DwmSetWindowAttribute(hwnd, DwmwaTransitionsForcedisabled, ref disable, sizeof(int));

        _popupStyleApplied = true;
    }

    private void PlaceCollapsed(bool show = false)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var (scale, wa) = MeasureWorkArea();
            var w = Math.Max(1, Dip(CollapsedWidthDip, scale));
            var h = Math.Max(1, Dip(CollapsedHeightDip, scale));
            var x = wa.X + wa.Width - w;
            var y = wa.Y + (wa.Height - h) / 2;

            var first = !_popupStyleApplied;
            ApplyPopupStyle(hwnd);

            var flags = SWP_NOACTIVATE | SWP_NOCOPYBITS;
            if (show || first) flags |= SWP_SHOWWINDOW | SWP_FRAMECHANGED;

            SetWindowPos(hwnd, HWND_TOPMOST, x, y, w, h, flags);
            WindowChrome.RemoveWindowBorder(this);
            WindowChrome.SquareCorners(this);
            SuppressDwmWhiteEdge(hwnd);
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("桌面边缘条摆位失败", ex);
        }
    }

    private (int XShown, int XHidden, int Y, int W, int H) MeasureExpandedPlacement()
    {
        var (scale, wa) = MeasureWorkArea();
        var w = Dip(ExpandedWidthDip, scale);
        var topGap = Dip(VertMarginDip, scale);
        var h = Math.Max(Dip(320, scale), wa.Height - topGap * 2);
        var y = wa.Y + topGap;
        var xShown = wa.X + wa.Width - w;
        var xHidden = wa.X + wa.Width;
        return (xShown, xHidden, y, w, h);
    }

    private (double Scale, RectInt32 WorkArea) MeasureWorkArea()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = hwnd == IntPtr.Zero ? 1.0 : GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0) scale = 1.0;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
        var wa = area?.WorkArea ?? new RectInt32(0, 0, 1280, 720);
        return (scale, wa);
    }

    private static int Dip(int dip, double scale) => (int)Math.Round(dip * scale);

    private void EnsureMounted()
    {
        if (_mounted) return;
        try
        {
            HubDock.MountIntoRail(MessagesHost, ScoreHost, DataHost, this);
            _mounted = true;
            try { DragScroll.Attach(MessagesScroll); } catch { }
            try { DragScroll.Attach(DataScroll); } catch { }
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("边缘条挂载内容失败", ex);
        }
    }

    private async void Edge_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _expanded) return;
        await ExpandAsync();
    }

    private async void Collapse_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !_expanded) return;
        await CollapseAsync();
    }

    private async System.Threading.Tasks.Task ExpandAsync()
    {
        if (_busy || _expanded) return;
        _busy = true;
        try
        {
            Shell.Background = new SolidColorBrush(EdgeFill);

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var place = MeasureExpandedPlacement();
            ApplyPopupStyle(hwnd);

            // 尺寸跳变藏在 Cloak 里，并先摆到屏外右侧，揭开后只做滑入
            SetCloaked(hwnd, true);
            SetWindowPos(
                hwnd, HWND_TOPMOST,
                place.XHidden, place.Y, place.W, place.H,
                SWP_NOACTIVATE | SWP_NOCOPYBITS);
            WindowChrome.RemoveWindowBorder(this);
            WindowChrome.SquareCorners(this);
            SuppressDwmWhiteEdge(hwnd);

            SetExpandedVisual();
            EnsureMounted();

            // 等一帧让展开树完成布局，再揭开并滑入
            await YieldFrameAsync();
            SetCloaked(hwnd, false);

            await AnimateWindowXAsync(hwnd, place.XHidden, place.XShown, place.Y, place.W, place.H);
            _expanded = true;
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("桌面边缘条展开失败", ex);
            FinishCollapseNoAnim();
        }
        finally
        {
            _busy = false;
        }
    }

    private async System.Threading.Tasks.Task CollapseAsync()
    {
        if (_busy || !_expanded) return;
        _busy = true;
        try
        {
            Shell.Background = new SolidColorBrush(EdgeFill);
            ExpandedRoot.IsHitTestVisible = false;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var place = MeasureExpandedPlacement();

            // 整窗滑出右侧，屏幕上不出现缩窗白闪
            await AnimateWindowXAsync(hwnd, place.XShown, place.XHidden, place.Y, place.W, place.H);

            // 屏外再切回小按钮（Cloak 挡住尺寸跳变）
            SetCloaked(hwnd, true);
            BuildCollapsedButton();
            SetCollapsedVisual();
            PlaceCollapsed(show: false);
            await YieldFrameAsync();
            SetCloaked(hwnd, false);

            // 内容保留挂载，下次展开不再重建窗口
            _expanded = false;
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("桌面边缘条收起失败", ex);
            FinishCollapseNoAnim();
        }
        finally
        {
            _busy = false;
        }
    }

    private void FinishCollapseNoAnim()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            SetCloaked(hwnd, true);
            SetCollapsedVisual();
            BuildCollapsedButton();
            PlaceCollapsed(show: false);
            SetCloaked(hwnd, false);
        }
        catch { }
    }

    private static async System.Threading.Tasks.Task AnimateWindowXAsync(
        IntPtr hwnd, int fromX, int toX, int y, int w, int h)
    {
        if (hwnd == IntPtr.Zero || fromX == toX)
        {
            if (hwnd != IntPtr.Zero)
                SetWindowPos(hwnd, HWND_TOPMOST, toX, y, w, h, SWP_NOACTIVATE | SWP_NOSIZE);
            return;
        }

        for (var i = 1; i <= SlideFrames; i++)
        {
            var t = i / (double)SlideFrames;
            // EaseOutCubic
            var e = 1.0 - Math.Pow(1.0 - t, 3.0);
            var x = (int)Math.Round(fromX + (toX - fromX) * e);
            SetWindowPos(hwnd, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE | SWP_NOSIZE);
            await System.Threading.Tasks.Task.Delay(SlideFrameMs);
        }

        SetWindowPos(hwnd, HWND_TOPMOST, toX, y, w, h, SWP_NOACTIVATE | SWP_NOSIZE);
    }

    private async System.Threading.Tasks.Task YieldFrameAsync()
    {
        var tcs = new System.Threading.Tasks.TaskCompletionSource();
        try
        {
            var dq = DispatcherQueue;
            if (dq is null || !dq.TryEnqueue(() => tcs.TrySetResult()))
                tcs.TrySetResult();
        }
        catch
        {
            tcs.TrySetResult();
        }

        await tcs.Task;
        await System.Threading.Tasks.Task.Delay(16);
    }

    private static void SetCloaked(IntPtr hwnd, bool cloak)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var value = cloak ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaCloak, ref value, sizeof(int));
        }
        catch { }
    }

    private static void SuppressDwmWhiteEdge(IntPtr hwnd)
    {
        try
        {
            var none = unchecked((int)0xFFFFFFFE);
            DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref none, sizeof(int));
            var color = 0x00202020;
            DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref color, sizeof(int));
        }
        catch { }
    }

    private const int DwmwaTransitionsForcedisabled = 3;
    private const int DwmwaCloak = 13;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint WS_CLIPCHILDREN = 0x02000000;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const long WS_EX_TOPMOST = 0x00000008;
    private const long WS_EX_APPWINDOW = 0x00040000;
    private const long WS_EX_NOACTIVATE = 0x08000000;
    private const long WS_EX_TRANSPARENT = 0x00000020;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOCOPYBITS = 0x0100;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_FRAMECHANGED = 0x0020;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
