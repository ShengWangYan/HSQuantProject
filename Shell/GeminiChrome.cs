namespace HensieyeQuant.Chrome;

/// <summary>
/// Gemini 桌面端外壳尺寸约定（对照 Google Gemini app top_bar.html）。
/// 本工程不引入 Electron；由 WinUI 3 充当宿主，工作区仍是既有 XAML 页面。
/// 参考：WinUI 自定义标题栏 https://learn.microsoft.com/windows/apps/develop/title-bar
/// </summary>
internal static class GeminiChrome
{
    public const double TitleBarHeightDip = 40;

    /// <summary>主窗口客户区圆角（Win10 靠 XAML 裁剪；Win11 另加 DWM）。</summary>
    public const double ClientCornerRadiusDip = 12;

    /// <summary>自绘标题栏按钮时右侧不留空（138 仅适用于系统画按钮的 Electron 壳）。</summary>
    public const double WindowControlsReserveDip = 0;
}