using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace HensieyeQuant.Services;

/// <summary>
/// 这台电脑的**硬件指纹**（软件授权里的"硬件绑定"就用它）。
///
/// 组成（拼接后 sha256，取前 32 位十六进制）：
///     · MachineGuid   —— HKLM\SOFTWARE\Microsoft\Cryptography（最稳的一个：装系统时生成，
///                        换硬件不变、重装系统才变）
///     · 计算机名      —— Environment.MachineName（兜底用；它在少数机器上可能是空）
///     · CPU 型号      —— HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0
///
/// ★ 为什么不读主板 / 硬盘序列号（那才是"真硬件指纹"）：
///   要引 System.Management 走 WMI、还要处理权限、超时、虚拟机返回全 0 等一堆情况，
///   而我们只要"认得出是不是同一台机器"就够 —— 性价比很低。见下面那条。
/// ★ 它是**软**指纹：重装系统（MachineGuid 会变）或换主板会变 ——
///   所以软件里必须有**自助解绑**（见 AuthApi.UnbindLicenseAsync），
///   否则用户重装一次系统就得来找你。
/// ★ 不要拿它当"防作弊"手段：它只用来"把一份授权绑在一台机器上"。
/// </summary>
internal static class HardwareId
{
    /// <summary>算一次就记住（它要跟着每个请求走，不该每次重读注册表）。</summary>
    private static string? _cached;

    /// <summary>硬件指纹（32 个十六进制字符，小写）。取不到任何硬件信息时也**不会**是空串。</summary>
    public static string Value
    {
        get
        {
            if (_cached is not null) return _cached;

            try
            {
                _cached = Compute();
            }
            catch
            {
                // 兜底：极端情况下宁可给一个"稳定但没意义"的值，也不能给空串
                // （空串在服务器那边等于"没上报硬件"，会让硬件绑定失效）
                _cached = "unknown-" + Safe(() => Environment.MachineName).ToLowerInvariant();
            }

            return _cached;
        }
    }

    private static string Compute()
    {
        var text = string.Join("|", new[]
        {
            "HSQuantHW1",                       // 版本前缀：以后想换算法就把它改成 HW2，老指纹会自然失配
            MachineGuid(),
            Safe(() => Environment.MachineName),
            CpuName(),
        });

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    /// <summary>机器唯一标识（装系统时生成，之后一般不变）。</summary>
    private static string MachineGuid()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (key?.GetValue("MachineGuid") is string guid && guid.Trim().Length > 0)
            {
                return guid.Trim();
            }
        }
        catch
        {
            // 读不到（权限 / 精简系统）就用别的项兜底
        }

        return "";
    }

    /// <summary>CPU 型号（同一批机器会一样，所以它只是"辅助项"）。</summary>
    private static string CpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");

            if (key?.GetValue("ProcessorNameString") is string name)
            {
                return name.Trim();
            }
        }
        catch
        {
            // 读不到就不算它
        }

        return "";
    }

    private static string Safe(Func<string> read)
    {
        try { return read() ?? ""; } catch { return ""; }
    }
}
