using System;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace HensieyeQuant;

/// <summary>
/// 程序入口 —— 自己实现，替代 WinUI 自动生成的那个 Main。
///
/// ★★ 为什么要有这个文件（2026-10 新增，起因是一次真实故障 + 开发者回校后无法现场处理）：
///   教室一体机上出现"**双击图标毫无反应，既不弹错、也没有日志**" —— 老师完全无从下手，
///   而开发者（学生）回学校之后不能再改代码、也不能坐到那台机器前面调。
///   原因很明确：WinUI 3 在**太旧 / 环境不对**的机器上，是在
///   <c>Application.Start(...)</c> 这一步就崩掉的，而那一刻 App 的构造函数还没执行 ——
///   日志没写、弹窗也没弹，用户看到的就是"什么都没发生"。
///
///   入口拿回自己手里之后，这里做的事全部**不需要开发者到场**：
///     ① **启动健康记账**（见 <see cref="Services.BootHealth"/>）：这一次启动有没有走到界面就绪；
///     ② **系统版本检查**：太旧就直接说清（晚一步连弹窗都来不及）；
///     ③ ★★ **自己救自己**：崩在界面出来之前 → 换"兼容模式"**另起一个进程再来一次**
///        （用户往往察觉不到第一次失败）；连续失败几次 → 先把一段"该怎么办"的中文提示
///        摆到用户面前，并把原因与日志**上报服务器**（远程就能看到是哪台机器、哪一步崩的）。
///
/// ★ 它就是一个标准的 WinUI 3 引导流程（InitializeComWrappers + Application.Start），
///   没有自创写法；工程里用 <c>DISABLE_XAML_GENERATED_MAIN</c> 关掉自动生成的那个，
///   由这一个顶上（见 HensieyeQuant.csproj）。
/// </summary>
public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // ★ 自检（--smoke）走一条干净的路：不去碰启动健康那套状态 ——
        //   它是"诊断工具"，跑一次自检不该改变这台机器的启动记录。
        // ★ 更新监测（--update-agent）同理：无界面后台进程，不记进启动成败。
        var smoke = Services.StartupArgs.Has("--smoke");
        var updateAgent = Services.StartupArgs.UpdateAgent;

        if (!smoke && !updateAgent) Services.BootHealth.BeginAttempt();

        // ① 最低系统要求：必须在 Application.Start **之前**判断
        //    （太旧的系统上它一初始化就崩，那时候连弹窗都来不及）
        if (!Services.WindowsCompat.IsSupported)
        {
            Services.StartupLog.Begin();
            Services.StartupLog.Write("系统太旧：" + Services.WindowsCompat.Describe
                                      + "，低于 Windows 10 1809（内部版本 "
                                      + Services.WindowsCompat.MinBuild + "），本程序无法运行");

            // 记成"正常收场"：别把它算进崩溃计数（否则会再叠一段"我重试过了"的提示），
            // 但**照样上报一次**，服务器上就知道这台机器是被系统版本挡住的。
            if (!smoke && !updateAgent) Services.BootHealth.MarkUnsupported();

            if (!updateAgent)
                Services.StartupLog.ShowMessage(Services.WindowsCompat.TooOldMessage);
            return;
        }

        // ② 连续失败过：先把"我已经自动重试过了、你可以这样办"摆给用户看。
        //    放在启动**之前**弹 —— 万一这一次又崩，他至少已经看到该怎么办了。
        if (!smoke && !updateAgent && Services.BootHealth.ShouldWarn)
        {
            Services.StartupLog.ShowMessage(Services.BootHealth.GuidanceText, error: false);
        }

        try
        {
            // 日志最先立起来：从这里往后，任何异常都会在
            // %LOCALAPPDATA%\HensieyeQuant\startup.log 里留下痕迹
            Services.StartupLog.Begin();
            Services.StartupLog.Write("入口 Main：开始（参数：" + string.Join(" ", args) + "）");
            Services.StartupLog.Write("入口 Main：系统 " + Services.WindowsCompat.Describe
                                      + (Services.BootHealth.SafeMode ? "｜兼容模式" : ""));

            // ★ 更新监测进程：不进 WinUI，软件关掉之后仍轮询 latest.json。
            //   必须在 Application.Start 之前分支，否则会白白拖起一整套界面。
            if (Services.StartupArgs.UpdateAgent)
            {
                if (Services.StartupArgs.DelaySeconds > 0)
                {
                    Services.StartupLog.Write("更新监测：延迟 "
                        + Services.StartupArgs.DelaySeconds + " 秒");
                    try { System.Threading.Thread.Sleep(
                        System.TimeSpan.FromSeconds(Services.StartupArgs.DelaySeconds)); }
                    catch { }
                }

                Services.UpdateAgent.Run();
                return;
            }

            WinRT.ComWrappersSupport.InitializeComWrappers();

            // ★ 参数不要起名 "_"：那会与下面那句 `_ = new App();`（丢弃式赋值）撞名，
            //   编译器会当成"给参数赋值"而报类型错（CS0029）——踩过一次，记在这里。
            Application.Start(callbackParams =>
            {
                // XAML 与我们的 await 都靠这个同步上下文回到 UI 线程
                var context = new DispatcherQueueSynchronizationContext(
                    DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);

                _ = new App();
            });

            Services.StartupLog.Write("入口 Main：消息循环结束，正常退出");
        }
        catch (Exception ex)
        {
            // ③ ★★ 自己救自己：崩在界面出来之前 → 换兼容模式**另起一个进程**再来一次。
            //    用户看到的是"窗口终于出来了"，第一次失败他多半察觉不到。
            if (!smoke && Services.BootHealth.CanAutoRetry && Services.BootHealth.RelaunchInSafeMode())
            {
                // 先把自己拉起来（用户在等窗口），再慢慢上报 ——
                // 上报要等网络，不该让"重启"跟着一起等。
                Services.BootHealth.ReportFailure("启动失败（界面未出现），已换兼容模式重试", ex, wait: true);
                Environment.Exit(0);
            }

            // 已经退无可退（连兼容模式都崩过）：把原因弹出来 + 上报 + 写 crash.log
            if (!smoke) Services.BootHealth.ReportFailure("启动失败（界面未出现）", ex, wait: true);

            Services.StartupLog.ShowFatal("程序启动失败（还没到主界面）", ex);
        }
    }
}
