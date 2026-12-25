using System;
using System.IO;
using System.Linq;

namespace HensieyeQuant.Services;

/// <summary>
/// 把内容写到用户的「下载」文件夹。
///
/// 为什么不弹文件选择器：非打包的 WinUI 3 应用要用 FileSavePicker
/// 就必须做一层 WinRT 互操作绑窗口句柄，多一层不可控因素；
/// 而"存到下载文件夹"对导出 Excel、保存授权码这类场景已经完全够用，
/// 而且失败时能明确告诉用户原因。
/// </summary>
public static class FileSaver
{
    /// <summary>下载文件夹；不存在则退回桌面；都没有则返回 null。</summary>
    public static string? TargetFolder()
    {
        try
        {
            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloads)) return downloads;

            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            return Directory.Exists(desktop) ? desktop : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把文件名里不安全的字符去掉，避免路径穿越或非法文件名。</summary>
    public static string Sanitize(string? name)
    {
        var raw = name ?? "";
        var cleaned = new string(raw
            .Where(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '@' or '.')
            .ToArray());
        cleaned = cleaned.Trim('.');
        return cleaned.Length == 0 ? "file" : cleaned[..Math.Min(cleaned.Length, 80)];
    }

    /// <summary>写入二进制文件到默认的下载文件夹。返回完整路径；失败返回 null。</summary>
    public static string? SaveBytes(byte[]? data, string? baseName, string extension)
        => SaveBytesTo(data, TargetFolder(), baseName, extension);

    /// <summary>把导出的 Excel 存到下载文件夹（"导出 Excel"按钮用）。</summary>
    public static string? SaveToDownloads(byte[]? data, string? baseName)
        => SaveBytes(data, baseName, ".xlsx");

    /// <summary>
    /// 写入二进制文件到**指定目录**（自动导出用，目录由用户自己选）。
    /// 目录不存在时直接返回 null，不会去创建 —— 用户删掉了目录就说明不想再存，
    /// 程序不该擅自把他删掉的文件夹又建回来。
    /// </summary>
    public static string? SaveBytesTo(byte[]? data, string? folder, string? baseName, string extension)
    {
        if (data is null || data.Length == 0) return null;
        if (string.IsNullOrWhiteSpace(folder)) return null;

        try
        {
            if (!Directory.Exists(folder)) return null;

            var path = Path.Combine(folder!, Sanitize(baseName) + NormalizeExtension(extension));
            File.WriteAllBytes(path, data);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeExtension(string? extension)
    {
        var ext = extension ?? "";
        if (ext.Length == 0) return "";
        return ext.StartsWith('.') ? ext : "." + ext;
    }

}
