using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HensieyeQuant.Chrome;

/// <summary>
/// 将 Gemini 桌面端外壳尺寸应用到 WinUI 主窗口（顶栏 + 工作区让位）。
/// 对照 Gemini top_bar：40px 栏高、右侧 138px 窗口控件区。
/// </summary>
internal static class GeminiShell
{
    public static double TitleBarTopInsetDip => GeminiChrome.TitleBarHeightDip;

    public static void ApplyCustomChrome(
        Grid titleBarHost,
        params FrameworkElement[] contentWithTopInset)
    {
        var h = GeminiChrome.TitleBarHeightDip;
        var reserve = GeminiChrome.WindowControlsReserveDip;

        titleBarHost.Height = h;
        titleBarHost.Padding = new Thickness(0, 0, reserve, 0);
        titleBarHost.Visibility = Visibility.Visible;

        var margin = new Thickness(0, h, 0, 0);
        foreach (var el in contentWithTopInset)
        {
            if (el is null) continue;
            el.Margin = margin;
        }
    }

    public static void ApplySystemTitleBarFallback(
        Grid titleBarHost,
        params FrameworkElement[] contentWithTopInset)
    {
        titleBarHost.Visibility = Visibility.Collapsed;

        foreach (var el in contentWithTopInset)
        {
            if (el is null) continue;
            el.Margin = new Thickness(0);
        }
    }
}