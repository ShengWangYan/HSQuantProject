using Microsoft.UI.Xaml;

namespace HensieyeQuant.Views;

/// <summary>
/// 给 XAML 的 x:Bind 用的几个小函数。
///
/// ★ 为什么需要它：WinUI 的 x:Bind 支持"绑定到静态方法"（{x:Bind views:Fx.When(...)}），
///   但不像 WPF 那样自带 Bool→Visibility 转换器。与其自己写一个 IValueConverter 类，
///   不如直接绑一个静态方法 —— 更短、也不用在 Page.Resources 里再挂一条。
/// </summary>
public static class Fx
{
    /// <summary>true → 显示，false → 折叠（不占位）。</summary>
    public static Visibility When(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>true → 折叠，false → 显示。</summary>
    public static Visibility Unless(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;
}
