using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace HensieyeQuant.Views;

/// <summary>
/// 快捷工具窗口的公共摆放逻辑：按设计尺寸开窗，摆在**桌面工作区正中**。
/// ★ 尺寸写的是逻辑像素（XAML 单位），这里按窗口所在屏幕的 DPI 换成物理像素，
///   免得 125% / 150% 缩放下窗口偏小或偏出屏幕。
/// ★ 用普通 OverlappedPresenter（有标题栏、能拖动、进任务栏）——
///   用户要的是"全新的窗口"，不是贴在边上的卡片。
/// </summary>
internal static class QuickWindows
{
    public static void CenterOnWorkArea(Window window, int widthDip, int heightDip)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            var scale = hwnd == IntPtr.Zero ? 1.0 : GetDpiForWindow(hwnd) / 96.0;
            if (scale <= 0) scale = 1.0;

            var width = (int)Math.Round(widthDip * scale);
            var height = (int)Math.Round(heightDip * scale);

            window.AppWindow.Resize(new SizeInt32(width, height));

            var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest);
            var work = area.WorkArea;

            window.AppWindow.Move(new PointInt32(
                work.X + (work.Width - width) / 2,
                work.Y + (work.Height - height) / 2));
        }
        catch
        {
            // 摆不明白就让系统按默认位置开，功能本身不受影响
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
