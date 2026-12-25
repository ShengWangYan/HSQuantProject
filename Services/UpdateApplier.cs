using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;

namespace HensieyeQuant.Services;

/// <summary>
/// 把新版本真正换上 —— 由**新版自己**带着 <c>--apply-update "&lt;安装目录&gt;" &lt;旧进程 pid&gt;</c> 启动时执行。
///
/// ★ 为什么让新版当更新器（而不是另做一个 updater 程序）：
///   正在运行的 exe 覆盖不了自己，必须有"另一个进程"在旧程序退出后动手；
///   而用新版自己，更新器与被更新的程序**永远同一版本**，不会出现
///   "老更新器看不懂新格式"这种最难排查的错位。
///
/// 流程：
///   ① 等旧进程退出（最多 60 秒）→ 再等一下，让文件句柄真正释放
///   ② 旧安装目录**改名**保留成 update\backup-&lt;时间&gt;（改名是秒级的，不用整份复制）
///   ③ 新建空目录，把 update\staged 里的新版本复制进去
///   ④ 启动安装目录里的新版，更新器自己退出
///   ⑤ 任何一步出错 → 把 backup 改回原名（回滚），全程写 update\update.log
///
/// ★ 数据安全：这套动作只动**安装目录**与 update\ 目录，
///   用户数据（data / settings.json / session.dat / 导出目录）一个都不碰。
/// </summary>
public static class UpdateApplier
{
    /// <summary>更新模式的命令行开关。</summary>
    public const string Flag = "--apply-update";

    /// <summary>日志文件名（写在 update\ 下）。</summary>
    public const string LogName = "update.log";

    private static string LogPath => Path.Combine(UpdateService.Root, LogName);

    /// <summary>本进程是不是"来应用更新"的。</summary>
    public static bool IsApplyUpdate() => StartupArgs.Has(Flag);

    /// <summary>执行更新。调用方（App）在它返回后即可退出。</summary>
    public static async Task RunAsync()
    {
        var log = new StringBuilder();
        log.AppendLine("==================== 应用更新 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ====================");

        try
        {
            var (installDir, oldPid) = ReadArguments();
            log.AppendLine("安装目录：" + installDir);
            log.AppendLine("旧进程 pid：" + oldPid);

            if (installDir.Length == 0 || !Directory.Exists(installDir))
            {
                throw new DirectoryNotFoundException("安装目录不存在");
            }

            // ① 等旧程序退出
            await WaitForExitAsync(oldPid, TimeSpan.FromSeconds(60));
            await Task.Delay(900);   // 句柄释放有个尾巴，等一下更稳
            log.AppendLine("旧进程已退出");

            var staged = UpdateService.StagedDir;
            if (!Directory.Exists(staged) ||
                Directory.GetFiles(staged, "*", SearchOption.AllDirectories).Length == 0)
            {
                throw new DirectoryNotFoundException("待用的新版本不存在：" + staged);
            }

            // ② 旧目录改名让位
            var backup = Path.Combine(UpdateService.Root, "backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.Move(installDir, backup);
            log.AppendLine("旧版本已改名保留：" + backup);

            // ③ 新版就位
            try
            {
                Directory.CreateDirectory(installDir);
                CopyTree(staged, installDir);
                log.AppendLine("新版本已复制完成：" + installDir);
            }
            catch (Exception copyError)
            {
                log.AppendLine("★ 复制失败，开始回滚：" + copyError.Message);
                TryDeleteTree(installDir);
                try { Directory.Move(backup, installDir); log.AppendLine("已回滚到旧版本"); }
                catch (Exception rollbackError) { log.AppendLine("★ 回滚也失败了：" + rollbackError.Message); }
                throw;
            }

            // ④ 启动新版
            var exe = Path.Combine(installDir, "HensieyeQuant.exe");
            if (File.Exists(exe))
            {
                StartApp(exe);
                log.AppendLine("已启动新版本：" + exe);
            }
            else
            {
                log.AppendLine("★ 新版本里没找到 HensieyeQuant.exe（更新包内容不对？）");
            }
        }
        catch (Exception ex)
        {
            log.AppendLine("★ 更新失败：" + ex);
        }
        finally
        {
            WriteLog(log.ToString());

            // 更新器自己的活儿干完了，退出（它是 WinExe，不主动退会留一个没有窗口的进程）
            try { Application.Current.Exit(); } catch { }
        }
    }

    /// <summary>
    /// 由**正在运行的旧版本**调用：把新版拉起来当更新器，然后旧版本就可以退出了。
    /// ★ 参数里带上"安装目录"和"自己的 pid"：更新器要先等我们退出，
    ///   才能替换掉被锁住的 exe（正在运行的 exe 是覆盖不了自己的）。
    /// </summary>
    public static bool StartApply(out string error)
    {
        error = "";

        try
        {
            var updater = Path.Combine(UpdateService.StagedDir, "HensieyeQuant.exe");
            if (!File.Exists(updater))
            {
                error = "待用的新版本里没有主程序，请重新下载";
                return false;
            }

            var installDir = AppContext.BaseDirectory.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // ★ 更新器要不要提权，看"当前用户能不能改这个安装目录"：
            //   装到 %ProgramFiles%\HensieyeQuant（安装程序默认位置）时普通用户改不动 ——
            //   那就用 runas 把它拉起来，用户会看到一次 UAC；
            //   装到 %LOCALAPPDATA%\Programs\… 时什么都不用做，更新照旧全静默。
            //   ★ 用"真去建个文件"来判断，而不是看路径里有没有 Program Files ——
            //     系统盘可能不是 C:，Program Files 也可能被重定向。
            var needElevation = !CanWriteInto(installDir);

            Process.Start(new ProcessStartInfo
            {
                FileName = updater,
                Arguments = Flag + " \"" + installDir + "\" " + Environment.ProcessId,
                WorkingDirectory = UpdateService.StagedDir,
                UseShellExecute = true,
                Verb = needElevation ? "runas" : null,   // null = 按当前身份直接起
            });

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>当前用户能不能往这个目录里写东西（用来决定更新要不要提权）。</summary>
    private static bool CanWriteInto(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".hy-write-probe");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>从命令行读 [安装目录, 旧进程 pid]。参数由旧版本在启动更新器时写下。</summary>
    private static (string InstallDir, int OldPid) ReadArguments()
    {
        var dir = "";
        var pid = 0;

        try
        {
            var args = Environment.GetCommandLineArgs();

            for (var i = 0; i < args.Length; i++)
            {
                if (!string.Equals(args[i], Flag, StringComparison.OrdinalIgnoreCase)) continue;

                if (i + 1 < args.Length) dir = args[i + 1].Trim().Trim('"');
                if (i + 2 < args.Length) int.TryParse(args[i + 2], out pid);
                break;
            }
        }
        catch
        {
        }

        return (dir, pid);
    }

    private static async Task WaitForExitAsync(int pid, TimeSpan timeout)
    {
        if (pid <= 0) return;

        try
        {
            using var process = Process.GetProcessById(pid);
            using var cts = new CancellationTokenSource(timeout);
            try { await process.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { /* 超时也继续：反正后面还要靠文件锁兜底 */ }
        }
        catch
        {
            // 取不到进程 = 它已经退出了
        }
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);

        foreach (var file in Directory.GetFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.GetDirectories(from))
        {
            CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)));
        }
    }

    private static void TryDeleteTree(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static void StartApp(string exe)
    {
        try
        {
            // ★ 借 explorer.exe 启动，而不是直接 Process.Start。
            //   原因：更新器可能是**提权**跑起来的（要写 Program Files，见 StartApply），
            //   直接起的话新版本也会带着管理员身份跑 —— 那是不该有的状态，
            //   用户以后每次拖拽、连网络盘、自动更新都会遇到各种别扭。
            //   explorer 属于已登录的普通用户，由它拉起来就是普通权限。
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + exe + "\"",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true,
            });
        }
        catch
        {
            // 起不来至少日志里有记录，用户也能自己双击
        }
    }

    private static void WriteLog(string text)
    {
        try
        {
            Directory.CreateDirectory(UpdateService.Root);
            File.AppendAllText(LogPath, text + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
        }
    }
}
