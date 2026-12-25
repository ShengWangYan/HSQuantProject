using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace HensieyeQuant.Services;

/// <summary>托盘右键菜单的一项。</summary>
public sealed class TrayMenuItem
{
    public string Text { get; init; } = "";
    public Action? Command { get; init; }
    public bool IsSeparator { get; init; }
    public bool Checked { get; init; }
    public bool Enabled { get; init; } = true;

    public static TrayMenuItem Separator() => new() { IsSeparator = true };

    public static TrayMenuItem Item(string text, Action command, bool enabled = true) =>
        new() { Text = text, Command = command, Enabled = enabled };

    public static TrayMenuItem Check(string text, bool isChecked, Action command) =>
        new() { Text = text, Command = command, Checked = isChecked };
}

/// <summary>
/// 系统托盘图标 —— **纯 Win32 实现，不依赖任何第三方包**。
///
/// 为什么不用 H.NotifyIcon.WinUI：
///   1) 它的最新稳定版 2.4.1 **只提供 net10.0 依赖组**，本工程是 net8.0，
///      根本装不上；能装的最高版本是 2.3.2。
///   2) 更要紧的是，这个工程已经因为"手动引用第三方包"踩过两次坑
///      （NU1605 包降级、XAML 编译器内部错误）。而 Shell_NotifyIcon 是
///      二十多年没变过的稳定 API，自己实现等于把这一类风险彻底关掉。
///   3) 图标可以直接从**文件路径**加载，不依赖 ms-appx，非打包应用行为确定。
///
/// 实现要点：
///   · 托盘消息要投递到某个窗口，这里复用主窗口的 HWND，
///     用 comctl32 的 SetWindowSubclass 把消息钩进来（链式调用，不影响 WinUI 自身）。
///   · 回调委托必须由静态字段持有，否则会被 GC 回收导致崩溃。
///   · 右键菜单用 Win32 的 TrackPopupMenuEx，TPM_RETURNCMD 让它直接返回选项 ID。
///   · 弹菜单前必须 SetForegroundWindow，否则点菜单外面菜单不会消失（Win32 经典坑）。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    // ---- 消息 ----
    private const int WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 1;
    private const uint WM_NULL = 0x0000;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    // ---- Shell_NotifyIcon ----
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIF_GUID = 0x00000020;

    private const uint NIIF_INFO = 0x00000001;
    private const uint NIIF_WARNING = 0x00000002;
    private const uint NIIF_ERROR = 0x00000003;

    // ---- LoadImage ----
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const uint LR_DEFAULTSIZE = 0x00000040;

    // ---- 菜单 ----
    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_CHECKED = 0x00000008;
    private const uint MF_GRAYED = 0x00000001;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;

    private const uint TRAY_ID = 1;

    /// <summary>
    /// "任务栏重建"广播消息（<c>RegisterWindowMessage("TaskbarCreated")</c>；0 = 注册失败）。
    ///
    /// ★★ 为什么必须有它（2026-10 修的一个真问题）：
    ///   Explorer（桌面 / 任务栏）重启时，**系统会把所有程序的托盘图标一次性清掉**，
    ///   而且不通知谁、也不管谁还在。不重新登记的话那枚图标就**永远回不来**了 ——
    ///   用户看到的就是"托盘图标不见了"，更糟的是软件还以为它在：
    ///   关窗时照旧"缩到托盘"，于是窗口没了、图标也没有，**再也点不开这个软件**
    ///   （"后台运行还在，但找不到它"那种感觉）。
    /// ★ Explorer 重启完成时会**广播**这个消息，收到就重新登记一遍（见 SubclassProc / ReAdd）。
    /// ★ 注册失败（极罕见）= 少了这条自愈能力，别的功能一切照旧。
    /// </summary>
    private static readonly uint TaskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

    /// <summary>
    /// 本程序托盘图标的固定标识（GUID）。
    ///
    /// ★★ 为什么要用 GUID 登记，而不是像原来那样只用 uID：
    ///   弹出菜单要"贴着图标、摆在图标**上方**"，就得先知道**图标自己**在屏幕上的矩形。
    ///   而只有用 NIF_GUID 登记过的图标，才问得到那个矩形
    ///   （Shell_NotifyIconGetRect 对"按 uID 登记"的图标一律返回 E_INVALIDARG —— 见 TryGetIconBounds）。
    ///   GUID 只是本程序自己的身份，固定一个值即可；不要与别的软件相同。
    /// ★ 万一 GUID 登记被系统拒绝（极少见），Install 会自动退回原来的 uID 方式 ——
    ///   图标照常有，只是问不到矩形（菜单定位退回"按光标位置"）。
    /// </summary>
    private static readonly Guid IconGuid = new("8F2C51A7-6D34-4E9B-B7A1-3C5E90D24F18");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public uint uTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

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

    /// <summary>Shell_NotifyIconGetRect 的入参（cbSize 必须先填对，否则调用失败）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    private delegate IntPtr SUBCLASSPROC(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, uint uIdSubclass, IntPtr dwRefData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType,
        int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIcon(IntPtr hInst, string lpszExeFileName, int nIconIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SUBCLASSPROC pfnSubclass,
        uint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SUBCLASSPROC pfnSubclass, uint uIdSubclass);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr hMenu, uint fuFlags, int x, int y,
        IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    /// <summary>
    /// 问托盘图标自己在屏幕上的矩形（物理像素）。返回 HRESULT：0 = 成功。
    /// ★ Win10 1607 起才有；本工程最低支持 17763，够用。
    /// </summary>
    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);

    // ★ 委托必须静态持有，否则被 GC 回收后系统回调进来就是野指针
    private static SUBCLASSPROC? _staticProc;

    private readonly SUBCLASSPROC _proc;
    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _hIcon = IntPtr.Zero;
    private string _tooltip = "";
    private bool _installed;
    private bool _menuOpen;

    /// <summary>这枚图标是按 GUID 登记的吗（决定还问不问得到它的屏幕矩形，见 IconGuid）。</summary>
    private bool _useGuid = true;

    public event Action? LeftClick;
    public event Action? DoubleClick;
    public event Action? MenuRequested;

    public bool IsInstalled => _installed;

    public TrayIcon()
    {
        _proc = SubclassProc;
        _staticProc = _proc;   // 保持存活
    }

    /// <summary>
    /// 装上托盘图标。<paramref name="ownerHwnd"/> 用主窗口句柄即可。
    /// 返回 false 表示失败（系统不允许或图标加载不了），调用方应能继续正常工作。
    /// </summary>
    public bool Install(IntPtr ownerHwnd, string? iconPath, string tooltip)
    {
        if (_installed || ownerHwnd == IntPtr.Zero) return false;

        _hwnd = ownerHwnd;
        _tooltip = Trim(tooltip, 127);

        _hIcon = LoadTrayIcon(iconPath);
        if (_hIcon == IntPtr.Zero) return false;

        var data = BuildData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        data.uCallbackMessage = WM_TRAYICON;

        if (!Shell_NotifyIcon(NIM_ADD, ref data))
        {
            // ★ 兜底：GUID 登记被拒绝（极少见，比如 GDI/通知区异常）→ 退回原来的 uID 方式。
            //   代价只是"问不到图标矩形"（菜单定位退回光标位置，见 TryGetIconBounds），
            //   图标本身照常有、点击照常响应 —— 绝不能让托盘整个装不上。
            _useGuid = false;
            data = BuildData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
            data.uCallbackMessage = WM_TRAYICON;

            if (!Shell_NotifyIcon(NIM_ADD, ref data))
            {
                DestroyIcon(_hIcon);
                _hIcon = IntPtr.Zero;
                return false;
            }

            Services.StartupLog.Write("托盘图标：GUID 登记被拒，已退回 uID 方式（菜单定位按光标位置）");
        }

        // 钩住主窗口消息。链式调用，WinUI 自身的消息处理不受影响。
        try
        {
            SetWindowSubclass(_hwnd, _proc, TRAY_ID, IntPtr.Zero);
        }
        catch
        {
            // 子类化失败也不回滚托盘：图标还能看到，只是点击无响应
        }

        _installed = true;
        return true;
    }

    /// <summary>
    /// 重新登记一遍托盘图标（再来一次 <c>NIM_ADD</c>）。
    ///
    /// ★ 两个地方会用到：
    ///   ① 任务栏重建的广播 —— 图标被系统清掉了，这一下把它补回来
    ///      （见 <see cref="TaskbarCreatedMessage"/>）；
    ///   ② 每次"缩到托盘"之前（见 MainWindow.HideToTray）—— 多一道自愈：
    ///      万一图标不知何时没了，这一下就补上，否则窗口藏起来、图标又不在，
    ///      用户再也没有入口把软件叫回来。
    ///
    /// ★ 图标**已经在**的时候，这次调用不会造成重复图标：系统按 uID / GUID 认，
    ///   已存在就直接返回失败（我们也不看返回值）。所以反复调是安全的。
    /// </summary>
    public void ReAdd()
    {
        if (!_installed || _hwnd == IntPtr.Zero) return;

        try
        {
            var data = BuildData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
            data.uCallbackMessage = WM_TRAYICON;

            Shell_NotifyIcon(NIM_ADD, ref data);
        }
        catch
        {
            // 补不回来也不能抛：图标不在最多是"点不到它"，不该连累别的
        }
    }

    private NOTIFYICONDATA BuildData(uint flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = TRAY_ID,
        // ★ 一律带上 GUID（见 IconGuid）：NIM_ADD / NIM_MODIFY / NIM_DELETE 三次调用
        //   必须用同一个身份，否则系统根本认不出我们在改哪一枚图标。
        //   _useGuid 只在 Install 里 GUID 登记失败时才翻成 false（退回老办法）。
        uFlags = _useGuid ? flags | NIF_GUID : flags,
        hIcon = _hIcon,
        szTip = _tooltip,
        szInfo = "",
        szInfoTitle = "",
        guidItem = _useGuid ? IconGuid : Guid.Empty,
    };

    // SM_CXSMICON / SM_CYSMICON：托盘实际要用的小图标尺寸（常见 16，高 DPI 下 20）
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    /// <summary>按优先级加载图标：指定路径 → 当前 exe 的图标 → 系统默认图标。</summary>
    private static IntPtr LoadTrayIcon(string? iconPath)
    {
        // ★ 必须按托盘小图标尺寸加载，并且 ico 里对应尺寸应为经典 BMP 帧。
        //   全 PNG 的 ico 经 LoadImage 后透明通道常会丢光，托盘上就变成一块黑方块。
        var cx = GetSystemMetrics(SM_CXSMICON);
        var cy = GetSystemMetrics(SM_CYSMICON);
        if (cx <= 0) cx = 16;
        if (cy <= 0) cy = 16;

        if (!string.IsNullOrWhiteSpace(iconPath) && System.IO.File.Exists(iconPath))
        {
            var h = LoadImage(IntPtr.Zero, iconPath!, IMAGE_ICON, cx, cy, LR_LOADFROMFILE);
            if (h != IntPtr.Zero) return h;

            h = LoadImage(IntPtr.Zero, iconPath!, IMAGE_ICON, 0, 0,
                          LR_LOADFROMFILE | LR_DEFAULTSIZE);
            if (h != IntPtr.Zero) return h;
        }

        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var h = ExtractIcon(IntPtr.Zero, exe, 0);
                // ExtractIcon 在找不到时返回 1（句柄 1 是无效的）
                if (h != IntPtr.Zero && h != (IntPtr)1) return h;
            }
        }
        catch
        {
        }

        // IDI_APPLICATION = 32512
        return LoadIcon(IntPtr.Zero, (IntPtr)32512);
    }

    public void SetTooltip(string text)
    {
        _tooltip = Trim(text, 127);
        if (!_installed) return;
        var data = BuildData(NIF_TIP);
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>弹一个气泡提示。用户在"自动导出完成"这类场景会看到。</summary>
    public void ShowBalloon(string title, string text, bool warning = false)
    {
        if (!_installed) return;

        var data = BuildData(NIF_INFO);
        data.szInfoTitle = Trim(title, 63);
        data.szInfo = Trim(text, 255);
        data.dwInfoFlags = warning ? NIIF_WARNING : NIIF_INFO;
        data.uTimeoutOrVersion = 5000;

        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>
    /// 问系统要**这枚托盘图标自己的屏幕矩形**（物理像素）。
    ///
    /// ★ 用途：弹出菜单要"贴着图标、摆在图标**上方**"，就得知道图标在哪
    ///   （见 Views/TrayMenuWindow.ShowAtCursor）。
    ///
    /// ★ 只有按 GUID 登记的图标才问得到 —— 这是 Windows 的硬性规定，
    ///   Shell_NotifyIconGetRect 对"按 uID 登记"的图标直接返回 E_INVALIDARG。
    ///   所以这里先看 <see cref="_useGuid"/>；问不到就返回 false，
    ///   调用方退回"按光标位置"定位（用户刚在图标上右键，光标本来就在图标上）。
    ///
    /// ★ 返回的矩形**可能是空的**（图标在"隐藏图标面板"里、面板刚被收起等），
    ///   所以调用方还要检查尺寸；这里已经把空矩形当成"问不到"处理掉了。
    /// ★ 失败绝不抛异常：菜单位置差点可以接受，弹不出来不可接受。
    /// </summary>
    public bool TryGetIconBounds(out Windows.Graphics.RectInt32 bounds)
    {
        bounds = default;

        if (!_installed || !_useGuid || _hwnd == IntPtr.Zero) return false;

        try
        {
            var id = new NOTIFYICONIDENTIFIER
            {
                cbSize = Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
                hWnd = _hwnd,
                uID = TRAY_ID,
                guidItem = IconGuid,
            };

            // 返回 0 = S_OK（这个 API 返回 HRESULT，不是 bool）
            if (Shell_NotifyIconGetRect(ref id, out var rect) != 0) return false;
            if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return false;

            bounds = new Windows.Graphics.RectInt32(
                rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>在鼠标位置弹出右键菜单。必须在 UI 线程调用。</summary>
    public void ShowMenu(IReadOnlyList<TrayMenuItem> items)
    {
        if (!_installed || _menuOpen || items.Count == 0) return;

        _menuOpen = true;
        var hMenu = CreatePopupMenu();

        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.IsSeparator)
                {
                    AppendMenu(hMenu, MF_SEPARATOR, 0, null);
                    continue;
                }

                var flags = MF_STRING;
                if (item.Checked) flags |= MF_CHECKED;
                if (!item.Enabled || item.Command is null) flags |= MF_GRAYED;

                AppendMenu(hMenu, flags, (uint)(i + 1), item.Text);
            }

            if (!GetCursorPos(out var point))
            {
                point = new POINT { X = 0, Y = 0 };
            }

            // 必须先把窗口提到前台，否则菜单点外面不会消失（Win32 经典坑）
            SetForegroundWindow(_hwnd);

            // TPM_RETURNCMD：直接返回选中的 ID，不会走 WM_COMMAND
            var chosen = TrackPopupMenuEx(hMenu, TPM_RIGHTBUTTON | TPM_RETURNCMD,
                                         point.X, point.Y, _hwnd, IntPtr.Zero);

            // 收起菜单后补一条空消息，避免菜单残影
            PostMessage(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (chosen > 0 && chosen <= items.Count)
            {
                var picked = items[chosen - 1];
                if (!picked.IsSeparator) picked.Command?.Invoke();
            }
        }
        catch
        {
            // 菜单弹出失败不能影响主程序
        }
        finally
        {
            DestroyMenu(hMenu);
            _menuOpen = false;
        }
    }

    private IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
                               uint uIdSubclass, IntPtr dwRefData)
    {
        // ★ 任务栏重建（Explorer 重启）→ 把图标重新登记一遍。
        //   不接这一条的话，那枚图标被系统清掉之后就再也回不来了（见 TaskbarCreatedMessage）。
        if (TaskbarCreatedMessage != 0 && uMsg == TaskbarCreatedMessage)
        {
            ReAdd();
            return IntPtr.Zero;
        }

        if (uMsg == WM_TRAYICON)
        {
            // 低 16 位才是鼠标消息，高 16 位是图标 ID
            var mouse = (int)(lParam.ToInt64() & 0xFFFF);

            switch (mouse)
            {
                case WM_LBUTTONUP:
                    LeftClick?.Invoke();
                    return IntPtr.Zero;
                case WM_LBUTTONDBLCLK:
                    DoubleClick?.Invoke();
                    return IntPtr.Zero;
                case WM_RBUTTONUP:
                case WM_CONTEXTMENU:
                    MenuRequested?.Invoke();
                    return IntPtr.Zero;
            }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private static string Trim(string? text, int max)
    {
        var value = text ?? "";
        return value.Length <= max ? value : value[..max];
    }

    public void Dispose()
    {
        if (_installed && _hwnd != IntPtr.Zero)
        {
            var data = BuildData(0);
            Shell_NotifyIcon(NIM_DELETE, ref data);

            try
            {
                RemoveWindowSubclass(_hwnd, _proc, TRAY_ID);
            }
            catch
            {
            }
        }

        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }

        _installed = false;
        _hwnd = IntPtr.Zero;
        _staticProc = null;
    }
}
