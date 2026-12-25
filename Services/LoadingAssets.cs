using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;

namespace HensieyeQuant.Services;

/// <summary>
/// 软件里三张**来自服务器**的图，都缓存在本机：
///
///   1. softwareload.gif      —— 全软件统一那张小加载动图
///   2. black-rainbow-cat-hd.gif —— 软件加载时显示在正中间的那张大图（473×473；
///   3. Flirting-Dog.gif      —— 学生端"老师加减分"通知窗左侧紧贴的那张动图
///
/// 都取自 &lt;站点根&gt;/assets/&lt;文件名&gt;。
///
/// ★ 服务端不用改：server.py 的 /&lt;path:filename&gt; 静态路由本来就放行 assets/ 前缀
///   （只挡 api / accounts / Data / avatars / gradedata / feedback）。
///
/// ★ 本机只做缓存：%LOCALAPPDATA%\HensieyeQuant\assets\&lt;同名文件&gt;，
///   每次启动重新拉一遍 —— 服务器上换了图，软件下次启动就是新的。
/// ★ 拉不到（断网 / 服务器上没有那个文件）时回退到程序自带的 assets\ 同名文件
///   （见 LocalPath），不会出现"正在加载却一片空白"。
/// </summary>
public static class LoadingAssets
{
    /// <summary>统一的小加载动图（放在站点根目录的 assets\ 下）。</summary>
    public const string FileName = "softwareload.gif";

    /// <summary>
    /// 软件加载时正中间那张大图。
    ///
    /// ★ 为什么文件名带 -hd：网站导航栏右上角那只小猫用的是**同一张图**
    ///   （public/index.html 等 15 个页面，按 68×68 原样显示、只要几十 KB），
    ///   而软件这边要在选面板里按 236×236 显示，68×68 放大会糊。
    ///   两个用途各用各的文件，互不牵连：网站继续用小图，软件取这张 -hd（473×473）。
    /// </summary>
    public const string SplashFileName = "black-rainbow-cat-hd.gif";

    /// <summary>加减分通知窗左侧紧贴的那张动图。</summary>
    public const string NoticeFileName = "Flirting-Dog.gif";

    /// <summary>
    /// 任一张图下载结束（成功或失败）时触发一次，参数是**文件名**。
    ///
    /// ★ 带文件名是有意的：界面据此只重载"真正用到那张图"的控件 ——
    ///   启动时四张图会依次下载完，若无差别地全体通知，每个加载图控件
    ///   都要把 GIF 重解码好几遍（GIF 解码是每帧都得走一遍的活）。
    /// </summary>
    public static event EventHandler<string>? Changed;

    /// <summary>统一小动图在服务器上的完整地址。</summary>
    public static string RemoteUrl => RemoteUrlOf(FileName);

    /// <summary>统一小动图的本机缓存路径（未必存在）。</summary>
    public static string CachePath => Path.Combine(CacheDir, FileName);

    /// <summary>启动大图在服务器上的完整地址。</summary>
    public static string SplashRemoteUrl => RemoteUrlOf(SplashFileName);

    /// <summary>启动大图的本机缓存路径（未必存在）。</summary>
    public static string SplashCachePath => Path.Combine(CacheDir, SplashFileName);

    /// <summary>通知动图在服务器上的完整地址。</summary>
    public static string NoticeRemoteUrl => RemoteUrlOf(NoticeFileName);

    /// <summary>通知动图的本机缓存路径（未必存在）。</summary>
    public static string NoticeCachePath => Path.Combine(CacheDir, NoticeFileName);

    private static string RemoteUrlOf(string fileName) => AuthApi.BaseUrl + "/assets/" + fileName;

    private static string CacheDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppPaths.FolderName, "assets");

    /// <summary>把统一小动图拉一遍。失败不影响使用（界面会用本机已有的那张）。</summary>
    public static Task PrepareAsync() => DownloadAsync(FileName, CachePath);

    /// <summary>把启动大图拉一遍。失败不影响使用（界面会用本机已有的那张）。</summary>
    public static Task PrepareSplashAsync() => DownloadAsync(SplashFileName, SplashCachePath);

    /// <summary>把通知动图拉一遍。失败不影响使用（界面会用本机已有的那张）。</summary>
    public static Task PrepareNoticeAsync() => DownloadAsync(NoticeFileName, NoticeCachePath);

    /// <summary>
    /// 取某张图在本机**可用**的路径：本机缓存 → 程序自带 assets\ 同名文件 → null（都没有）。
    /// ★ 调用方拿到 null 时要能优雅退化（例如通知窗就不显示左侧那张图），
    ///   而不是留一块空白或者抛异常。
    /// </summary>
    public static string? LocalPath(string fileName)
    {
        try
        {
            var cached = Path.Combine(CacheDir, fileName);
            if (File.Exists(cached)) return cached;

            var bundled = Path.Combine(AppContext.BaseDirectory, "assets", fileName);
            return File.Exists(bundled) ? bundled : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把一张图拉到本机缓存。几张图走的是同一段逻辑，只是文件名不同。</summary>
    private static async Task DownloadAsync(string fileName, string cachePath)
    {
        try
        {
            if (LocalDemoBackend.Enabled || string.IsNullOrWhiteSpace(AuthApi.BaseUrl))
            {
                return;
            }

            Directory.CreateDirectory(CacheDir);

            // ★ 文件名可以带子目录（例如选身份那张在 avatars\ 下）：
            //   缓存里的那层文件夹也得先建出来，否则写 .tmp 时会失败。
            var folder = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var bytes = await http.GetByteArrayAsync(RemoteUrlOf(fileName)).ConfigureAwait(false);
            if (bytes.Length == 0) return;

            // 先写 .tmp 再换过去：下载中途断网也不会把上一份好图弄坏
            var temp = cachePath + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
            File.Move(temp, cachePath, overwrite: true);
        }
        catch
        {
            // 拉不到就用本机已有的（或程序自带的那张）
        }
        finally
        {
            try { Changed?.Invoke(null, fileName); } catch { }
        }
    }
}
