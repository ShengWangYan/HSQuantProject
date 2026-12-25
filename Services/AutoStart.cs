using System;
using Microsoft.Win32;

namespace HensieyeQuant.Services;

/// <summary>
/// 开机自启 —— 写 HKCU 的 Run 键。
///
/// 用注册表而不是"启动文件夹放快捷方式"：
///   · 注册表可读可删，能准确回答"现在到底开没开"，快捷方式容易留下孤儿文件
///   · 只写 HKCU，不需要管理员权限
///   · Microsoft.Win32.Registry 在 net8.0-windows 里开箱可用，不需要额外 NuGet 包
///     （这一点已经实测验证过，不是推测）
/// </summary>
public static class AutoStart
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "HensieyeQuantOpen";

    /// <summary>当前是否已经设置了开机自启。</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            var value = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读回当前登记的启动命令（用于界面上展示，方便排查）。</summary>
    public static string CurrentCommand()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return (key?.GetValue(ValueName) as string) ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 拼出登记到注册表里的那条启动命令。
    ///
    /// 形如：  "C:\…\HensieyeQuant.exe" --background --delay 20
    ///
    /// ★ 路径必须用引号包住：安装目录一旦含空格（例如 "Program Files"），
    ///   不加引号会被 Windows 拆成"程序路径 + 参数"两个部分，启动直接失败。
    /// ★ 参数是可选的：不勾静默、不延迟时，就只剩一个裸路径 ——
    ///   和改造前登记的内容完全一样（老用户不会因为升级被换成另一种写法）。
    /// </summary>
    public static string BuildCommand(bool background, int delaySeconds)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return "";

        var command = "\"" + exe + "\"";

        if (background)
        {
            command += " " + StartupArgs.BackgroundFlag;
        }

        if (delaySeconds > 0)
        {
            command += " " + StartupArgs.DelayFlag + " " + delaySeconds;
        }

        return command;
    }

    /// <summary>
    /// 设置或取消开机自启。
    /// 返回 (是否成功, 失败原因)。失败不抛异常，交给界面提示。
    /// </summary>
    /// <param name="background">开机启动时静默运行（不弹主界面）</param>
    /// <param name="delaySeconds">开机后延迟多少秒再起步（0 = 不延迟）</param>
    public static (bool Ok, string Message) Apply(bool enabled, bool background, int delaySeconds)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
            if (key is null) return (false, "打不开注册表 Run 项（可能被安全软件拦截）");

            if (enabled)
            {
                var command = BuildCommand(background, delaySeconds);
                if (command.Length == 0)
                {
                    return (false, "拿不到程序自身的路径");
                }

                key.SetValue(ValueName, command, RegistryValueKind.String);
                // 开机时一并拉起更新监测（主程序若选静默也会有；主程序关掉后监测仍在）
                try { UpdateAgent.RegisterAutoStart(); } catch { }
                return (true, "");
            }

            if (key.GetValue(ValueName) is not null)
            {
                key.DeleteValue(ValueName, false);
            }
            // 取消主程序自启时保留更新监测 —— 用户要停监测可在托盘里选「退出监测」
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
