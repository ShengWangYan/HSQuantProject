using System;

namespace HensieyeQuant.Core;

/// <summary>
/// 页面 ↔ 外壳之间的公共句柄。
/// </summary>
public static class Shell
{
    /// <summary>
    /// 主窗口句柄（HWND）。
    /// 非打包（unpackaged）的 WinUI 3 应用里，文件选择器必须显式绑定窗口，
    /// 否则 PickSingleFileAsync 会直接抛异常。
    /// </summary>
    public static IntPtr MainWindowHandle { get; set; }
}
