using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;

namespace HensieyeQuant.Services;

/// <summary>
/// 启动健康 —— 软件的"自己救自己"（2026-10 新增）。
///
/// ★★ 为什么需要它：这个软件装在教室一体机上，而开发者（学生）回学校之后
///   既不能再改代码、也不能坐在那台机器前面调。所以"打不开"必须由软件自己处理：
///
///     ① **崩在界面出来之前**（WinUI 初始化 / 窗口创建这一层最容易出这种问题）→
///        自己换一套更保守的配置**再来一次**（见 <see cref="SafeMode"/> 与
///        <see cref="RelaunchInSafeMode"/>）—— 用户往往察觉不到第一次失败；
///     ② 连续失败 → 把原因、系统信息、日志**上报到服务器**，
///        远程就知道是哪台机器、哪一步崩的，不必等人报修；
///     ③ 再不行 → 给用户一段说得清的中文提示（含日志路径与"找管理员"的说法）。
///
/// ★★ 判据只有一条：**这次启动有没有走到"界面已就绪"**（见 <see cref="MarkUiReady"/>）。
///   走到了 → 计数清零、一切正常；
///   没走到（进程中途就没了）→ 下一次启动就知道"上一次是崩的"。
///   ★ 为什么不用 try/catch 记账就够：进程被系统 / 安全软件**直接杀掉**时，
///     代码根本没机会 catch —— 只有"下一次启动回头看"这种记法才抓得到。
///
/// ★ 状态放在 %LOCALAPPDATA%\HensieyeQuant\boot.json：它**不在安装目录里**，
///   所以更新、重装、甚至安装目录被清掉，这份记录都还在。
/// </summary>
internal static class BootHealth
{
    /// <summary>连续失败到几次就不再自动重启（避免"崩了启、启了崩"空转）。</summary>
    private const int MaxFailures = 3;

    /// <summary>这一次启动使用**兼容模式**（关掉那些"锦上添花但可能崩"的东西）。</summary>
    public static bool SafeMode { get; private set; }

    /// <summary>连续失败次数（成功走到界面就绪时清零）。</summary>
    public static int Failures { get; private set; }

    /// <summary>要不要先把那段"我已经自动重试过了"的提示弹给用户看（失败到 2 次起）。</summary>
    public static bool ShouldWarn => Failures >= 2;

    /// <summary>
    /// 还能不能"自己再来一次"。
    /// ★ 已经在兼容模式里了就不再重启：说明连最保守的配置都崩，重启只会空转。
    /// </summary>
    public static bool CanAutoRetry => !SafeMode && Failures <= MaxFailures;

    // ---- 落盘的那几个字段 ----
    private static string _lastStart = "";
    private static bool _cleanExit = true;          // 最近一次启动是否走到了界面就绪
    private static bool _stickySafeMode;            // 这台机器上"只有兼容模式才跑得起来"
    private static string _stickyVersion = "";      // 上面那个判断是在**哪个版本**上定下来的
    private static string _stickyExeStamp = "";     // 以及是拿**哪一份 exe**试出来的

    // ---- 本次启动之前的那一笔账（见 MarkNotAFailure） ----
    private static bool _prevCleanExit = true;
    private static int _prevFailures;

    private static string StatePath
        => Path.Combine(StartupLog.Dir, "boot.json");

    // ============================================================
    //  与启动流程对接的三个调用点
    // ============================================================

    /// <summary>
    /// 启动的**第一件事**（见 Program.cs）：读上次的结果，决定这一次用什么模式，
    /// 然后立刻把"我启动了"记下来 —— 万一后面直接崩，这一笔也已经落盘。
    /// </summary>
    public static void BeginAttempt()
    {
        try
        {
            Load();

            // ★★ 换过版本了 → 上次那个「只有兼容模式才起得来」的判断**作废**（2026-10-15 加）。
            //    理由：那个判断是拿**旧版本**试出来的；新版很可能已经修掉了让它崩的原因，
            //    一直沿用就等于"这台机器永远只能用降级配置跑"——而兼容模式是有代价的
            //    （关窗不缩托盘、顶部多一套按钮，见 MainWindow 里那两处）。
            //    ★ 代价可控：新版要是又崩，Program.cs 会**自动再换回兼容模式**重来一次
            //      （见 RelaunchInSafeMode），失败计数照常累计 —— 只是这一次多试一下。
            //    ★ 顺带把 GuidanceText 里那句"重新运行安装程序就能修好"变成真的：重装 = 换版本。
            if (_stickySafeMode && _stickyVersion.Length > 0 && _stickyVersion != AppVersion.Text)
            {
                StartupLog.Write("启动健康：版本从 " + _stickyVersion + " 变成 " + AppVersion.Text
                                 + " → 解除「兼容模式」记忆，这一次按正常模式试");
                _stickySafeMode = false;
            }

            // ★★ 程序文件本身就换了（重装 / 重新编译 / 更新）→ 同理作废。
            //    ★ 为什么还要这一条（光比版本号不够）：开发期与"直接换一份 exe"的分发方式下，
            //      版本号往往**没变**，可比版本号管用的正是这个"exe 指纹"。
            //    ★ 这一条也让"重装安装程序就能修好"真的成立（见 GuidanceText）。
            var stamp = ExeStamp();
            if (_stickySafeMode && stamp.Length > 0 && _stickyExeStamp != stamp)
            {
                // ★ 注意这里**不要求** _stickyExeStamp 非空：空 = 这份记录是**更早的版本**写的
                //   （那时还没有这个字段）。那本身就是"记录来自旧那一份程序"的证据 ——
                //   正是最该再试一次正常模式的场合（老记录会把机器永久锁在兼容模式里，
                //   而兼容模式的代价是"关窗不缩托盘 + 顶部多一套按钮"，用户根本看不出来是它）。
                StartupLog.Write("启动健康：程序文件被换过（旧指纹「" + _stickyExeStamp + "」）"
                                 + " → 解除「兼容模式」记忆，这一次按正常模式试");
                _stickySafeMode = false;
            }

            // ★ 先把"这一次启动之前"的账原样留一份（见 MarkNotAFailure）：
            //   下面紧跟着就会把 _cleanExit 改成 false、并可能给 Failures 加一，
            //   而那些"在界面出来之前就正常收场"的启动（把活儿交给已在跑的实例、跑更新）
            //   需要把账**退回来**，否则它们会被下一次启动当成"崩溃"。
            _prevCleanExit = _cleanExit;
            _prevFailures = Failures;

            // 上一次没有走到"界面已就绪" → 上一次是崩的
            if (!_cleanExit)
            {
                Failures++;
                StartupLog.Write(string.Format(
                    "启动健康：上一次启动没能走到界面（连续第 {0} 次）→ 这一次用兼容模式", Failures));
            }

            SafeMode = !_cleanExit            // 上一次崩了 → 这次降级
                       || _stickySafeMode     // 这台机器上次就是靠兼容模式起来的
                       || StartupArgs.Has("--safe-mode");

            _lastStart = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            _cleanExit = false;               // 这一笔先记成"没成功"，成功时再改
            Save();
        }
        catch
        {
            // 记录不下来也照样启动（这一个功能绝不能成为打不开的原因）
        }
    }

    /// <summary>
    /// 这一次启动**不是失败**：它只是"把活儿交给了已经在跑的那个实例"，
    /// 或者"上来先把更新装上"—— 都在界面出来之前就正常收场了。
    ///
    /// ★★ 为什么必须有（2026-10-15 加，起因是一次真实故障）：
    ///   <see cref="BeginAttempt"/> 是在 <c>Application.Start</c> **之前**跑的，
    ///   它当场就把"这一次没走到界面"写进了 boot.json；而上面那两种启动会在
    ///   界面出来之前 <c>Exit()</c>，那一笔于是**永远留着** ——
    ///   下一次真启动就以为"上一次是崩的"，连续三次（＝多双击几次图标）就掉进兼容模式，
    ///   并且**再也出不来**（见 <c>_stickySafeMode</c>）。
    ///
    /// ★ 后果很具体，而且看起来完全不像"启动健康"的问题：
    ///   · 兼容模式不装托盘图标 → **点关闭就不再缩到托盘，而是直接退出**；
    ///   · 兼容模式用系统标题栏，而 XAML 里那套自绘按钮还在 → 右上角**两套按钮**叠在一起。
    ///
    /// ★ 所以这里把账**退回**到这次启动之前的样子 —— 等于"这次启动没有发生过"。
    /// </summary>
    public static void MarkNotAFailure()
    {
        try
        {
            _cleanExit = _prevCleanExit;
            Failures = _prevFailures;
            Save();
        }
        catch
        {
            // 退不回去也不影响使用
        }
    }

    /// <summary>
    /// 界面真的出来了（见 MainWindow 构造函数末尾）：计数清零、解除兼容模式，
    /// 并且把"用了兼容模式"这件事报给服务器 —— 远程就能知道这台机器需要降级。
    /// </summary>
    public static void MarkUiReady()
    {
        try
        {
            var wasSafe = SafeMode;

            _cleanExit = true;
            Failures = 0;
            _stickySafeMode = wasSafe;        // 这台机器要兼容模式才起得来 → 记住它
            if (wasSafe)
            {
                // ★ 记住"这个判断是在哪一版、哪一份 exe 上定下来的"（见 BeginAttempt 里那两段作废逻辑）
                _stickyVersion = AppVersion.Text;
                _stickyExeStamp = ExeStamp();
            }
            Save();

            if (wasSafe)
            {
                StartupLog.Write("启动健康：兼容模式启动成功（以后这台机器直接按兼容模式起）");
                LogUploader.ReportInBackground("boot-safemode",
                    "兼容模式启动成功（这台机器需要降级配置）｜" + WindowsCompat.Describe);
            }
            else
            {
                StartupLog.Write("启动健康：界面已就绪");
            }
        }
        catch
        {
            // 记不下来不影响任何功能
        }
    }

    /// <summary>
    /// 启动失败时上报一句（带上系统信息；日志尾巴由 LogUploader 自己带）。
    /// ★ <paramref name="wait"/> = 说完就要重启 / 弹窗的场合用。
    /// </summary>
    public static void ReportFailure(string what, Exception? ex, bool wait)
    {
        try
        {
            StartupLog.WriteException(what, ex);

            var note = what + "（第 " + (Failures + 1) + " 次）｜" + WindowsCompat.Describe
                       + (SafeMode ? "｜兼容模式" : "");

            if (wait) LogUploader.ReportAndWait("boot-fail", note);
            else LogUploader.ReportInBackground("boot-fail", note);
        }
        catch
        {
            // 上报失败绝不能再抛
        }
    }

    /// <summary>
    /// 系统太旧这种"注定起不来"的情况：标记成正常收场（不要计入崩溃计数、
    /// 也不要再给用户叠一段"我已经重试过了"），但**照样上报一次** ——
    /// 服务器上就知道这台机器是因为系统版本被挡住的。
    /// </summary>
    public static void MarkUnsupported()
    {
        try
        {
            _cleanExit = true;
            Save();

            LogUploader.ReportInBackground("os-too-old", "系统太旧无法运行｜" + WindowsCompat.Describe);
        }
        catch
        {
            // 上报不了也无所谓（提示已经弹给用户了）
        }
    }

    // ============================================================
    //  自己再来一次
    // ============================================================

    /// <summary>
    /// ★★ 用**兼容模式**把自己重新拉起来（新进程），然后本进程退出。
    ///
    /// ★ 为什么是"另起一个进程"而不是在本进程里重试：
    ///   WinUI 初始化失败之后，这个进程里的 XAML / 组合器状态已经是坏的，
    ///   在原地重试十有八九还是崩 —— 新进程是干净的，成功率高得多。
    /// ★ 参数只带必需的：<c>--safe-mode</c>，以及原来的"后台启动"标记
    ///   （若它本来就是被开机自启拉起来的，不该突然弹一个窗口出来）。
    /// ★ 返回 true = 已经拉起来了，调用方应当直接退出本进程。
    /// </summary>
    public static bool RelaunchInSafeMode()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return false;

            var args = "--safe-mode";
            if (StartupArgs.Background) args += " --background";

            StartupLog.Write("启动健康：换兼容模式重新启动 → " + exe + " " + args);

            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                Arguments = args,
            });

            return true;
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("启动健康：兼容模式重启失败", ex);
            return false;
        }
    }

    /// <summary>
    /// 连续失败之后给用户看的那段话。
    /// ★ 只写"他自己能做的三件事"，并且把日志路径直接写出来 ——
    ///   这是"开发者不在现场"时最有用的一段文字。
    /// </summary>
    public static string GuidanceText =>
        "软件最近几次都没能正常启动。\n"
        + "我已经自动换用「兼容模式」重试过了。\n\n"
        + "如果屏幕上一直没有出现窗口，请按顺序做这三件事：\n\n"
        + "1）把下面这两个文件发给维护这个软件的人（里面有失败原因）：\n"
        + "     " + StartupLog.LogPath + "\n"
        + "     " + Path.Combine(StartupLog.Dir, "crash.log") + "\n\n"
        + "2）重新运行安装程序（HSQuantInstaller.exe）：\n"
        + "     它会从服务器重新装一份最新、最完整的（不会动你的数据）。\n\n"
        + "3）如果装完还是打不开，请联系管理员确认这台电脑的系统版本：\n"
        + "     需要 Windows 10 1809 或更高（当前：" + WindowsCompat.Describe + "）。\n";

    /// <summary>
    /// 给自检 / 日志用的一句话：这台机器的启动健康状态。
    /// ★ **现场读文件**（不依赖本次启动有没有调过 BeginAttempt）——
    ///   自检（--smoke）就是这种情况：它想如实反映"这台机器上记录着什么"。
    /// </summary>
    public static string DescribeState()
    {
        try
        {
            Load();

            return "本机记忆兼容模式=" + (_stickySafeMode ? "是" : "否")
                   + "  连续失败=" + Failures
                   + "  上次启动=" + (_lastStart.Length > 0 ? _lastStart : "（无记录）")
                   + "  上次走到界面=" + (_cleanExit ? "是" : "否");
        }
        catch
        {
            return "读不出来";
        }
    }

    // ============================================================
    //  落盘
    // ============================================================

    /// <summary>
    /// 当前这个 exe 的"指纹"（大小 + 最后写入时间）。
    /// ★ 只用来回答一个问题："程序文件是不是被换过了"（见 <see cref="BeginAttempt"/>）——
    ///   比版本号更灵敏：重新编译、重新装一份同版本的，它都会变。
    /// ★ 取不到就返回空串，调用方看到空串会跳过这条判断（绝不因此影响启动）。
    /// </summary>
    private static string ExeStamp()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return "";

            var file = new FileInfo(exe);
            return file.Length + "-" + file.LastWriteTimeUtc.Ticks;
        }
        catch
        {
            return "";
        }
    }

    private static void Load()
    {
        try
        {
            if (!File.Exists(StatePath)) return;

            var text = File.ReadAllText(StatePath);
            if (JsonNode.Parse(text) is not JsonObject root) return;

            _lastStart = (root["lastStart"] as JsonValue)?.GetValue<string>() ?? "";
            _cleanExit = (root["cleanExit"] as JsonValue)?.GetValue<bool>() ?? true;
            _stickySafeMode = (root["stickySafeMode"] as JsonValue)?.GetValue<bool>() ?? false;
            Failures = (root["failures"] as JsonValue)?.GetValue<int>() ?? 0;

            // ★ "兼容模式记忆"是在哪个版本上定下来的（见 BeginAttempt 里的"换版本就作废"）
            _stickyVersion = (root["version"] as JsonValue)?.GetValue<string>() ?? "";

            // ★ 以及是拿哪一份 exe 试出来的（见 BeginAttempt 里的"程序文件被换过就作废"）
            _stickyExeStamp = (root["stickyExe"] as JsonValue)?.GetValue<string>() ?? "";
        }
        catch
        {
            // 文件坏了就当作"没有记录"：宁可重新数，也不能因此打不开
            _lastStart = "";
            _cleanExit = true;
            _stickySafeMode = false;
            _stickyVersion = "";
            _stickyExeStamp = "";
            Failures = 0;
        }
    }

    private static void Save()
    {
        try
        {
            StartupLog.Begin();      // 保证目录存在

            var root = new JsonObject
            {
                ["lastStart"] = _lastStart,
                ["cleanExit"] = _cleanExit,
                ["safeMode"] = SafeMode,
                ["stickySafeMode"] = _stickySafeMode,
                ["stickyExe"] = _stickyExeStamp,
                ["failures"] = Failures,
                ["system"] = WindowsCompat.Describe,
                ["version"] = AppVersion.Text,
            };

            File.WriteAllText(StatePath, root.ToJsonString(new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
            }));
        }
        catch
        {
            // 写不下去也不影响启动
        }
    }
}
