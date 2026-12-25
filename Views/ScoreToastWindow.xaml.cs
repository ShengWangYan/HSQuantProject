using System;
using System.Runtime.InteropServices;
using HensieyeQuant.Core;
using HensieyeQuant.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;

namespace HensieyeQuant.Views;

/// <summary>
/// 学生端"老师刚加减分"的通知：贴在**屏幕右下角**（任务栏之上），
/// 左侧紧贴一张动图（Flirting-Dog.gif），**点它才消失** —— 不自动关闭、不抢焦点。
///
/// ★ 为什么不用系统 Toast（WinRT ToastNotification / Windows App SDK AppNotification）：
///   系统通知的版式由 Windows 自己画，左侧只能放一张 **48×48 的静态**应用图标（还有内边距），
///   既不贴边、也不会动；而且横幅到点会自动收起。这里要的
///   "紧贴左边缘的动图 + 必须点一下才消失"在系统 Toast 里做不到，
///   所以做一个自绘窗口 —— 版式照 Windows 11 通知来（见 ScoreToastWindow.xaml）。
///
/// ★ 窗口的三个特性（都照 Views/TrayMenuWindow 那套已验证过的写法）：
///   · IsAlwaysOnTop          置顶，不被普通窗口压住
///   · IsShownInSwitchers=false  不出现在任务栏 / Alt+Tab
///   · WS_EX_NOACTIVATE + SW_SHOWNOACTIVATE  弹出时**不抢焦点**（老师端在讲台上操作时，
///     学生电脑上正在全屏看课件也不会被打断），但鼠标点击照样能收到
/// ★ 还有一条外观上的：**四角是直角**（WindowChrome.SquareCorners + XAML 里 CornerRadius=0）——
///   这张卡片是一整块平铺的底色，被切掉的圆角就是四个白角（见 ApplyWindowShape 的说明）。
/// </summary>
public sealed partial class ScoreToastWindow : Window
{
    /// <summary>同一时刻只留一条通知：来新消息就把上一条换掉（内容是最新的）。</summary>
    private static ScoreToastWindow? _current;

    /// <summary>卡片尺寸（逻辑像素；真正 Resize 时按屏幕 DPI 换算成物理像素）。</summary>
    private const int CardWidth = 400;
    private const int CardHeight = 120;

    /// <summary>距屏幕右下角的留白。</summary>
    private const int Margin = 16;

    private bool _closing;

    private ScoreToastWindow()
    {
        InitializeComponent();
        Title = "Hensieye 通知";

        LoadLeftImage();
        ApplyWindowShape();
    }

    // ============================================================
    //  对外入口
    // ============================================================

    /// <summary>
    /// 弹一条"老师刚加减分"的通知。已经有一条时直接换掉（同屏只留一条，内容最新）。
    /// </summary>
    public static void Show(MessageItem item)
    {
        try
        {
            _current?.CloseSafely();

            var window = new ScoreToastWindow();
            window.Fill(item);
            _current = window;
            window.ShowNoActivate();
        }
        catch
        {
            // 通知弹不出来不该影响主程序
        }
    }

    // ============================================================
    //  内容与外观
    // ============================================================

    private void Fill(MessageItem item)
    {
        TimeText.Text = item.ShortTime;
        TitleText.Text = item.Student;
        BodyText.Text = item.Reason.Length > 0
            ? item.DeltaText + "：" + item.Reason
            : item.DeltaText;

        // ★ 哪一端做的（老师端 / 学生端）：规则是"教室端只弹老师端的、班主任端只弹学生端的"
        //   （见 MainWindow.OnMessageArrived / OnActivityArrived），
        //   所以收到的人想知道"是谁干的"就靠这一枚标签。
        //   ★ 两个属性都算在模型里（见 Core/MessageCenter.MessageItem 的 ActorSide /
        //     ActorSideVisibility）：消息列表里那枚一模一样的标签也是它们，
        //     认不出端的旧记录一律整枚收起，不留空方框。
        SideText.Text = item.ActorSide;
        SideChip.Visibility = item.ActorSideVisibility;
    }

    /// <summary>左侧那张动图：本机缓存（服务器上那张）→ 程序自带那张 → 都没有就不显示这一列。</summary>
    private void LoadLeftImage()
    {
        var path = LoadingAssets.LocalPath(LoadingAssets.NoticeFileName);
        if (path is null)
        {
            LeftImage.Visibility = Visibility.Collapsed;
            return;
        }

        // ★ 必须让 UriSource 指向 .gif 文件本身：Image 只对"指向动图的图片源"
        //   播放多帧，先解成单帧再交给它就只剩一张静止图。
        try { LeftImage.Source = new BitmapImage(new Uri(path)); } catch { }
    }

    /// <summary>置顶 / 不进任务栏 / 无标题栏边框，并摆到屏幕右下角。</summary>
    private void ApplyWindowShape()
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
        catch
        {
        }

        // 独立窗口不继承主窗口主题：显式按软件里选的浅色 / 深色套一次
        Appearance.ApplyThemeTo(Card, AppState.Current.Settings.Theme);

        // 去掉系统画的那圈 1px 描边（浅色主题下就是一条白边）
        WindowChrome.RemoveWindowBorder(this);

        // ★★ 四角要**直角**：Win11 默认给每个窗口切一刀圆角，切掉的那四块
        //   露出来的是窗口后面的东西（浅色桌面上就是四个白角）。
        //   这张卡片是一整块平铺的底色，被切掉的角就是"没填满"。
        //   XAML 那边的 CornerRadius 也一并写成了 0（两处必须同时改，见各处的说明）。
        WindowChrome.SquareCorners(this);

        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

            // ★ 尺寸与位置要用**物理像素**：XAML 里写的是逻辑像素（DIP），
            //   高分屏上不换算的话卡片会缩成一小块。
            var scale = GetDpiForWindow(hwnd) / 96.0;
            if (scale <= 0) scale = 1.0;

            var width = (int)Math.Round(CardWidth * scale);
            var height = (int)Math.Round(CardHeight * scale);
            var gap = (int)Math.Round(Margin * scale);

            AppWindow.Resize(new SizeInt32(width, height));

            // WorkArea 已排除任务栏：所以贴的是"任务栏之上"的右下角
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
            if (area is not null)
            {
                var wa = area.WorkArea;
                AppWindow.Move(new PointInt32(
                    wa.X + wa.Width - width - gap,
                    wa.Y + wa.Height - height - gap));
            }
        }
        catch
        {
        }
    }

    /// <summary>显示但不激活（键盘焦点仍留在原来那个窗口上）。</summary>
    private void ShowNoActivate()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

            var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle | WS_EX_NOACTIVATE));

            ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        }
        catch
        {
            // 兜底：万一 P/Invoke 失败，至少用 WinUI 自己的方式显示
            try { Activate(); } catch { }
        }
    }

    // ============================================================
    //  关闭
    // ============================================================

    /// <summary>点卡片本身：关掉通知，并把主界面叫出来（跟系统通知点一下的效果一致）。</summary>
    private void Card_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (_closing) return;

        CloseSafely();
        try { App.Main?.ShowMainWindow(); } catch { }
    }

    /// <summary>点右上角的 ✕：只关通知，不打开主界面。</summary>
    private void Close_Click(object sender, RoutedEventArgs e) => CloseSafely();

    private void CloseSafely()
    {
        if (_closing) return;
        _closing = true;

        if (ReferenceEquals(_current, this)) _current = null;

        try { Close(); } catch { }
    }

    // ============================================================
    //  Win32（与 TrayMenuWindow 同一套做法）
    // ============================================================

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_SHOWNOACTIVATE = 4;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);
}
