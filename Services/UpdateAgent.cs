using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace HensieyeQuant.Services;

/// <summary>
/// 软件完全退出后仍留在系统里的更新监测进程（同 exe + <c>--update-agent</c>）。
///
/// ★ 与主程序单实例互斥体分开：主界面关掉之后这个进程继续跑，
///   主界面再打开时也不抢 <see cref="SingleInstance"/>。
/// ★ 空闲时不占托盘；发现新版本才挂图标并气泡提示，点一下打开主程序。
/// </summary>
public static class UpdateAgent
{
    public const string MutexName = @"Local\HensieyeQuantOpen.UpdateAgent";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "HensieyeQuantOpenUpdate";

    private const uint WM_TIMER = 0x0113;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 40;
    private const uint WM_CHECK_DONE = WM_APP + 41;
    private const uint WM_SHOW_BALLOON = WM_APP + 42;

    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int NIN_BALLOONUSERCLICK = 0x405;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIF_GUID = 0x00000020;
    private const uint NIIF_INFO = 0x00000001;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const uint LR_DEFAULTSIZE = 0x00000040;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;

    private const uint TIMER_ID = 1;
    private const uint TRAY_ID = 42;

    /// <summary>与主程序托盘 GUID 不同，避免同机两枚图标抢身份。</summary>
    private static readonly Guid IconGuid = new("A1B2C3D4-E5F6-4789-A012-3456789ABCDE");

    private static readonly TimeSpan OkWait = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan FailWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(8);

    private static Mutex? _mutex;
    private static IntPtr _hwnd;
    private static IntPtr _hIcon;
    private static bool _trayInstalled;
    private static string? _pendingVersion;
    private static string? _pendingNotes;
    private static string _tooltip = "Hensieye Quant";
    private static WndProc? _wndProcKeepAlive;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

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
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(ref WNDCLASS lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hWnd, IntPtr uIDEvent);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType,
        int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIcon(IntPtr hInst, string lpszExeFileName, int nIconIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y,
        IntPtr hWnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, uint wParam, uint lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    /// <summary>当前是否已有更新监测进程。</summary>
    public static bool IsRunning()
    {
        try
        {
            using var existing = Mutex.OpenExisting(MutexName);
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 若尚未运行则拉起本机同目录 exe 的 <c>--update-agent</c>，并写入开机 Run 项。
    /// 主程序退出前、启动就绪后都应调用。
    /// </summary>
    public static void EnsureRunning()
    {
        try { RegisterAutoStart(); } catch { }

        if (IsRunning()) return;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = StartupArgs.UpdateAgentFlag,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            });
            StartupLog.Write("更新监测：已拉起后台进程");
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("更新监测：拉起失败", ex);
        }
    }

    /// <summary>登记 / 刷新开机自启（仅更新监测，不弹主界面）。</summary>
    public static void RegisterAutoStart()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return;

        var command = "\"" + exe + "\" " + StartupArgs.UpdateAgentFlag
                      + " " + StartupArgs.DelayFlag + " 25";

        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
        key?.SetValue(RunValueName, command, RegistryValueKind.String);
    }

    /// <summary>取消开机自启里的更新监测项。</summary>
    public static void UnregisterAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key?.GetValue(RunValueName) is not null)
                key.DeleteValue(RunValueName, false);
        }
        catch
        {
        }
    }

    /// <summary>阻塞运行消息循环（仅由 Program 在 <c>--update-agent</c> 分支调用）。</summary>
    public static void Run()
    {
        StartupLog.Begin();
        StartupLog.Write("更新监测：进程启动");

        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out var created);
            if (!created)
            {
                StartupLog.Write("更新监测：已有实例，本进程退出");
                _mutex.Dispose();
                _mutex = null;
                return;
            }
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("更新监测：拿互斥体失败", ex);
            return;
        }

        try { RegisterAutoStart(); } catch { }

        _wndProcKeepAlive = WindowProc;
        var className = "HensieyeQuant.UpdateAgent.MsgWnd";
        var wc = new WNDCLASS
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcKeepAlive),
            hInstance = GetModuleHandle(null),
            lpszClassName = className,
        };

        if (RegisterClass(ref wc) == 0 && Marshal.GetLastWin32Error() != 1410)
        {
            StartupLog.Write("更新监测：RegisterClass 失败 " + Marshal.GetLastWin32Error());
            return;
        }

        // HWND_MESSAGE = -3：纯消息窗口，不出现在任务栏
        _hwnd = CreateWindowEx(0, className, "HensieyeQuant Update Agent", 0,
            0, 0, 0, 0, (IntPtr)(-3), IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            StartupLog.Write("更新监测：CreateWindowEx 失败");
            return;
        }

        ScheduleNext(FirstWait);
        StartupLog.Write("更新监测：消息循环开始");

        while (GetMessage(out var msg, IntPtr.Zero, 0, 0))
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        CleanupTray();
        try { _mutex?.ReleaseMutex(); } catch { }
        try { _mutex?.Dispose(); } catch { }
        _mutex = null;
        StartupLog.Write("更新监测：进程结束");
    }

    private static void ScheduleNext(TimeSpan delay)
    {
        if (_hwnd == IntPtr.Zero) return;
        var ms = (uint)Math.Clamp(delay.TotalMilliseconds, 1000, int.MaxValue);
        KillTimer(_hwnd, (IntPtr)TIMER_ID);
        SetTimer(_hwnd, (IntPtr)TIMER_ID, ms, IntPtr.Zero);
    }

    private static IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TIMER && wParam == (IntPtr)TIMER_ID)
        {
            KillTimer(hWnd, (IntPtr)TIMER_ID);
            _ = Task.Run(CheckOnceAsync);
            return IntPtr.Zero;
        }

        if (msg == WM_CHECK_DONE)
        {
            var code = wParam.ToInt32();
            ScheduleNext(code == 2 ? FailWait : OkWait);
            return IntPtr.Zero;
        }

        if (msg == WM_SHOW_BALLOON)
        {
            var version = _pendingVersion;
            if (!string.IsNullOrWhiteSpace(version))
                NotifyUpdate(version!, _pendingNotes ?? "");
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYICON)
        {
            var mouse = lParam.ToInt32();
            if (mouse is WM_LBUTTONUP or WM_LBUTTONDBLCLK or NIN_BALLOONUSERCLICK)
                OpenMainApp();
            else if (mouse == WM_RBUTTONUP)
                ShowTrayMenu();
            return IntPtr.Zero;
        }

        if (msg == WM_DESTROY)
        {
            CleanupTray();
            return IntPtr.Zero;
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static async Task CheckOnceAsync()
    {
        var code = 0;
        try
        {
            // 主程序在跑时由主程序自己提示；这里只安静等待下一轮
            if (IsMainAppRunning())
            {
                code = 0;
                return;
            }

            var result = await UpdateService.CheckDetailedAsync().ConfigureAwait(false);
            if (result.Failed)
            {
                code = 2;
                return;
            }

            if (result.Info is null)
            {
                code = 0;
                return;
            }

            code = 1;
            var info = result.Info;
            if (string.Equals(_pendingVersion, info.Version, StringComparison.OrdinalIgnoreCase)
                && _trayInstalled)
            {
                return;
            }

            _pendingVersion = info.Version;
            _pendingNotes = info.Notes ?? "";
            _tooltip = "Hensieye Quant · " + info.Version;

            if (_hwnd != IntPtr.Zero)
                PostMessage(_hwnd, WM_SHOW_BALLOON, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            code = 2;
        }
        finally
        {
            if (_hwnd != IntPtr.Zero)
                PostMessage(_hwnd, WM_CHECK_DONE, (IntPtr)code, IntPtr.Zero);
        }
    }

    private static void NotifyUpdate(string version, string notes)
    {
        try
        {
            EnsureTray();
            if (!_trayInstalled) return;

            var data = BuildData(NIF_INFO | NIF_TIP);
            data.szInfoTitle = Trim("发现新版本", 63);
            data.szInfo = Trim(version + (string.IsNullOrWhiteSpace(notes) ? "" : "\n" + notes), 255);
            data.dwInfoFlags = NIIF_INFO;
            data.uTimeoutOrVersion = 10000;
            Shell_NotifyIcon(NIM_MODIFY, ref data);
            StartupLog.Write("更新监测：已提示 " + version);
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("更新监测：气泡失败", ex);
        }
    }

    private static void EnsureTray()
    {
        if (_trayInstalled || _hwnd == IntPtr.Zero) return;

        if (_hIcon == IntPtr.Zero)
            _hIcon = LoadTrayIcon();

        var data = BuildData(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_GUID);
        if (!Shell_NotifyIcon(NIM_ADD, ref data))
        {
            data = BuildData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
            if (!Shell_NotifyIcon(NIM_ADD, ref data)) return;
        }

        _trayInstalled = true;
    }

    private static void CleanupTray()
    {
        if (_trayInstalled && _hwnd != IntPtr.Zero)
        {
            var data = BuildData(NIF_MESSAGE | NIF_GUID);
            Shell_NotifyIcon(NIM_DELETE, ref data);
            data = BuildData(NIF_MESSAGE);
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _trayInstalled = false;
        }

        if (_hIcon != IntPtr.Zero)
        {
            try { DestroyIcon(_hIcon); } catch { }
            _hIcon = IntPtr.Zero;
        }
    }

    private static NOTIFYICONDATA BuildData(uint flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = TRAY_ID,
        uFlags = flags,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _hIcon,
        szTip = Trim(_tooltip, 127),
        szInfo = "",
        szInfoTitle = "",
        guidItem = IconGuid,
    };

    private static IntPtr LoadTrayIcon()
    {
        try
        {
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "assets", "Q.ico"),
                Path.Combine(AppContext.BaseDirectory, "Q.ico"),
            };
            foreach (var path in candidates)
            {
                if (!File.Exists(path)) continue;
                var h = LoadImage(IntPtr.Zero, path, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE);
                if (h != IntPtr.Zero) return h;
            }

            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
            {
                var h = ExtractIcon(IntPtr.Zero, exe, 0);
                if (h != IntPtr.Zero) return h;
            }
        }
        catch
        {
        }

        return LoadIcon(IntPtr.Zero, (IntPtr)32512);
    }

    private static void ShowTrayMenu()
    {
        if (!_trayInstalled || _hwnd == IntPtr.Zero) return;

        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            AppendMenu(menu, MF_STRING, 1, "打开软件");
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            AppendMenu(menu, MF_STRING, 2, "退出监测");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            var cmd = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessage(_hwnd, 0u, 0u, 0u);

            if (cmd == 1) OpenMainApp();
            else if (cmd == 2) Quit();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static void OpenMainApp()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            });
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("更新监测：打开主程序失败", ex);
        }
    }

    private static void Quit()
    {
        UnregisterAutoStart();
        CleanupTray();
        PostQuitMessage(0);
    }

    private static bool IsMainAppRunning()
    {
        try
        {
            using var existing = Mutex.OpenExisting(SingleInstance.MutexNameForAgent);
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string Trim(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..max];
    }
}
