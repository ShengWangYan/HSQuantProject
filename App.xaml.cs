using System;
using System.IO;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HensieyeQuant;

/// <summary>
/// 应用入口。这里同时是**登录门禁**：
///   · 本机有有效登录记录 → 直接进主窗口，并在后台校验会话
///   · 没有 / 会话失效 / 被踢下线 / 用户主动退出 → 回到账号窗口
///
/// ★ 门禁刻意放在这一层而不是主窗口里：主窗口一创建就会装托盘图标、
///   起自动导出定时器；如果没有登录就把它建起来，会出现"没登录却在
///   后台往服务器写数据"这种说不清的状态。
/// </summary>
public partial class App : Application
{
    /// <summary>周报定时生成（应用级，页面没打开也会到点生成）。</summary>
    private Services.ReportScheduler? _reportScheduler;

    /// <summary>
    /// 那**唯一**的顶层窗口。登录 / 选面板 / 主界面都是它里面的层，
    /// 所以它从启动到退出一直存在、从未被重建 —— 窗口位置因此全程不变。
    /// </summary>
    private MainWindow? _main;

    /// <summary>设置页切换主题时要立刻套用到整个窗口，所以需要拿到它。</summary>
    public static MainWindow? Main => (Current as App)?._main;
    private DispatcherQueue? _ui;

    public App()
    {
        // ★ 第一件事就是把日志立起来：从这里往后，任何异常都会在
        //   %LOCALAPPDATA%\HensieyeQuant\startup.log 里留下痕迹。
        //   "双击没反应"最麻烦的就是"窗口还没出来就死了、磁盘上什么都没有"，
        //   用户说不清、远程也没法查（这个日志就是为此存在的）。
        Services.StartupLog.Begin();
        Services.StartupLog.Write("App 构造：开始（准备加载 App.xaml）");

        // ★★ 最低系统要求（2026-10）：这道判断已经挪到**程序入口**里了
        //    （见 Program.cs 的 Main）：WinUI 3 在太旧的系统上是在 Application.Start
        //    那一步就崩的，连 App 的构造函数都跑不到 —— 放在这里已经来不及弹窗了。
        //    安装程序那边还有更早的一道（installerV1.0.0/src/installer.cpp）。

        try
        {
            InitializeComponent();
        }
        catch (Exception ex)
        {
            // ★ App.xaml 里的资源（主题词条、Brand.xaml 等）加载失败时，
            //   连窗口都建不出来 —— 用户看到的就是"双击没反应"。
            //   这里必须让原因**看得见**（弹窗 + 日志路径），不能静默退出。
            Services.StartupLog.ShowFatal("加载界面资源（App.xaml）失败", ex);
            throw;
        }

        Services.StartupLog.Write("App 构造：App.xaml 已加载");

        // 兜底：任何未捕获异常都记到文件里，方便用户直接把日志发过来定位问题，
        // 而不是只看到"程序闪退"。
        UnhandledException += (_, e) =>
        {
            Services.StartupLog.WriteException("WinUI UnhandledException", e.Exception);
            e.Handled = true;
        };

        // ★ 导出目录：软件**一打开就保证它在**（%USERPROFILE%\HSQsheets）。
        //   这一步刻意做成**同步**的：它只是 Directory.CreateDirectory，极快；
        //   而"打开软件，文件夹就在"是个明确承诺，不能等后台任务排到才建。
        Services.ExportFolder.CreateOnly();

        // ★ 换图标 + 固定到资源管理器侧边栏丢到后台：这两步要走 Shell COM，
        //   可能几百毫秒，不该拖着启动走（详见 ExportFolder 的说明）。
        _ = System.Threading.Tasks.Task.Run(() => Services.ExportFolder.Ensure());

        // ★ 周报的定时生成：**应用级**调度器 —— 老师不会整天开着表格页，
        //   放在页面里的话"每天定时生成"就形同虚设（详见 ReportScheduler）。
        //   ★★ 兼容模式（见 Services/BootHealth）里不启动它：
        //      上一次启动就是崩的，这一次先把"能开起来"放在第一位 ——
        //      少一个后台定时任务不影响任何界面上的功能。
        if (Services.BootHealth.SafeMode)
        {
            Services.StartupLog.Write("兼容模式：不启动周报定时调度");
        }
        else
        {
            try
            {
                _reportScheduler = new Services.ReportScheduler(Core.AppState.Current);
                _reportScheduler.Start();
            }
            catch (Exception ex)
            {
                // 调度器起不来只是少了后台生成，打开表格页照样会生成
                Services.StartupLog.WriteException("周报调度器启动失败（不影响使用）", ex);
            }
        }

        Services.StartupLog.Write("App 构造：结束");
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Services.StartupLog.Write("OnLaunched：开始");

        // ★ 诊断开关：带 --smoke 启动时只把每个页面构造一遍、写结果文件、立刻退出。
        //   用途：XAML 里写错类型会让某个页面构造失败，界面上的表现只是
        //   "点了按钮没反应 / 这个页面打不开"，光看日志很难定位是哪个页面。
        //   有了它就能一条命令问出"到底哪个页面炸、炸在哪"。
        // ★ 更新模式：本进程是**新版**，被旧版叫起来"把安装目录换成自己"。
        //   这条必须排在最前面 —— 它不建窗口、不走登录门禁、不读配置，
        //   干完（替换目录 + 启动新版 + 写 update.log）就自己退出。
        if (Services.UpdateApplier.IsApplyUpdate())
        {
            // ★★ 这一趟的目标就是"把更新装上、然后退出"，本来就不会去建界面 ——
            //    所以要把启动记录退回原样，别让"这一次没走到界面"被当成崩溃
            //    （见 BootHealth.MarkNotAFailure 的长说明）。
            Services.BootHealth.MarkNotAFailure();

            await Services.UpdateApplier.RunAsync();
            return;
        }

        if (IsSmokeTest()) { RunSmokeTest(); return; }

        // ★ 单实例：已经有一个在跑，就把那一个的窗口叫出来，本进程安静退出。
        //   （更新要替换安装目录，多开会占用文件、导致更新失败 —— 见 SingleInstance 的说明。）
        //
        // ★★ 但"叫不醒"的时候**绝不能静默退出**：
        //    如果已经跑着的那个实例卡死了 / 托盘没装好 / 界面坏了，它收不到信号也回不来，
        //    而这里要是自己退了，用户看到的就是"点图标毫无反应"，
        //    并且**从这一刻起这台电脑上再也打不开这个软件**（每次都被那个隐形实例挡回去）。
        //    所以改成：先叫，2.5 秒内得到回应才退出；没回应就自己正常启动起来。
        if (!Services.SingleInstance.Claim())
        {
            Services.StartupLog.Write("单实例：已有一个实例在跑，尝试把它叫出来");

            if (Services.SingleInstance.HandOverToFirst())
            {
                Services.StartupLog.Write("单实例：对方已响应（窗口已显示），本进程退出");

                // ★★ 关键的一行（2026-10-15 修，起因是一次真实故障）：
                //    本进程是"界面出来之前就正常收场"的，必须把启动记录退回原样 ——
                //    否则下一次启动会以为"上一次是崩的"，连续几次（＝用户多双击几次图标）
                //    就掉进兼容模式，并且再也出不来：表现为**关窗不再缩到托盘**、
                //    窗口顶部**多出一套系统标题栏按钮**（见 BootHealth.MarkNotAFailure）。
                Services.BootHealth.MarkNotAFailure();

                try { Exit(); } catch { }
                return;
            }

            Services.StartupLog.Write("单实例：对方没有回应（可能卡死 / 界面异常），本进程改为正常启动");
        }

        try
        {
            // ★ 延迟启动（开机自启命令里带了 --delay N 时才有这一步）。
            //   先把这几行放最前面：等待期间不建窗口、不解析 XAML 页面、不拉资源、不连服务器，
            //   进程只是睡着（内存几 MB、CPU 为零）—— 正好避开开机后那阵
            //   各程序一起抢磁盘、抢 CPU 的拥挤期，这就是"避免开机卡顿"的全部含义。
            //
            //   ★ 等待是异步的：进度条式的"卡死"不存在，消息循环照常转，
            //     延迟期间系统也会把这个进程当成"还没开始干活"。
            var delay = Services.StartupArgs.DelaySeconds;
            if (delay > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(delay));
            }

            // 加载动图来自服务器（登录用 assets\loginload.gif，登录后用 assets\softwareload.gif）：
            // 启动就在后台拉一遍并缓存到本机，界面用到时直接读缓存 ——
            // 所以软件里所有"加载中"显示的始终是服务器上那一张。
            _ = Services.LoadingAssets.PrepareAsync();

            // 软件加载时正中间那张大图（black-rainbow-cat.gif）也一并拉：
            // 拉不到就用随程序自带的那张，所以这条不阻塞任何界面。
            _ = Services.LoadingAssets.PrepareSplashAsync();

            // 加减分通知窗左侧那张动图（Flirting-Dog.gif）同理：
            // 提前拉到本机缓存，通知弹出时才不会等图。
            _ = Services.LoadingAssets.PrepareNoticeAsync();

            // ★ 界面语言：先把词条表读进来，再去建窗口 ——
            //   窗口和页面里的文案都是**构造时**取词的（见 Services/Loc）。
            Services.Loc.SetLanguage(AppState.Current.Settings.Language);

            // 会话被服务端判失效（被踢下线、改密后旧令牌作废、令牌过期刷不回来）
            AppState.Current.Auth.SignedOut += OnSignedOut;

            // ★ 全程只建**一个**窗口：它内部按登录状态自己选显示哪一层
            //   （没登录 → 登录层；已登录 → 选面板 / 主界面）。
            //   于是"打开软件 → 登录 → 管理界面"这一步不再有窗口的新建与销毁，
            //   界面永远待在桌面上同一个位置，尺寸也不会变。
            var main = EnsureMainWindow();

            // 单实例的"被叫醒"通道：用户再点一次图标 → 把已有窗口显示出来
            Services.SingleInstance.Listen(main.DispatcherQueue, main.ShowMainWindow);

            // 上次更新留下的暂存目录与旧备份：现在才删得掉（更新器已经退出），放后台做
            _ = Task.Run(Services.UpdateService.CleanupAfterUpdate);

            // ★ 更新协调：稍后提醒、后台下载；真正换文件前由这里收尾退出。
            try
            {
                Services.UpdateCoordinator.Load();
                Services.UpdateCoordinator.RequestExitForUpdate = () =>
                {
                    try { Views.UpdateWindow.CloseIfOpen(); } catch { }
                    try { Main?.TrayExit(); } catch { }
                };
            }
            catch
            {
            }

            // ★ 更新检查：启动后等一下再查（不和启动抢资源），之后每 6 小时一次。
            //   发现新版本只**弹提示**，装不装由用户点 —— 绝不偷偷更新。
            _ = CheckUpdatesAsync(main.DispatcherQueue);

            // ★ 后台更新监测：保证即使稍后彻底退出，仍有独立进程继续盯清单。
            try { Services.UpdateAgent.EnsureRunning(); } catch { }

            // ★ 服务器公告：启动后拉一次，之后每 30 分钟一次。
            //   内容就是服务器 public/notice.json —— 改那个文件即生效，
            //   不用重启 Python 应用，也不用给用户发新安装包。
            _ = CheckNoticesAsync(main.DispatcherQueue);

            Services.StartupLog.Write("OnLaunched：界面已就绪，启动完成");

            // ★ 运行环境快照：单独一个文件上报（服务器上文件名带 env），**每天一份**。
            //   放到后台线程：它最多等十几秒网络，绝不能让界面卡住。
            _ = Task.Run(Services.LogUploader.ReportEnvironmentOnceADay);
        }
        catch (Exception ex)
        {
            // ★ 走到这里 = 窗口没能正常建起来（XAML 出错、资源缺失、系统组件被拦……）。
            //   绝不能只记一行日志就让进程无声地活着 —— 那正是用户说的"双击没反应"。

            // ★★ 自己救自己（见 Services/BootHealth）：换兼容模式**另起一个进程**再试一次。
            //    这一类失败（窗口都没建出来）恰恰是兼容模式最可能救回来的：
            //    自绘顶部条、托盘图标、桌面悬浮栏这些"锦上添花"的东西在兼容模式里都不做了。
            if (Services.BootHealth.CanAutoRetry && Services.BootHealth.RelaunchInSafeMode())
            {
                Services.BootHealth.ReportFailure("界面初始化失败（窗口没建起来），已换兼容模式重试",
                                                  ex, wait: true);
                try { Exit(); } catch { }
                return;
            }

            // 已经退无可退：把原因和日志路径弹给用户看，然后退出（别留一个没有界面的幽灵进程）
            Services.BootHealth.ReportFailure("界面初始化失败（窗口没建起来）", ex, wait: true);
            Services.StartupLog.ShowFatal("创建主窗口 / 初始化界面失败", ex);
            try { Exit(); } catch { }
        }
    }

    // ============================================================
    //  页面构造自检（--smoke）
    // ------------------------------------------------------------
    //  结果写到 %TEMP%\hensieye_smoke.txt，控制台也会打一份（从命令行启动时能看到）。
    //  每行形如：
    //     OK   ClassQuantPage
    //     FAIL DailyViewPage : InvalidCastException : Unable to cast object of type ...
    // ============================================================
    // 命令行参数统一由 Services\StartupArgs.cs 解析（开机自启带进来的 --background / --delay
    // 也在那里），这里只留一层语义包装 —— 免得"哪个开关在哪解析"散成两处、日后改一处忘一处。
    /// <summary>
    /// 后台的更新检查：启动 20 秒后查一次；没查到新版本就每 6 小时一次；
    /// 而"这一次没查成"（断网 / 404 / 清单还没传好）则 10 秒后就重试。
    ///
    /// ★ 两条等待时间差别这么大的原因：两者的含义不同。
    ///     "确实没有新版本"是正常结论 —— 平均每天查几次就够了，不必频繁打扰服务器；
    ///     "失败"只是这一下没通 —— 服务器那边一修好（把 zip 与 latest.json 传对位置），
    ///     用户不用重启软件、10 秒内就会看到更新提示。
    ///   一次失败只是一个几百字节的 JSON 请求，重试再密也没有负担。
    ///
    /// ★ 一个版本只提示一次：查到新版本就弹右下角提示然后**结束循环** ——
    ///   用户点"稍后"是明确表态，本次运行不该再被同一个版本打扰，下次启动再说。
    ///   （要立刻再查一次，托盘右键菜单和设置页都有"检查更新"。）
    /// </summary>
    private static async Task CheckUpdatesAsync(DispatcherQueue? queue)
    {
        try
        {
            // 让登录、读表、拉图这些先跑完，别和启动抢那几秒钟
            await Task.Delay(TimeSpan.FromSeconds(20));

            while (true)
            {
                var result = await Services.UpdateService.CheckDetailedAsync();

                if (result.Info is not null)
                {
                    var info = result.Info;
                    Services.UpdateCoordinator.Remember(info);
                    if (Services.UpdateCoordinator.ShouldAutoPrompt(info))
                    {
                        queue?.TryEnqueue(() => Views.UpdateWindow.Prompt(info));
                    }
                    return;
                }

                await Task.Delay(result.Failed
                    ? TimeSpan.FromSeconds(10)     // 这次没查成：10 秒后再试
                    : TimeSpan.FromHours(6));      // 确实没有新版本：安静等 6 小时
            }
        }
        catch
        {
        }
    }

    /// <summary>在线时的公告轮询间隔：10 秒 —— 对使用者来说就是"实时"。</summary>
    private static readonly TimeSpan NoticePollInterval = TimeSpan.FromSeconds(10);

    /// <summary>拉不到时的退避间隔：断网时没必要每 10 秒戳一次。</summary>
    private static readonly TimeSpan NoticeOfflineInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 轮询服务器公告并弹提示（内容见服务器上的 public/notice.json）。
    ///
    /// ★「实时」是怎么做到的：**短轮询** —— 软件开着的时候每 10 秒问一次
    ///   "有没有新通知"。服务器上改完那个 json，最迟 10 秒后在线用户的
    ///   屏幕右下角就会弹出来：**不用重启软件，也不用重新发安装包**。
    ///
    /// ★ 为什么不做真·长连接（SSE / WebSocket / 长轮询）：
    ///   这套部署跑在共享主机的 LiteSpeed + Passenger 上，**每个挂起的连接
    ///   都占着一个工作进程**。几十个客户端挂在那儿就能把进程池占满，
    ///   表现是全站 503 —— 为一个公告把整站搞挂，不值。
    ///   而短轮询每次只是读一个几百字节的文件，10 秒一次的开销可以忽略。
    ///
    /// ★ 断网时退到 1 分钟一轮：没网的时候每 10 秒戳一次毫无意义；
    ///   恢复联网后最多 1 分钟就会把攒下的通知补上。
    ///
    /// ★ 已经弹过的公告不会再弹（本机记着 id，见 Services/NoticeService），
    ///   所以这个循环可以放心一直转。
    /// ★ 拉不到一律安静跳过 —— 公告是"锦上添花"，绝不能因为它让软件显得有问题。
    /// </summary>
    private static async Task CheckNoticesAsync(DispatcherQueue? queue)
    {
        // 第一次只等 5 秒：用户刚打开软件、还没开始做事，这时候弹公告最合适；
        // 但也不能立刻拉 —— 启动那几秒在读表、拉图、建窗口，别去抢。
        var wait = TimeSpan.FromSeconds(5);

        while (true)
        {
            try
            {
                await Task.Delay(wait).ConfigureAwait(false);

                var (notices, ok) = await Services.NoticeService.FetchPendingAsync().ConfigureAwait(false);

                if (notices.Count > 0)
                {
                    queue?.TryEnqueue(() =>
                    {
                        // ★ 真的显示出来了才算"看过了"：主窗口还没建好时不标记，
                        //   下一轮（十来秒后）还会再试一次，通知不会丢。
                        if (App.Main?.ShowNotice(notices) == true)
                        {
                            Services.NoticeService.MarkSeen(notices.ConvertAll(notice => notice.Id));
                        }
                    });
                }

                wait = ok ? NoticePollInterval : NoticeOfflineInterval;
            }
            catch
            {
                // 单轮出错（比如窗口已经关了）不该让整个循环停下来
                wait = NoticeOfflineInterval;
            }
        }
    }

    private static bool IsSmokeTest() => Services.StartupArgs.Has("--smoke");

    private static void RunSmokeTest()
    {
        var report = new System.Text.StringBuilder();
        report.AppendLine("Hensieye 页面构造自检  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        report.AppendLine(new string('-', 60));

        // 开机自启登记进注册表的那条命令长什么样（这里按"静默 + 延迟 15 秒"举例）。
        // 想核对注册表里到底写了什么，不必去开注册表编辑器 —— 跑一次 --smoke 就能看到。
        report.AppendLine("开机自启命令样例 → [" + Services.AutoStart.BuildCommand(true, 15) + "]");

        // ★ 当前系统版本（2026-10 新增）：软件的最低要求是 Windows 10 1809（17763）。
        //   把这一行打出来，发版前/出问题时一眼就能核对"这台机器够不够"，
        //   不必再去跑 winver 或者看日志里的零散信息。
        report.AppendLine("OK   系统 " + Services.WindowsCompat.Describe
                          + (Services.WindowsCompat.IsSupported
                              ? "  ≥ " + Services.WindowsCompat.MinBuild + "（满足最低要求）"
                              : "  < " + Services.WindowsCompat.MinBuild + "（太旧！本程序无法运行）"));

        // ★ 启动健康 / 兼容模式（2026-10 新增）：这台机器是不是"要兼容模式才起得来"、
        //   上一次启动有没有走到界面 —— 远程排查"打不开"时，这一行往往是答案。
        report.AppendLine("OK   启动健康 " + Services.BootHealth.DescribeState());

        report.AppendLine(new string('-', 60));

        // ★ 先把词条表装上再往下做检查。
        //   语言本来是在 OnLaunched 里稍后才设的，而 --smoke 在这之前就退出了 ——
        //   不先装表，取词只会把 key 原样吐出来（版权那两行会打成 [legal.rights]），
        //   自检就白做了：看着像"少了词条"，其实只是还没装。
        try { Services.Loc.SetLanguage(AppState.Current.Settings.Language); } catch { }

        // ★ 文本格式自检：把"拼出来的显示文字"直接打出来。
        //   这样"界面上的字看起来不对"时，能立刻分清是**代码拼错了**还是
        //   **字体/编码/版本**的问题 —— 不用对着截图猜。
        try
        {
            // 服务端实际给的是每日存档文件名那种写法（20261002），
            // 所以这里把几种可能的写法都过一遍 —— 只要有一种没被认出来就会露在报告里。
            foreach (var raw in new[] { "20261002", "2026-10-02", "2026/10/2", "2026.10.2" })
            {
                var sample = new Core.DailySummary { Date = raw };
                report.AppendLine("格式自检 [" + raw + "] → [日期　　" + sample.DateText + "]");
            }

            // 加减分汇总：多次加分合成一句"加 x 分"，负分同理
            foreach (var raw in new[] { "日常 +1、日常 +1、纪律 -2", "日常 +1、日常 +1",
                                        "纪律 -2、纪律 -1", "日常 +1、纪律 -1" })
            {
                report.AppendLine("格式自检 加减分 [" + raw + "] → ["
                                  + Core.MessageItem.Summarize(raw, 0) + "]");
            }

            // 学生首页底部那两行版权 / 法律信息：文案在 4 个语言包里，
            // 这里打一遍 —— 缺键或占位符写错立刻能看到，不用去界面上截图数空格。
            report.AppendLine("版权自检 → [" + Services.Legal.RightsText + "]");
            report.AppendLine("版权自检 → [" + Services.Legal.NoteText + "]");

            // ★ 拼音自检：记分面板下方那排 A–Z 靠它把学生分组 ——
            //   这里把几个姓氏直接打出来（含英文名与"分不出组"的情况），
            //   库缺字 / 多音字取错时一眼就能看到，不用去面板上挨个点字母。
            report.AppendLine("拼音自检 → [张=" + Services.Pinyin.Initial("张三")
                              + "] [李=" + Services.Pinyin.Initial("李四")
                              + "] [欧阳=" + Services.Pinyin.Initial("欧阳娜娜")
                              + "] [英文=" + Services.Pinyin.Initial("Alex")
                              + "] [数字=" + Services.Pinyin.Initial("12345") + "]");
        }
        catch (Exception ex)
        {
            report.AppendLine("格式自检失败：" + Describe(ex));
        }

        report.AppendLine(new string('-', 60));

        // 加载动图：界面上所有"加载中"都用这一张多帧 GIF。
        // 它没随程序输出时程序照样跑，只是界面上少一张图 —— 这种事从代码里看不出来，
        // 所以这里直接报出来。
        try
        {
            var path = Services.LoadingAssets.CachePath;
            var state = File.Exists(path)
                ? new FileInfo(path).Length + " 字节（本机已缓存）"
                : "本机还没有（界面会先用自带的 icons.gif）";

            report.AppendLine("OK   加载动图 " + Services.LoadingAssets.FileName
                              + "  ← " + Services.LoadingAssets.RemoteUrl + "   " + state);
        }
        catch (Exception ex)
        {
            report.AppendLine("FAIL 加载动图：" + Describe(ex));
        }

        // 每个页面构造一次：构造过程就是 XAML 解析 + x:Bind 连接，
        // 这一阶段的错误（类型写错、绑定拿错元素）都会在这里暴露出来。
        var pages = new (string Name, Func<object> Make)[]
        {
            ("ClassQuantPage", () => new Views.ClassQuantPage()),
            ("StudentHubPage", () => new Views.StudentHubPage()),
            ("SettingsPage",   () => new Views.SettingsPage()),
            ("ProfilePage",    () => new Views.ProfilePage()),
            ("ReasonLogPage",  () => new Views.ReasonLogPage()),
            ("DailyViewPage",  () => new Views.DailyViewPage()),
            ("DailyToastPanel",() => new Views.DailyToastPanel()),
            ("NoticePanel",    () => new Views.NoticePanel()),
            // 片尾字幕那一层（登录页左下角点进来的整屏动画，2026-10 新增）：
            // ★ 它铺在登录页最上面，XAML 出错的表现只是"点了那行小字没反应"，
            //   所以也进自检名单 —— 构造一遍就能把 XAML / x:Bind 的错误暴露出来。
            ("CreditsPanel",   () => new Views.CreditsPanel()),
        };

        // ★ 两个窗口也一起查：上次"双击打不开"就是 MainWindow 的 XAML 加载失败
        //   （publish 目录缺 resources.pri），所以窗口同样要进自检名单。
        var windows = new (string Name, Func<object> Make)[]
        {
            ("MainWindow",  () => new MainWindow()),
            ("LoginView", () => new Views.LoginView()),

            // ★ 桌面悬浮栏（学生端首页那两个开关开出来的窗口）：
            //   它是一扇**独立的顶层窗口**，XAML 出错的话表现只是
            //   "点了开关没反应"，光看日志找不到原因 —— 所以也进自检名单。
            //   ★ 构造只是建对象，不 Activate（自检时不会在桌面上闪出一扇窗）。
            ("HubDockWindow", () => new Views.HubDockWindow()),
        };

        foreach (var (name, make) in windows)
        {
            try
            {
                var made = make();

                // ★ "登录窗口与选面板那一屏窗口大小一致"是明确要求，
                //   所以这里把两个窗口真实的 AppWindow.Size 都报出来：
                //   两行数字不一样就是回归，不用靠眼睛看。
                var size = (made as Window)?.AppWindow?.Size;
                report.AppendLine("OK   " + name
                                  + (size is null
                                      ? ""
                                      : "   窗口 " + size.Value.Width + "x" + size.Value.Height));
            }
            catch (Exception ex)
            {
                // ★ 打完整异常链：XamlParseException 的外层消息只有"XAML parsing failed"，
                //   真正有用的（比如"找不到某个资源键"）都在内部异常里。
                report.AppendLine("FAIL " + name + " : " + Describe(ex));
            }
        }

        foreach (var (name, make) in pages)
        {
            try
            {
                make();
                report.AppendLine("OK   " + name);
            }
            catch (Exception ex)
            {
                report.AppendLine("FAIL " + name + " : " + Describe(ex));
            }
        }

        report.AppendLine(new string('-', 60));

        FinishSmoke(report);
    }

    /// <summary>把自检报告写文件 + 打印 + 退出（测量那一步也走这里收尾）。</summary>
    private static void FinishSmoke(System.Text.StringBuilder report)
    {
        var text = report.ToString();
        try
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hensieye_smoke.txt");
            System.IO.File.WriteAllText(path, text);
        }
        catch { }

        try { Console.WriteLine(text); } catch { }

        // ★ 自检报告也报上去一份：它正是排查"哪个页面炸了"用的，
        //   与其让用户去找 %TEMP%\hensieye_smoke.txt，不如直接送到服务器。
        try { Services.LogUploader.ReportAndWait("smoke", "页面构造自检报告", 10000); } catch { }

        Current.Exit();
    }

    /// <summary>把异常（含内部异常）压成一行，写进自检报告。</summary>
    private static string Describe(Exception ex)
    {
        var text = ex.GetType().Name + " : " + ex.Message;
        var inner = ex.InnerException;
        var depth = 0;
        while (inner is not null && depth < 5)
        {
            text += "  ←  " + inner.GetType().Name + " : " + inner.Message;
            inner = inner.InnerException;
            depth++;
        }

        var frame = ex.StackTrace?.Split('\n') is { Length: > 0 } lines ? lines[0].Trim() : "";
        if (frame.Length > 0) text += "   [" + frame + "]";
        return text;
    }



    /// <summary>会话失效（被踢下线 / 改密 / 刷新失败）：就地切回登录层。</summary>
    private void OnSignedOut(object? sender, string message)
    {
        // 这个事件可能来自后台线程（刷新令牌失败），必须切回 UI 线程再动界面
        _ui?.TryEnqueue(() => ShowLoginLayer(message));
    }

    /// <summary>供主窗口调用：退出登录后回到登录层。</summary>
    public static void ShowLogin(string message = "") =>
        (Current as App)?.ShowLoginLayer(message);

    /// <summary>
    /// 切到登录层。
    ///
    /// ★ 不再"关掉主窗口、再 new 一个登录窗口"：整个软件只有**一个**顶层窗口，
    ///   登录 / 选面板 / 主界面（管理界面）都是它里面的一层，用 Visibility 切换。
    ///   这就是"从打开软件到进入管理界面，界面始终在桌面同一个位置"的做法 ——
    ///   窗口从头到尾没被重建过，位置和大小自然一点都不会变。
    /// </summary>
    private void ShowLoginLayer(string message = "")
    {
        _ui?.TryEnqueue(() =>
        {
            var main = EnsureMainWindow();
            main.ShowLoginLayer(message);
            try { main.Activate(); } catch { }
        });
    }

    /// <summary>取那唯一的顶层窗口；没有就建一个。</summary>
    private MainWindow EnsureMainWindow()
    {
        if (_main is not null)
        {
            return _main;
        }

        Services.StartupLog.Write("创建主窗口：开始");
        _main = new MainWindow();
        _ui = _main.DispatcherQueue;
        Services.StartupLog.Write("创建主窗口：完成");

        // 登录成功（或注册验证通过）：窗口本来就开着，只需补一次会话校验。
        _main.SignedIn += (_, _) =>
        {
            try { _main?.Activate(); } catch { }

            // ★ 登录之后才知道是哪个账号 —— 现在才能把"上次退出前没传上去的
            //   加减分流水"读回来补传（待传文件是按账号分目录放的）。
            try { AppState.Current.ScoreLog.ResumePending(); } catch { }

            // 同一件事：学生端没传出去的操作通知，也在登录后接着传
            try { AppState.Current.Activity.ResumePending(); } catch { }

            // 后台校验一次会话并把许可证续上。
            // 失败分两种：断网（result.Offline）→ 什么都不做，允许离线继续用；
            // 被服务端判失效 → AuthApi 内部会触发 SignedOut，自动切回登录层。
            _ = ProbeSessionAsync();
        };

        // ★ 开机静默启动（--background）：窗口**建好但不显示**。
        //   为什么不干脆不建窗口：托盘图标需要一个宿主窗口来收消息（TrayIcon 是
        //   挂在主窗口句柄上的），而且登录/选面板/主界面本来就是这同一个窗口里的几层，
        //   留着它，用户点托盘时才能原地打开、位置尺寸都不变。
        //
        //   隐藏状态下登录记录还在的话，StartSessionFeatures 照常起定时自动导出 ——
        //   "开机后安静地待在托盘里干活"就是这个效果。
        //   手动双击启动没有这个参数，一律照旧直接弹主界面。
        if (!Services.StartupArgs.Background)
        {
            _main.Activate();
            Services.StartupLog.Write("主窗口已显示");
        }
        else
        {
            Services.StartupLog.Write("后台模式（--background）：窗口建好但不显示，入口是托盘图标");
        }
        return _main;
    }

    private static async Task ProbeSessionAsync()
    {
        try { await AppState.Current.Auth.MeAsync(); } catch { }
    }

    /// <summary>
    /// 记异常。★ 现在统一交给 StartupLog（同时写 startup.log 与 crash.log）：
    ///   以前这里只写 crash.log，而"启动阶段"的失败根本走不到这里 ——
    ///   于是 Win10 上"双击没反应"什么痕迹都没有。
    /// </summary>
    private static void TryLog(Exception? ex) => Services.StartupLog.WriteException("未捕获异常", ex);
}
