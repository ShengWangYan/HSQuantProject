using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace HensieyeQuant.Services;

/// <summary>
/// 启动日志 + 全局兜底 + 启动失败提示框。
///
/// ★ 为什么要有这一层：
///   非打包的 WinUI 程序如果问题出在"窗口出来之前"（缺运行时、XAML 资源没打进去、
///   系统 API 在该版本上不支持……），用户看到的现象就是**双击毫无反应**，
///   而磁盘上一点痕迹都不留 —— 用户说不清、开发者远程根本没法查。
///   所以这里做三件事：
///     ① 把启动步骤逐步写进 %LOCALAPPDATA%\HensieyeQuant\startup.log；
///     ② 挂上 AppDomain / TaskScheduler 两级全局异常兜底，漏网的异常也记下来；
///     ③ 启动阶段真崩了，弹一个系统提示框，把**具体原因 + 日志路径**写给用户看，
///        而不是静默退出（这条对"用户不会看日志、也不会描述现象"最有用）。
///
/// ★ 全程不抛异常：日志本身绝不能成为新的崩溃点。
/// </summary>
public static class StartupLog
{
    /// <summary>日志所在目录（%LOCALAPPDATA%\HensieyeQuant，和 crash.log 同一个地方）。</summary>
    public static string Dir
    {
        get
        {
            try
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    AppPaths.FolderName);
            }
            catch
            {
                return ".";
            }
        }
    }

    /// <summary>启动日志文件：%LOCALAPPDATA%\HensieyeQuant\startup.log</summary>
    public static string LogPath => System.IO.Path.Combine(Dir, "startup.log");

    private static readonly object Gate = new();
    private static bool _begun;

    // ============================================================
    //  写日志
    // ============================================================

    /// <summary>写一行。绝不抛异常。</summary>
    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Dir);

                // ★★ 打开方式必须允许"别人同时在读写"（FileShare.ReadWrite）。
                //    ⚠ 这里踩过一个真实的坑（2026-10）：原来用的是 File.AppendAllText，
                //      它只允许别人**读**、不允许别人**写**；而后台上报线程此刻正在读这个日志
                //      （见 LogUploader.AppendLogTail）。两边一撞，这一次写就被下面的 catch
                //      悄悄吞掉 —— 日志里整整少了几行，"这台机器上没有日志"就是这么来的。
                //      而日志恰恰是开发者不在现场时**唯一的线索**，所以这一处不能将就。
                using var stream = new FileStream(LogPath, FileMode.Append, FileAccess.Write,
                                                  FileShare.ReadWrite);
                using var writer = new StreamWriter(stream, Encoding.UTF8);
                writer.Write(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")
                             + "  " + message + Environment.NewLine);
            }
        }
        catch
        {
            // 写不进去（磁盘满 / 权限）也只能忍着：日志失败不该影响程序
        }
    }

    /// <summary>写一行异常（含内部异常），同时往 crash.log 里也留一份。</summary>
    public static void WriteException(string where, Exception? ex)
    {
        if (ex is null) return;

        var text = new StringBuilder();
        text.Append("【异常】").AppendLine(where);
        for (var e = ex; e is not null; e = e.InnerException)
        {
            text.Append("    ").Append(e.GetType().FullName).Append(": ").AppendLine(e.Message);
            if (!string.IsNullOrWhiteSpace(e.StackTrace)) text.AppendLine(e.StackTrace);
            if (e.InnerException is not null) text.AppendLine("    ── 内部异常 ──");
        }
        Write(text.ToString());

        // crash.log 是一直以来的约定位置（用户/我们平时都去那里找），继续写
        // ★ 同样要 FileShare.ReadWrite（理由见 Write 里那段 —— 上报线程可能正在读它）
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Dir);

                using var stream = new FileStream(System.IO.Path.Combine(Dir, "crash.log"),
                                                  FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream, Encoding.UTF8);
                writer.Write(DateTime.Now.ToString("s") + "  " + where
                             + Environment.NewLine + ex + Environment.NewLine);
            }
        }
        catch
        {
        }
    }

    // ============================================================
    //  启动
    // ============================================================

    /// <summary>
    /// 在 App 构造函数的第一行调用：写环境信息、挂全局兜底。
    /// 重复调用只生效一次。
    /// </summary>
    public static void Begin()
    {
        if (_begun) return;
        _begun = true;

        try
        {
            RotateIfTooBig();

            Write("");
            Write("===================== 软件启动 =====================");
            WriteEnvironment();

            // ★ 兜底一：任何线程上没人接的异常（包括 XAML 线程之外的）
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                WriteException("AppDomain.UnhandledException（进程即将结束）", e.ExceptionObject as Exception);

            // ★ 兜底二：后台 Task 里被丢掉、直到 GC 才发现的那种异常
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                WriteException("TaskScheduler.UnobservedTaskException", e.Exception);
                e.SetObserved();
            };

            // ★ 报一次"这台机器启动了"（后台发，不挡启动）。
            //   为什么在这里就发：万一进程下一秒崩在界面初始化里，
            //   服务器上也已经留下了这台机器的版本 / 系统 / 上一条日志尾巴 ——
            //   "双击打不开"最麻烦的就是连一点痕迹都没有。
            LogUploader.ReportInBackground("start");
        }
        catch
        {
        }
    }

    /// <summary>把运行环境一次性记下来 —— 远程排查时这几行就是"案发现场"。</summary>
    public static void WriteEnvironment()
    {
        try
        {
            Write("程序路径 ：" + SafeGet(() => Environment.ProcessPath ?? ""));
            Write("命令行   ：" + SafeGet(() => string.Join(" ", Environment.GetCommandLineArgs())));
            Write("系统     ：" + SafeGet(() => Environment.OSVersion.VersionString)
                              + "  (build " + SafeGet(() => Environment.OSVersion.Version.Build.ToString()) + ")");
            Write("系统架构 ：" + SafeGet(() => RuntimeInformation.OSDescription)
                              + " / " + SafeGet(() => RuntimeInformation.OSArchitecture.ToString())
                              + " / 进程 " + SafeGet(() => RuntimeInformation.ProcessArchitecture.ToString())
                              + (Is64BitProcess() ? " (64 位)" : " (32 位)"));
            Write("运行时   ：" + SafeGet(() => RuntimeInformation.FrameworkDescription)
                              + "  .NET " + SafeGet(() => Environment.Version.ToString()));
            Write("WinUI    ：" + SafeGet(() => typeof(Microsoft.UI.Xaml.Application).Assembly.GetName().Version?.ToString() ?? ""));
            // ★ 刻意**不记 Windows 账号名**：这份日志会上报到服务器（见 LogUploader），
            //   账号名对排查没用、对隐私有害。要认机器看上面的"程序路径"和机器名就够了。
        }
        catch
        {
        }
    }

    private static string SafeGet(Func<string> get)
    {
        try { return get() ?? ""; } catch (Exception ex) { return "（读取失败：" + ex.GetType().Name + "）"; }
    }

    private static bool Is64BitProcess()
    {
        try { return Environment.Is64BitProcess; } catch { return true; }
    }

    /// <summary>日志超过 1MB 就滚动一次，只留一份 .old —— 免得天长日久撑满磁盘。</summary>
    private static void RotateIfTooBig()
    {
        try
        {
            var info = new FileInfo(LogPath);
            if (!info.Exists || info.Length < 1024 * 1024) return;

            var old = System.IO.Path.Combine(Dir, "startup.old.log");
            try { if (File.Exists(old)) File.Delete(old); } catch { }
            File.Move(LogPath, old);
        }
        catch
        {
        }
    }

    // ============================================================
    //  启动失败提示框
    // ============================================================

    /// <summary>
    /// 启动阶段崩溃时弹的系统提示框：把真正的原因和日志路径摆到用户眼前。
    /// ★ 用系统原生的 MessageBoxW，不依赖 WinUI —— 因为这时候 WinUI 很可能就是坏的那个。
    /// </summary>
    public static void ShowFatal(string what, Exception? ex)
    {
        WriteException("启动失败：" + what, ex);
        Write("（已弹窗告知用户，随后退出）");

        // ★ 先把日志交上去、再弹窗：用户很可能只截个图，或者干脆把窗口关掉 ——
        //   日志留在本地等于没有。最多等 8 秒，等不到也照常弹窗（绝不耽误用户）。
        try { LogUploader.ReportAndWait("fatal", what); } catch { }

        var text = new StringBuilder();
        text.Append("软件启动失败，没能打开窗口。").AppendLine().AppendLine();
        text.Append("原因：").AppendLine(what);
        if (ex is not null)
        {
            text.Append(ex.GetType().Name).Append("：").AppendLine(ex.Message);
        }
        text.AppendLine();
        // ★ 教室里"打不开"最常见的成因就是杀毒软件 / 学校的安全管控：
        //   它会把未签名的程序文件当成威胁删掉、或者干脆不让进程运行。
        //   用户看到这个框时最需要的就是"那我该怎么办" —— 直接告诉他去哪加白名单。
        text.Append("如果反复打不开，通常是杀毒软件 / 学校的安全管控程序误拦了它").AppendLine();
        text.Append("（它删掉本程序的某个文件，或者不让它运行）。").AppendLine();
        text.Append("处理办法：把这个目录加入杀毒软件的「白名单 / 信任区 / 排除目录」：").AppendLine();
        text.Append(SafePath()).AppendLine();

        text.AppendLine();
        text.Append("诊断日志（请把这个文件发给开发者）：").AppendLine();
        text.Append(LogPath).AppendLine();
        text.Append(System.IO.Path.Combine(Dir, "crash.log"));

        try
        {
            MessageBoxW(IntPtr.Zero, text.ToString(), "Hensieye",
                        0x00000010 /*MB_ICONERROR*/ | 0x00040000 /*MB_TOPMOST*/ | 0x00000000 /*MB_OK*/);
        }
        catch
        {
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    /// <summary>
    /// 弹一个系统原生提示框（不依赖 WinUI）。
    ///
    /// ★ 与 <see cref="ShowFatal"/> 的区别：那个是"崩溃了，把堆栈和日志路径告诉用户"；
    ///   这个是**没有异常也要说一句话**的场合 —— 目前就一处：
    ///   系统太旧（WinUI 3 要求 Windows 10 1809 以上，见 <see cref="WindowsCompat"/>）。
    ///   ★ 那种时候 XAML 很可能根本起不来，所以只能用系统原生 MessageBoxW。
    /// ★ 绝不抛异常（弹不出来也不能把启动流程带崩）。
    /// </summary>
    public static void ShowMessage(string text, bool error = true)
    {
        try
        {
            var type = (uint)(error ? 0x00000010 /*MB_ICONERROR*/ : 0x00000040 /*MB_ICONINFORMATION*/);
            type |= 0x00040000;   // MB_TOPMOST：教室一体机上别被别的窗口压在下面
            type |= 0x00000000;   // MB_OK

            MessageBoxW(IntPtr.Zero, text, "Hensieye", type);
        }
        catch
        {
            // 弹不出来不影响退出
        }
    }

    /// <summary>程序所在目录（给用户看"该把哪个目录加进白名单"）。取不到就退个提示语。</summary>
    private static string SafePath()
    {
        try { return AppContext.BaseDirectory.TrimEnd('\\'); }
        catch { return "（程序所在目录）"; }
    }
}
