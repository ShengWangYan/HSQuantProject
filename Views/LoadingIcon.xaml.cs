using System;
using System.IO;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace HensieyeQuant.Views;

/// <summary>
/// 软件里的「加载图」控件：一张会动的 GIF + 一句可选说明。
///
/// 两种用法（同一个控件，靠 UseSplash 切换，别的地方一个字都不用改）：
///   · 默认            —— 全软件统一那张小加载动图
///                        &lt;站点根&gt;/assets/softwareload.gif（登录界面、选面板、页内加载）
///   · UseSplash=true  —— 软件加载时显示在**正中间**的那张大图
///                        &lt;站点根&gt;/assets/black-rainbow-cat-hd.gif（启动加载层）
///
/// ★ 动图来自**服务器**（见 Services/LoadingAssets）：下载到本机缓存后按文件路径加载；
///   连不上服务器时回退到程序自带的 assets\ 同名文件，至少还有一张图在动。
///
/// ★ 为什么用 Image 直接加载 GIF，而不是自己写动画：
///   多帧播放由 Image 控件（系统解码器）自己推进 —— 没有 Storyboard、
///   没有帧计时器、没有自绘，全部是原生控件行为。
///
/// ★ 清晰度与流畅度（2026-10 修：选面板那只小猫又糊又卡）：
///   原因有三条，都在这一个类里解决：
///
///   1) 服务器上那张图只有 68×68，界面却按 236×236 显示 —— 放大 3.5 倍必然糊。
///      现在启动大图改用 473×473 的 -hd 版本（见 LoadingAssets.SplashFileName）。
///
///   2) 取图时会在「本机缓存」与「程序自带」两版里挑**像素更多**的那张（见 Sharper）：
///      服务器图万一又被换成小图，也不会把清晰的那张顶掉。
///
///   3) 用 BitmapImage.DecodePixelWidth（Logical）**按显示尺寸解码**：
///      缩放交给系统解码器一次做完，而不是每帧在渲染时重采样 ——
///      既清楚（解码器缩放质量远好于实时拉伸），也省 CPU（帧缓冲小一个量级）。
///
///   另外：只在「自己用到的那张图」下载完成时才重新解码（见 OnAssetsChanged）。
///   以前任意一张图下载完，所有加载图控件都会把 GIF 重解码一遍。
/// </summary>
public sealed partial class LoadingIcon : UserControl
{
    /// <summary>连不上服务器时用的自带小动图（与 ico 一样随程序输出）。</summary>
    public const string FallbackFileName = "icons.gif";

    /// <summary>
    /// 连不上服务器时用的自带大图（同样随程序输出）。
    /// ★ 服务器那张叫 black-rainbow-cat-hd.gif，自带这张沿用老名字 black-rainbow-cat.gif ——
    ///   两者只是文件名不同（见 SplashPath 的说明），所以这里各是各的常量。
    /// </summary>
    public const string SplashFallbackFileName = "black-rainbow-cat.gif";

    /// <summary>解码尺寸上限：再大也没意义，顺带挡住异常值。</summary>
    private const int MaxDecodeSize = 2048;

    private bool _useSplash;
    private bool _loaded;

    public LoadingIcon()
    {
        InitializeComponent();

        // 下载完成（或失败）后重新加载一次：启动时图可能还没拉下来
        LoadingAssets.Changed += OnAssetsChanged;

        // ★ 首次解码放在 Loaded：XAML 里的 IconSize / UseSplash 是在构造函数
        //   之后才赋上去的，构造函数里解码会先用默认的 96 尺寸解一遍（白解）。
        Loaded += (_, _) =>
        {
            _loaded = true;
            Reload();
        };
    }

    /// <summary>图标边长（像素）。默认 96；小动图原图 80×80，所以 160 = 2×、40 = 0.5× 都不糊。</summary>
    public double IconSize
    {
        get => Gif.Width;
        set
        {
            if (Math.Abs(Gif.Width - value) < 0.01) return;

            Gif.Width = value;
            Gif.Height = value;

            // 尺寸变了就要按新尺寸重新解码（解码尺寸跟着显示尺寸走）
            if (_loaded) Reload();
        }
    }

    /// <summary>图标下面的说明文字（例如"正在登录…"）。空字符串 = 只显示动图，不占位置。</summary>
    public string Caption
    {
        get => CaptionText.Text;
        set
        {
            CaptionText.Text = value;
            CaptionText.Visibility = string.IsNullOrWhiteSpace(value)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
    }

    /// <summary>
    /// true = 用软件加载时那张大图（black-rainbow-cat-hd.gif）；
    /// false（默认）= 用全软件统一那张小加载动图。
    /// ★ 在 XAML 里写 UseSplash="True" 也生效：这里的 setter 会立刻重新取一次图。
    /// </summary>
    public bool UseSplash
    {
        get => _useSplash;
        set
        {
            if (_useSplash == value) return;

            _useSplash = value;
            Reload();
        }
    }

    /// <summary>本机缓存里那张小图的路径；没有则回退到自带的 icons.gif；都没有返回 null。</summary>
    public static string? CurrentPath() =>
        Sharper(Existing(LoadingAssets.CachePath), Existing(Bundled(FallbackFileName)));

    /// <summary>
    /// 启动大图的路径：本机缓存 → 程序自带那张 → 都没有就退回统一小动图。
    /// 最后那一层是有意的：宁可显示小加载图，也不要空着一块。
    /// </summary>
    public static string? SplashPath() =>
        Sharper(Existing(LoadingAssets.SplashCachePath), Existing(Bundled(SplashFallbackFileName)))
        ?? CurrentPath();

    /// <summary>程序自带 assets\ 下的文件路径（未必存在）。</summary>
    private static string Bundled(string fileName) =>
        Path.Combine(AppContext.BaseDirectory, "assets", fileName);

    private static string? Existing(string path)
    {
        try
        {
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>当前控件关心的那张图在服务器上的文件名（下载事件据此过滤）。</summary>
    private string WatchedFileName =>
        _useSplash ? LoadingAssets.SplashFileName : LoadingAssets.FileName;

    /// <summary>
    /// 在两版图里挑**像素更多**的那张。
    ///
    /// ★ 为什么需要：服务器上那张图曾经比程序自带的还小（68×68 vs 473×473），
    ///   缓存一覆盖就变糊 —— 界面上的表现是"先清楚一下，然后糊掉"。
    ///   现在即使服务器换回小图，也不会把清晰的那张顶掉；
    ///   而服务器换成同尺寸或更大的新图时，照旧以服务器为准（内容更新不受影响）。
    /// </summary>
    private static string? Sharper(string? a, string? b)
    {
        if (a is null) return b;
        if (b is null) return a;

        var pa = PixelSize(a);
        var pb = PixelSize(b);
        return (long)pb.Width * pb.Height > (long)pa.Width * pa.Height ? b : a;
    }

    /// <summary>
    /// 只读文件头 10 字节拿 GIF 的逻辑屏幕尺寸（不经过解码器，几乎零开销）。
    /// GIF87a / GIF89a 的格式：偏移 6-7 是小端宽、8-9 是小端高。
    /// </summary>
    private static (int Width, int Height) PixelSize(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var head = new byte[10];
            if (fs.Read(head, 0, head.Length) < head.Length) return (0, 0);

            return (head[6] | (head[7] << 8), head[8] | (head[9] << 8));
        }
        catch
        {
            return (0, 0);
        }
    }

    private void OnAssetsChanged(object? sender, string fileName)
    {
        // ★ 只关心自己用到的那张：任意一张图下载完都重解码的话，
        //   启动时几张图会让每个控件白白重解码好几遍。
        if (!string.Equals(fileName, WatchedFileName, StringComparison.OrdinalIgnoreCase)) return;

        // 下载是在后台线程完成的，换图必须回到界面线程
        try
        {
            DispatcherQueue.TryEnqueue(Reload);
        }
        catch
        {
        }
    }

    private void Reload()
    {
        try
        {
            var path = _useSplash ? SplashPath() : CurrentPath();

            if (path is null)
            {
                Gif.Source = null;
                return;
            }

            // ★ 解码尺寸 = 显示尺寸（Logical：系统会按屏幕 DPI 自动换算成物理像素）。
            //   缩放由解码器一次做完，渲染时接近 1:1 —— 清楚，而且每帧的开销小得多。
            var side = double.IsNaN(Gif.Width) || Gif.Width <= 0
                ? 96
                : (int)Math.Round(Gif.Width);
            side = Math.Clamp(side, 1, MaxDecodeSize);

            var image = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Logical,
                DecodePixelWidth = side,
            };

            // ★ 必须让 UriSource 指向 .gif 文件本身：
            //   Image 只对"指向动图的图片源"播放多帧；先用流解成单帧再交给它，
            //   得到的是一张静止图。
            image.UriSource = new Uri(path);
            Gif.Source = image;
        }
        catch
        {
            // 图读不出来不影响界面：文字照样能用
        }
    }
}
