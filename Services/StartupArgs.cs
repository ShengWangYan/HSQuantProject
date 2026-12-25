using System;

namespace HensieyeQuant.Services;

/// <summary>
/// 开机自启那两个开关 —— 它们**不是配置读出来的，而是命令行参数带进来的**。
///
/// 注册表的 Run 项只能登记"一条命令"，它自己没有"延迟 20 秒再执行"这种能力，
/// 也没法表达"这次启动不要弹窗口"。所以这两件事做成参数：
///
///     "…\HensieyeQuant.exe" --background --delay 20
///                            └ 静默启动        └ 延迟 20 秒才真正起步
///
/// ★ 延迟为什么放在程序里等、而不是让系统等：
///   · 注册表 Run 项没有延迟能力，Windows 的"任务计划"才有 —— 但那是另一套东西
///   · 用 cmd /c timeout & exe 这种包装会闪一个黑色控制台窗口，很难看
///   · 进程自己等的那段时间里：不建窗口、不解析 XAML 页面、不拉资源、不连服务器，
///     内存几 MB、CPU 为零 —— 正好避开开机时那阵最拥挤的时候
///
/// ★ 只认命令行，不读配置：手动双击启动（没有参数）永远按常规方式打开，
///   配置里的开关只影响"开机自启这一次启动"。
/// </summary>
public static class StartupArgs
{
    /// <summary>静默启动：开机后不弹主界面，只留托盘图标。</summary>
    public const string BackgroundFlag = "--background";

    /// <summary>延迟启动：后面跟秒数。</summary>
    public const string DelayFlag = "--delay";

    /// <summary>
    /// 仅后台更新监测：不建 WinUI 界面，软件关掉之后仍轮询服务器清单。
    /// </summary>
    public const string UpdateAgentFlag = "--update-agent";

    /// <summary>这次启动是否要静默（不弹主窗口）。</summary>
    public static bool Background { get; } = Has(BackgroundFlag);

    /// <summary>这次是否只跑更新监测进程。</summary>
    public static bool UpdateAgent { get; } = Has(UpdateAgentFlag);

    /// <summary>开机后先等多少秒再真正起步（0 = 不延迟）。</summary>
    public static int DelaySeconds { get; } = ReadSeconds(DelayFlag);

    /// <summary>命令行里有没有这个开关。</summary>
    public static bool Has(string flag)
    {
        try
        {
            foreach (var arg in Environment.GetCommandLineArgs())
            {
                if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch
        {
        }
        return false;
    }

    /// <summary>
    /// 读 "--delay 20" / "--delay=20" 里的秒数。
    /// 写成 0 ~ 600 之外的一律当 0：参数是给人手改注册表用的，写错不该让程序不启动。
    /// </summary>
    private static int ReadSeconds(string name)
    {
        try
        {
            var args = Environment.GetCommandLineArgs();

            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];

                if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length) return Clamp(args[i + 1]);
                    continue;
                }

                if (arg.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                {
                    return Clamp(arg[(name.Length + 1)..]);
                }
            }
        }
        catch
        {
        }
        return 0;
    }

    private static int Clamp(string text)
        => int.TryParse(text.Trim(), out var seconds) && seconds is > 0 and <= 600 ? seconds : 0;
}
