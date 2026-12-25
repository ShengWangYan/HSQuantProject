using System;

namespace HensieyeQuant.Views;

/// <summary>
/// 桌面右侧边缘条：主窗口后台时出现；已显示则不再强制收起（避免点开立刻被重置）。
/// </summary>
internal static class DesktopRail
{
    private static DesktopRailWindow? _window;

    public static void Show()
    {
        try
        {
            // 已在：不要 PresentCollapsed，否则每次 Sync 都会打断展开
            if (_window is not null) return;

            var window = new DesktopRailWindow();
            _window = window;
            window.PresentCollapsed();
        }
        catch (Exception ex)
        {
            Services.StartupLog.WriteException("打开桌面边缘条失败（不影响主程序）", ex);
            _window = null;
        }
    }

    public static void Close()
    {
        var window = _window;
        _window = null;
        if (window is null) return;
        try { HubDock.CloseAll(); } catch { }
        try { window.Close(); } catch { }
    }

    internal static void OnWindowClosed(DesktopRailWindow window)
    {
        if (ReferenceEquals(_window, window))
            _window = null;
    }
}
