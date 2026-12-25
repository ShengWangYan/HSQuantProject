using System;
using System.Reflection;

namespace HensieyeQuant.Services;

/// <summary>
/// 软件版本号 —— 取自程序集的文件版本，也就是 csproj 里的 &lt;Version&gt;。
///
/// ★ 整个更新功能都围着它转：服务器清单里的版本比它新，才会提示更新。
///   所以以后**每次发版都必须改** HensieyeQuant.csproj 里的 &lt;Version&gt;，
///   否则用户永远收不到更新（这是最容易忘、也最难排查的一步）。
/// </summary>
public static class AppVersion
{
    /// <summary>当前版本，例如 1.4.0。</summary>
    public static Version Current { get; } = ReadCurrent();

    /// <summary>版本号后面显示的内核名称。</summary>
    private const string KernelName = "Spark Kernel";

    /// <summary>界面与日志里显示的写法，例如 "0.0.6 Spark Kernel"。</summary>
    public static string Text => ToText(Current) + " " + KernelName;

    /// <summary>把 "1.4.0" / "1.4.0.0" / "1.4" 解析成 Version；解析不了返回 null。</summary>
    public static Version? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var cleaned = text.Trim().TrimStart('v', 'V');
        return Version.TryParse(cleaned, out var parsed) ? parsed : null;
    }

    /// <summary>其它那个版本号是不是**比当前新**。</summary>
    public static bool IsNewer(string? other)
    {
        var parsed = Parse(other);
        return parsed is not null && parsed > Current;
    }

    /// <summary>"1.4" 补齐成 "1.4.0"，方便界面上统一显示。</summary>
    public static string ToText(Version version)
    {
        var build = version.Build < 0 ? 0 : version.Build;
        return version.Major + "." + version.Minor + "." + build;
    }

    private static Version ReadCurrent()
    {
        try
        {
            var assembly = Assembly.GetExecutingAssembly();

            // 优先用"文件版本"：它是纯净的 x.y.z.0，不像 InformationalVersion 可能带 +哈希
            var file = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
            var parsed = Parse(file);
            if (parsed is not null) return parsed;

            return assembly.GetName().Version ?? new Version(1, 0, 0);
        }
        catch
        {
            return new Version(1, 0, 0);
        }
    }
}
