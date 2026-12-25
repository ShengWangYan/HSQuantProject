using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace HensieyeQuant.Services;

/// <summary>
/// 把启动 / 崩溃日志与运行环境信息上报到服务器（服务器落盘到 storage/slogs/）。
///
/// ★ 为什么需要它：
///   用户机器上出的问题，我们**看不见**。尤其是"双击打不开"这种：
///   界面上什么都没显示、用户也说不清，而我们这边连"这台机器来过、它失败了"
///   都不知道，只能靠来回问。有了这条通道，出问题的机器会自己把日志交上来。
///
/// ★ 三条硬规矩（这条通道不能成为新的故障源）：
///   ① 永不抛异常、尽量不阻塞启动 —— 上报失败绝不能影响用户使用软件；
///   ② 不依赖界面 / XAML / 登录 —— 因为坏掉的可能正好就是它们；
///   ③ 只发**日志尾巴**（有长度上限），不发用户数据（班级表内容、学生姓名都不在里面）。
/// </summary>
public static class LogUploader
{
    /// <summary>开源演示版不上报日志，也不保存任何上报密钥。</summary>
    private const string Url = "";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>上报正文里日志部分的字符上限（服务器那边还会再截一次）。</summary>
    private const int MaxLogChars = 60 * 1024;

    /// <summary>后台上报：不等待、不影响启动（正常启动时用）。</summary>
    public static void ReportInBackground(string kind, string note = "")
        => _ = Task.Run(() => Report(kind, note, TimeSpan.FromSeconds(12)));

    /// <summary>上报并等待：说完就要退出/弹窗的场合（启动失败、自检报告）用它。</summary>
    public static bool ReportAndWait(string kind, string note = "", int timeoutMs = 8000)
        => Report(kind, note, TimeSpan.FromMilliseconds(timeoutMs));

    /// <summary>
    /// 上报一份「运行环境快照」——服务器上会存成**单独一个文件**，文件名里带 env，
    /// 和启动日志 / 崩溃日志那批一眼分得清（安装器也会报一份同样性质的）。
    ///
    /// ★ 每台机器**每天最多一份**：软件一天可能被打开十几次，
    ///   不该因此生成十几个一模一样的文件。判断依据是本机一个小标记文件（记着上次的日期）。
    /// ★ 记的是"这台机器是什么机器"：系统版本、内存、磁盘、屏幕与缩放、.NET、用户目录……
    ///   事后去问用户是问不出来的（老师只会说"打不开"）。
    /// </summary>
    public static void ReportEnvironmentOnceADay()
    {
        try
        {
            var today = DateTime.Now.ToString("yyyy-MM-dd");
            var marker = Path.Combine(StartupLog.Dir, "env-reported.txt");

            if (File.Exists(marker) && File.ReadAllText(marker).Trim() == today)
            {
                return;     // 今天已经报过
            }

            if (!Report("env", "运行环境快照", TimeSpan.FromSeconds(12), BuildEnvironmentSnapshot()))
            {
                return;     // 没发出去就不写标记，下次启动再试
            }

            Directory.CreateDirectory(StartupLog.Dir);
            File.WriteAllText(marker, today);
            StartupLog.Write("日志上报：运行环境快照已上报（今天不再重复）");
        }
        catch (Exception ex)
        {
            // 标记写不了只是"明天再报一次"，绝不影响使用
            StartupLog.Write("日志上报：环境快照收尾失败（" + ex.GetType().Name + "）");
        }
    }

    /// <summary>拼出运行环境快照的正文。</summary>
    private static string BuildEnvironmentSnapshot()
    {
        var text = new StringBuilder();

        text.AppendLine("== 运行环境快照（软件运行时）==");
        text.AppendLine("采集时间　：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                        + "（UTC" + TimeZoneInfo.Local.BaseUtcOffset.ToString(@"hh\:mm") + "，"
                        + TimeZoneInfo.Local.DisplayName + "）");
        text.AppendLine("主机名　　：" + DeviceNameSafe());
        text.AppendLine("软件版本　：" + AppVersion.Text);
        text.AppendLine("程序路径　：" + Safe(() => Environment.ProcessPath ?? ""));
        text.AppendLine("系统　　　：" + Safe(() => Environment.OSVersion.VersionString)
                        + "（build " + Safe(() => Environment.OSVersion.Version.Build.ToString()) + "）");
        text.AppendLine("架构　　　：" + Safe(() => RuntimeInformation.OSArchitecture.ToString())
                        + " / 进程 " + Safe(() => RuntimeInformation.ProcessArchitecture.ToString()));
        text.AppendLine("运行时　　：" + Safe(() => RuntimeInformation.FrameworkDescription)
                        + "，.NET " + Safe(() => Environment.Version.ToString()));
        text.AppendLine("WinUI　　 ：" + Safe(() => typeof(Microsoft.UI.Xaml.Application).Assembly
                                                .GetName().Version?.ToString() ?? ""));
        text.AppendLine("处理器核数：" + Safe(() => Environment.ProcessorCount.ToString()));
        text.AppendLine("内存　　　：" + MemoryText());
        text.AppendLine("系统盘　　：" + SystemDriveText());
        text.AppendLine("屏幕　　　：" + ScreenText());
        text.AppendLine("界面语言　：" + Safe(() => System.Globalization.CultureInfo.CurrentUICulture.Name));
        text.AppendLine("进程启动于：" + Safe(() => DateTime.Now.AddMilliseconds(-Environment.TickCount64)
                                                .ToString("yyyy-MM-dd HH:mm:ss")));
        text.AppendLine("命令行　　：" + Safe(() => Environment.CommandLine));

        return text.ToString();
    }

    /// <summary>物理内存：总量 / 当前可用。</summary>
    private static string MemoryText()
    {
        try
        {
            var status = new MEMORYSTATUSEX();
            status.dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MEMORYSTATUSEX>();

            if (!GlobalMemoryStatusEx(ref status)) return "（读取失败）";

            return Gb(status.ullTotalPhys) + "，当前可用 " + Gb(status.ullAvailPhys);
        }
        catch (Exception ex)
        {
            return "（读取失败：" + ex.GetType().Name + "）";
        }
    }

    /// <summary>系统盘（装软件的那个盘）总量与剩余 —— 磁盘满了软件也会出怪问题。</summary>
    private static string SystemDriveText()
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            if (!drive.IsReady) return drive.Name + "（未就绪）";

            return drive.Name + " 共 " + Gb((ulong)drive.TotalSize)
                   + "，可用 " + Gb((ulong)drive.AvailableFreeSpace);
        }
        catch (Exception ex)
        {
            return "（读取失败：" + ex.GetType().Name + "）";
        }
    }

    /// <summary>屏幕分辨率与缩放 —— 教室一体机（4K + 高缩放）就是靠这行看出来的。</summary>
    private static string ScreenText()
    {
        try
        {
            var width = GetSystemMetrics(0);    // SM_CXSCREEN
            var height = GetSystemMetrics(1);   // SM_CYSCREEN
            var monitors = GetSystemMetrics(80); // SM_CMONITORS

            var dpi = 96;
            try { dpi = (int)GetDpiForSystem(); } catch { }
            if (dpi <= 0) dpi = 96;

            return width + "×" + height + "，缩放 " + (dpi * 100 / 96) + "%（DPI " + dpi + "）"
                   + "，显示器 " + monitors + " 台";
        }
        catch (Exception ex)
        {
            return "（读取失败：" + ex.GetType().Name + "）";
        }
    }

    private static string Gb(ulong bytes)
        => (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.0") + " GB";

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    private static bool Report(string kind, string note, TimeSpan timeout, string? logText = null)
    {
        // 开源演示版只把日志留在本机，不向任何服务器发送。
        return true;
    }

    /// <summary>拼出要上报的内容：运行环境 + 两个日志文件的尾巴。</summary>
    private static string CollectLog()
    {
        var text = new StringBuilder();

        text.AppendLine("── 运行环境 ──");
        text.AppendLine("程序路径：" + Safe(() => Environment.ProcessPath ?? ""));
        text.AppendLine("命令行　：" + Safe(() => string.Join(" ", Environment.GetCommandLineArgs())));
        text.AppendLine("系统　　：" + Safe(() => Environment.OSVersion.VersionString)
                        + "（build " + Safe(() => Environment.OSVersion.Version.Build.ToString()) + "）");
        text.AppendLine("架构　　：" + Safe(() => RuntimeInformation.OSArchitecture.ToString())
                        + " / 进程 " + Safe(() => RuntimeInformation.ProcessArchitecture.ToString()));
        text.AppendLine("运行时　：" + Safe(() => RuntimeInformation.FrameworkDescription)
                        + "，.NET " + Safe(() => Environment.Version.ToString()));
        text.AppendLine("WinUI　 ：" + Safe(() => typeof(Microsoft.UI.Xaml.Application).Assembly.GetName().Version?.ToString() ?? ""));

        AppendTail(text, "── startup.log（尾部） ──", StartupLog.LogPath);
        AppendTail(text, "── crash.log（尾部） ──", Path.Combine(StartupLog.Dir, "crash.log"));

        return text.ToString();
    }

    /// <summary>把某个日志文件的**尾部**追加进来（从整行处开始，避免半行乱码）。</summary>
    private static void AppendTail(StringBuilder text, string header, string path)
    {
        try
        {
            text.AppendLine();
            text.AppendLine(header);

            if (!File.Exists(path))
            {
                text.AppendLine("（没有这个文件）");
                return;
            }

            // ★★ 读的时候也要允许"别人同时在写"（FileShare.ReadWrite）：
            //    默认的 File.ReadAllText 会**把正在写日志的那一方挡在门外**，
            //    结果那一行日志被 StartupLog.Write 的 catch 吞掉 —— 表现是"日志缺行"。
            //    两边都用共享读写，谁都不用等谁（见 StartupLog.Write 的说明）。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var all = reader.ReadToEnd();

            var tail = all.Length <= MaxLogChars / 2 ? all : all[^(MaxLogChars / 2)..];

            // 从第一个换行处开始，少半行也无所谓 —— 免得第一行是截断的半个字
            var firstBreak = tail.IndexOf('\n');
            if (firstBreak > 0 && all.Length > MaxLogChars / 2) tail = tail[(firstBreak + 1)..];

            text.AppendLine(tail.TrimEnd());
        }
        catch (Exception ex)
        {
            text.AppendLine("（读取失败：" + ex.GetType().Name + "）");
        }
    }

    /// <summary>
    /// 把路径里的 Windows 账号名遮掉：
    ///     C:\Users\张三\AppData\Local\...  →  C:\Users\&lt;用户&gt;\AppData\Local\...
    ///
    /// ★ 账号名对排查没用、对隐私有害（日志里到处是路径，几乎必然带出它），
    ///   所以**上报出去的那一份**统一遮掉。
    /// ★ 本机日志保持原样不动：自己看的时候路径越完整越好。
    /// </summary>
    private static string MaskUserNames(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        const string marker = "\\Users\\";

        var masked = new StringBuilder(text.Length);
        var index = 0;

        while (true)
        {
            var at = text.IndexOf(marker, index, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                masked.Append(text, index, text.Length - index);
                break;
            }

            var nameStart = at + marker.Length;
            var nameEnd = text.IndexOf('\\', nameStart);

            masked.Append(text, index, nameStart - index);   // 连 "\Users\" 一起保留
            masked.Append("<用户>");

            if (nameEnd < 0) break;

            index = nameEnd;                                  // 从那个反斜杠继续往下扫
        }

        return masked.ToString();
    }

    /// <summary>上报用的设备名：本机名（服务器会清洗成安全文件名，并在开头原样记一份）。</summary>
    private static string DeviceNameSafe()
    {
        try
        {
            return Environment.MachineName;
        }
        catch
        {
            return "";
        }
    }

    private static string Safe(Func<string> get)
    {
        try { return get() ?? ""; } catch (Exception ex) { return "（读取失败：" + ex.GetType().Name + "）"; }
    }
}
