using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace HensieyeQuant.Services;

/// <summary>
/// 软件导出的表格统一放在这个文件夹里：<c>%USERPROFILE%\HSQsheets</c>
/// （也就是 <c>C:\Users\你的用户名\HSQsheets</c>）。
///
/// ★ 为什么不放在 C:\Program Files：
///   那个目录要管理员权限才写得进去。普通程序往里写会被系统直接拒绝，
///   除非每次导出都弹一次 UAC 提权 —— 那是很糟糕的体验（而且很多学校电脑
///   上学生根本没有管理员密码）。用户主目录不需要任何权限，
///   每个 Windows 账号各有一份，备份时也好找。
///
/// ★ 侧边栏固定：用 Windows 自己的 <c>pintohome</c> 动词（就是右键文件夹时
///   "固定到快速访问"那条命令），做完在文件夹里留一个 .pinned 标记，
///   之后不再打扰系统。固定失败也不影响导出 —— 文件夹本身照样能用。
/// </summary>
internal static class ExportFolder
{
    /// <summary>文件夹名（也是侧边栏上显示的名字）。</summary>
    public const string Name = "HSQsheets";

    private static string? _cached;

    /// <summary>
    /// 导出目录。取不到用户目录时退回程序目录（极少见，兜底而已）。
    /// </summary>
    public static string Path
    {
        get
        {
            if (_cached is not null) return _cached;

            try
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home))
                {
                    _cached = System.IO.Path.Combine(home, Name);
                    return _cached;
                }
            }
            catch
            {
                // 取不到就走下面的兜底
            }

            _cached = System.IO.Path.Combine(AppContext.BaseDirectory, Name);
            return _cached;
        }
    }

    /// <summary>
    /// 确保目录存在；如果是**第一次**建出来，顺手把它固定到资源管理器侧边栏。
    /// 返回目录路径（固定失败也照样返回）。
    /// ★ 里面会走 Shell COM，可能慢，别在界面线程上等它。
    /// </summary>
    /// <summary>
    /// **只把目录建出来** —— 很快（就一次 Directory.CreateDirectory，已存在时几乎零开销）。
    ///
    /// ★ 这个方法可以放在启动路径上同步调用，保证"软件一打开，这个文件夹就存在"。
    ///   换图标和固定侧边栏要走 Shell COM，不该混在这里等。
    /// </summary>
    public static string CreateOnly()
    {
        var path = Path;

        try
        {
            Directory.CreateDirectory(path);
        }
        catch
        {
            // 建不出来也不在这里报错：真正的失败由后面那次写入去说，信息更准
        }

        return path;
    }

    /// <summary>
    /// 目录 + 图标 + 固定到侧边栏。
    ///
    /// ★ 后两步要走 Shell COM（可能几百毫秒），所以这个方法应当丢到**后台线程**，
    ///   别放在启动路径上等它 —— 启动只要保证目录在，用 <see cref="CreateOnly"/>。
    /// </summary>
    public static string Ensure()
    {
        var path = CreateOnly();

        ApplyFolderIconOnce(path);
        TryPinOnce(path);

        return path;
    }

    /// <summary>换过图标之后留的标记（与 .pinned 一样，只做一次）。</summary>
    private static string IconFlag => System.IO.Path.Combine(Path, ".icon");

    /// <summary>
    /// 用软件自带的 <c>assets\sheet.ico</c> 给这个文件夹换个图标（只做一次）。
    ///
    /// ★ Windows 的规矩：文件夹图标只能由该文件夹里的 desktop.ini 指定，而且
    ///     · 文件夹本身要带"只读"属性；
    ///     · desktop.ini 要带"隐藏 + 系统"属性，并且是 **UTF-16 LE** 编码。
    ///   这三条缺任何一条，资源管理器都不认。
    /// ★ 写完还要喊一声 SHChangeNotify，否则资源管理器还显示着缓存的旧图标。
    /// </summary>
    private static void ApplyFolderIconOnce(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            if (File.Exists(IconFlag)) return;

            // 图标文件从软件目录复制一份过来：desktop.ini 里写的是绝对路径，
            // 软件以后挪了位置、或者用户把文件夹拷到别的电脑，图标也还在。
            var source = System.IO.Path.Combine(AppContext.BaseDirectory, "assets", "sheet.ico");
            if (!File.Exists(source)) return;

            var icon = System.IO.Path.Combine(path, "sheet.ico");
            File.Copy(source, icon, overwrite: true);

            var ini = System.IO.Path.Combine(path, "desktop.ini");
            File.WriteAllText(
                ini,
                "[.ShellClassInfo]\r\nIconResource=" + icon + ",0\r\n",
                Encoding.Unicode);                    // ★ 必须 UTF-16 LE

            File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System);
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);

            // 通知外壳：这个目录变了，别再用缓存里的旧图标
            SHChangeNotify(ShcneUpdateDir, ShcnfPathW, path, IntPtr.Zero);

            File.WriteAllText(IconFlag, DateTime.Now.ToString("s"));
        }
        catch
        {
            // 换不了图标完全不影响导出
        }
    }

    private const int ShcneUpdateDir = 0x00001000;
    private const int ShcnfPathW = 0x0005;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, int flags, string item1, IntPtr item2);

    /// <summary>"已经固定过了"的标记文件：就放在目录里面，随目录一起被删掉。</summary>
    private static string PinFlag => System.IO.Path.Combine(Path, ".pinned");

    /// <summary>
    /// 只在**第一次**把文件夹固定到侧边栏（快速访问）。
    ///
    /// ★ 为什么只做一次：pintohome 会改动系统的快速访问列表。每次启动都去调，
    ///   用户要是手动取消固定了，软件又给加回去 —— 那是很讨厌的行为。
    ///   所以留一个标记，做过就不再碰。
    ///   （想让它重新试一次：把目录里那个 .pinned 文件删掉即可。）
    /// </summary>
    private static void TryPinOnce(string path)
    {
        try
        {
            if (File.Exists(PinFlag)) return;
            if (!Directory.Exists(path)) return;

            if (Pin(path)) File.WriteAllText(PinFlag, DateTime.Now.ToString("s"));
        }
        catch
        {
            // 固定失败完全不影响导出
        }
    }

    /// <summary>
    /// 用 Shell 的 pintohome 动词把文件夹固定到"快速访问"。
    ///
    /// ★ 走 Shell.Application COM（后期绑定 + 反射调用）。
    ///   这里**故意不用 dynamic**：那需要额外的运行时绑定器引用，
    ///   而这点调用不值得为它多引一个包。反射一样清楚，还更可控。
    /// ★ pintohome 是动词的**规范名**，不随系统语言变化（本地化的只是它的显示名）。
    /// </summary>
    public static bool Pin(string path)
    {
        object? shell = null;
        object? folder = null;
        object? self = null;

        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type is null) return false;

            shell = Activator.CreateInstance(type);
            if (shell is null) return false;

            folder = shell.GetType().InvokeMember(
                "NameSpace", BindingFlags.InvokeMethod, null, shell, new object[] { path });
            if (folder is null) return false;

            self = folder.GetType().InvokeMember(
                "Self", BindingFlags.GetProperty, null, folder, null);
            if (self is null) return false;

            self.GetType().InvokeMember(
                "InvokeVerb", BindingFlags.InvokeMethod, null, self, new object[] { "pintohome" });

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Release(self);
            Release(folder);
            Release(shell);
        }
    }

    private static void Release(object? comObject)
    {
        try
        {
            if (comObject is not null && Marshal.IsComObject(comObject))
            {
                Marshal.ReleaseComObject(comObject);
            }
        }
        catch
        {
            // 释放失败无所谓，进程退出时会一起清掉
        }
    }
}
