namespace HensieyeQuant.Core;

/// <summary>
/// 主窗口侧栏切换时复用页面实例：离开视觉树前标记，避免 <see cref="Microsoft.UI.Xaml.FrameworkElement.Unloaded"/> 拆掉定时器与已加载的表格。
/// </summary>
public interface IShellCachedPage
{
    void SuspendForShellCache();
}