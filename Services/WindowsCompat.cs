using System;
using System.Collections.Generic;

namespace HensieyeQuant.Services;

/// <summary>
/// Windows 版本兼容性（2026-10 新增：按用户要求"能在各种 Windows 10 上运行"）。
///
/// ★★ 为什么要有这个文件：本软件跑在 **Windows App SDK / WinUI 3** 上，
///   而 WinUI 3 要求 **Windows 10 1809（内部版本 17763）** 或更高。
///   比它更旧的系统（1507 ~ 1803）上软件**物理上起不来** ——
///   用户看到的只会是"双击没反应"，或者一句英文的 XAML 报错。
///   所以把"最低要求"这件事集中在这里，供两处使用：
///     · <see cref="HensieyeQuant.App"/> 构造的第一件事 —— 给一句**中文**说明（见 App.xaml.cs）；
///     · <c>--smoke</c> 自检 —— 把当前系统版本打出来，发版前一眼能核对（见 RunSmokeTest）。
///   ★ 安装程序那边也有一份同样的判断（见 installerV1.0.0/src/installer.cpp 的
///     QueryWindowsVersion）：**装之前就拦住**，比装完起不来好得多。
///
/// ★ 版本号从哪来：<see cref="Environment.OSVersion"/>。.NET 5 以后它在 Windows 上
///   报的是**真实版本**（内部走 RtlGetVersion，不受程序清单里的兼容性声明影响）——
///   老 .NET Framework 那个"永远报 6.2"的坑已经不在了，这里可以直接用。
///
/// ★ 这一层**不改任何功能**，只做"版本判断 + 说人话"：
///   界面上的能力（Mica 材质、标题栏配色、窗口圆角…）本来就各自做了降级，
///   见 WindowChrome 里那几处 MicaController.IsSupported / IsCustomizationSupported。
/// </summary>
internal static class WindowsCompat
{
    /// <summary>最低支持的系统：Windows 10 1809（内部版本 17763）—— WinUI 3 的门槛。</summary>
    public const int MinBuild = 17763;

    /// <summary>
    /// 当前系统够不够跑这个软件。
    /// ★ 取不到版本号时**当作够**：宁可让软件自己去试，也不要在好系统上误拦
    ///   （真起不来时还有启动日志与安装程序那道更早的提示）。
    /// </summary>
    public static bool IsSupported
    {
        get
        {
            try
            {
                var version = Environment.OSVersion.Version;
                return version.Major >= 10 && version.Build >= MinBuild;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>
    /// 注册表里的**产品名**（例如 "Windows 10 企业版 LTSC"）。
    /// ★★ 为什么特意要读它：教室/学校那些机器上，光看内部版本号不好判断是哪一个版本 ——
    ///   LTSC 2016（14393）与 LTSC 2019（17763）之间正好就是"能不能跑"这条生死线，
    ///   而两者在界面上都写着"Windows 10 企业版 LTSC"。把产品名一起记进日志，
    ///   远程看一眼就知道该让对方升到哪一个版本。
    /// ★ 读不到返回空串（绝不抛）。
    /// </summary>
    public static string ProductName => ReadRegistry("ProductName");

    /// <summary>注册表里的"显示版本"（1809 / 21H2…）；老系统上叫 ReleaseId，两个都试。</summary>
    public static string DisplayVersion
    {
        get
        {
            var text = ReadRegistry("DisplayVersion");
            return text.Length > 0 ? text : ReadRegistry("ReleaseId");
        }
    }

    /// <summary>
    /// 当前系统的一句话描述（日志、自检、提示里都用它）。
    /// ★ 拼成"10.0.17763 · Windows 10 1809 · Windows 10 企业版 LTSC · 版本 1809"这种样子：
    ///   版本号、代号、产品名三样都有，远程排查时不用再让老师去跑 winver。
    /// </summary>
    public static string Describe
    {
        get
        {
            try
            {
                var version = Environment.OSVersion.Version;
                var parts = new List<string>
                {
                    version.Major + "." + version.Minor + "." + version.Build,
                };

                var friendly = FriendlyName(version.Build);
                if (friendly.Length > 0) parts.Add(friendly);

                var product = ProductName;
                if (product.Length > 0) parts.Add(product);

                var display = DisplayVersion;
                if (display.Length > 0 && display != friendly) parts.Add("版本 " + display);

                return string.Join(" · ", parts);
            }
            catch
            {
                return "未知";
            }
        }
    }

    /// <summary>读 HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion 下的一个值；读不到返回空串。</summary>
    private static string ReadRegistry(string name)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");

            return key?.GetValue(name) as string ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 把内部版本号翻成用户认得出来的那几个名字（1809 / 21H2 / Windows 11 24H2…）。
    /// ★ 只列**真实存在**的版本号门槛；认不出来的返回空串（宁可不说，也不瞎猜）。
    /// </summary>
    public static string FriendlyName(int build) => build switch
    {
        >= 26100 => "Windows 11 24H2",
        >= 22631 => "Windows 11 23H2",
        >= 22621 => "Windows 11 22H2",
        >= 22000 => "Windows 11 21H2",
        >= 19045 => "Windows 10 22H2",
        >= 19044 => "Windows 10 21H2",
        >= 19043 => "Windows 10 21H1",
        >= 19042 => "Windows 10 20H2",
        >= 19041 => "Windows 10 2004",
        >= 18363 => "Windows 10 1909",
        >= 18362 => "Windows 10 1903",
        >= 17763 => "Windows 10 1809",
        _ => "",
    };

    /// <summary>
    /// 系统太旧时给用户看的那段话。
    /// ★ 只写"能自己做到的那一步"（去更新系统），并把最低要求写清楚 ——
    ///   用户看到这句话时最需要的是"那我该怎么办"。
    /// </summary>
    public static string TooOldMessage =>
        "这台电脑的 Windows 版本太旧，这个软件跑不起来。\n\n"
        + "当前系统：" + Describe + "\n"
        + "最低需要：Windows 10 1809（内部版本 " + MinBuild + "）\n\n"
        + "处理办法：\n"
        + "  · 普通版 Windows 10：设置 → 更新和安全 → Windows 更新，装完重启再打开。\n"
        + "  · LTSC / LTSB 版（学校机房常见）：这类系统不会跨版本升级，\n"
        + "    需要换成 Windows 10 LTSC 2019 或更新的系统。\n\n"
        + "（如果这台电脑不方便更新，请换一台 Windows 10 1809 以上的电脑。）";
}
