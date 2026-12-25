using System.Runtime.InteropServices;
using HensieyeQuant.Services;

namespace HensieyeQuant.Services.Native;

/// <summary>
/// C++ 原生层入口（对照 Gemini gemini_native.node）。
/// DLL 由 native/HensieyeNative 编译；未部署时仅记日志，不影响界面。
/// P/Invoke：https://learn.microsoft.com/dotnet/standard/native-interop/
/// </summary>
internal static class NativeHost
{
    private const string DllName = "HensieyeNative.dll";

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "HensieyeNative_Ping")]
    private static extern int PingNative();

    private static bool _probeDone;
    private static bool _available;

    public static bool IsAvailable
    {
        get
        {
            EnsureProbed();
            return _available;
        }
    }

    public static int Ping()
    {
        EnsureProbed();
        if (!_available) return 0;
        try
        {
            return PingNative();
        }
        catch
        {
            _available = false;
            return 0;
        }
    }

    private static void EnsureProbed()
    {
        if (_probeDone) return;
        _probeDone = true;
        try
        {
            var n = PingNative();
            _available = n != 0;
            StartupLog.Write(_available
                ? $"原生层已加载（{DllName} ping={n}）"
                : $"原生层 {DllName} 已找到但 ping 为 0");
        }
        catch (DllNotFoundException)
        {
            _available = false;
            StartupLog.Write($"原生层未部署：缺少 {DllName}（见 native/HensieyeNative）");
        }
        catch (Exception ex)
        {
            _available = false;
            StartupLog.WriteException($"原生层 {DllName} 探测失败", ex);
        }
    }
}