using System;
using System.Threading.Tasks;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace HensieyeQuant.Views;

/// <summary>
/// 「开发人员 | 主要贡献者」这一层（界面见 CreditsPanel.xaml）
/// —— 登录页左下角那个链接点开的那一层。
///
/// ★★ 现在的样子（2026-11-26 按用户要求改）：
///     ① **黑屏**：整个窗口变成黑底白字（"像电影院那样"，不跟随系统深浅色主题）；
///     ② **一屏放完**：所有名单**同时**显示，四列并排，不轮播、不滚动、不需要等；
///        版式的缩放交给 XAML 里的 Viewbox（窗口小了整体等比缩小，永不溢出）；
///     ③ **片尾曲**：<see cref="MusicUrl"/>（服务器上的 suger.mp3），
///        右上角那个原生按钮可以在播放 / 停止之间切（见 <see cref="Music_Click"/>）；
///     ④ **片尾图**：<see cref="PosterUrl"/>（服务器上的 public/assets/p/1.jpg），
///        显示在**右侧固定槽位**里 —— 它不再盖住名单，有没有它版式都一样。
///
/// ★ 曾经有过、现在**已经去掉**的两段：
///     · 开页先铺满放一段视频（public/videos/me.MOV）—— 用户要求"只放字幕"；
///     · 一组一组出字幕（每组 5 秒、淡入淡出）—— 用户要求"全部放到一个屏幕里"。
///   所以这一层现在**没有视频、也没有轮播计时器**，打开即是完整的一屏。
///
/// ★ 退出这一层的三条路：右上角「关闭」、Esc、以及登录层被卸下树时（见 Unloaded）。
///   ★ Esc 走的是 <c>AddHandler</c> 挂在整棵树上（键盘焦点可能停在任意控件上，
///     光靠 UserControl 自己的 KeyDown 是收不到的）。
/// </summary>
public sealed partial class CreditsPanel : UserControl
{
    /// <summary>
    /// 片尾曲的地址：服务器上的 <c>public/audios/suger.mp3</c>。
    /// ★ 用的是**真实路径**，不是页面那套 base64 地址 ——
    ///   base64 那套只用于 pages 下的页面，静态资源本来就按真实路径提供
    ///   （见 Services/LoadingAssets 的 RemoteUrl 也是这个形状）。
    /// ★ 服务器上还没有这个文件时：播放会失败并写一行日志，名单照常显示。
    /// </summary>
    private const string MusicUrl = AuthApi.BaseUrl + "/public/audios/suger.mp3";

    /// <summary>
    /// 片尾图的地址：服务器上的 <c>public/assets/p/1.jpg</c>（右侧那个槽位里显示）。
    /// ★ 大小写要**一模一样**：服务器是 Linux，文件名区分大小写。
    /// ★ 用 JPG 而不是 HEIC：HEIC 在 Windows 上要装「HEIF 图像扩展 / HEVC 视频扩展」
    ///   才解得开（教室机器基本都没有），JPG 是系统自带的解码器，一定打得开。
    /// </summary>
    private const string PosterUrl = AuthApi.BaseUrl + "/public/assets/p/1.jpg";

    /// <summary>放片尾曲的那个对象 —— **只出声、不出画面**，所以用 MediaPlayer 而不是 MediaPlayerElement。</summary>
    private MediaPlayer? _music;

    /// <summary>这一层这会儿是不是露着（片尾图下载完成时要靠它判断还要不要显示）。</summary>
    private bool _showing;

    /// <summary>用户想让音乐响着吗（右上角那个按钮切的就是它）。</summary>
    private bool _musicWanted = true;

    /// <summary>片尾图的下载任务（打开这一层时就开始下，不挡名单显示）。</summary>
    private Task? _posterPrefetch;

    public CreditsPanel()
    {
        InitializeComponent();

        // 这一层被卸下树（登录窗关了、或登录层整体被替换）→ 停音乐、放掉播放器
        Unloaded += (_, _) => Release();
    }

    /// <summary>XAML 里 {x:Bind L('key')} 的入口（与其它页面同一套）。</summary>
    public string L(string key) => Loc.T(key);

    // ============================================================
    //  开 / 关
    // ============================================================

    /// <summary>
    /// 露出这一层：黑屏 + 名单**一次全部显示** + 开始放片尾曲。
    /// ★ 名单不再需要"点亮第一组"之类的动作：XAML 里就是全部可见的，
    ///   缩放由 Viewbox 负责，代码这里只填运行期的几行信息、把片尾图准备好。
    /// </summary>
    public void Show()
    {
        try
        {
            _showing = true;

            Visibility = Visibility.Visible;
            UpdateLayout();

            // Esc：挂在**整棵树**上（键盘焦点可能停在任意控件上，光靠自己的 KeyDown 收不到）
            AddHandler(KeyDownEvent, new KeyEventHandler(OnKeyDown), handledEventsToo: true);

            FillInfo();          // 「关于这个软件」那几行（版本 / 团队 / 版权 / 网址）
            LoadPoster();        // 片尾图：有缓存就直接摆上，没有就后台下（不挡名单）

            _musicWanted = true;                       // 每次打开都从"放"起步
            UpdateMusicButton(playing: true);
            StartMusic();
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("开发者页面打不开（不影响登录）", ex);
        }
    }

    /// <summary>
    /// 收起这一层：停音乐、摘掉 Esc 监听。
    /// ★★ 声音必须在离开这一层的那一刻断掉，否则用户回到登录页、甚至进了主界面，
    ///    背景里还在响。
    /// </summary>
    public void Hide()
    {
        try
        {
            _showing = false;
            Visibility = Visibility.Collapsed;

            HidePoster();

            StopMusic();

            RemoveHandler(KeyDownEvent, new KeyEventHandler(OnKeyDown));
        }
        catch
        {
            // 收不起来不影响别的（最多是留在黑屏上，还能再点一次关闭）
        }
    }

    /// <summary>整个面板被丢掉时：停音乐并把播放器放掉（媒体对象不该留在后台）。</summary>
    private void Release()
    {
        Hide();

        try { _music?.Dispose(); } catch { }

        _music = null;
    }

    /// <summary>
    /// 语言换了：这一层里的按钮文字是 {x:Bind} 取的（只在加载时算一次），
    /// 要外壳喊一声才会重算（见 LoginView.ReapplyLanguage）。
    /// ★ 音乐按钮的字还要按"现在是不是在播"再刷一次；
    ///   「关于这个软件」那几行也重填一遍（它们同样是运行期取词的）。
    /// </summary>
    public void ReapplyLanguage()
    {
        try { Bindings.Update(); } catch { }

        UpdateMusicButton(_musicWanted);
        FillInfo();
    }

    /// <summary>
    /// 填「关于这个软件」那几行。
    ///
    /// ★ 版本 / 团队 / 版权取自 <see cref="Legal"/> —— 与登录页右下角那两行
    ///   **同一份数据**（文案在 Strings/*.json 的 legal.* 里）。
    /// ★ 网址取自 <see cref="AuthApi.BaseUrl"/>（软件连的就是这个站点）。
    /// ★ 每次 Show / 换语言都重填一次，所以它永远跟着当前语言走。
    /// </summary>
    private void FillInfo()
    {
        try
        {
            InfoVersion.Text = Legal.NoteText;            // 例如"版本 1.0.1 · 恒惜软件团队"
            InfoRights.Text = Legal.RightsText;           // 例如"© 2026 Hensieye　保留所有权利"
            InfoSupport.Text = Loc.T("credits.support");  // 反馈入口提示
            InfoSite.Text = AuthApi.BaseUrl.Replace("https://", "").Replace("http://", "");
        }
        catch
        {
            // 填不出来就留空（少两行不影响什么）
        }
    }

    // ============================================================
    //  片尾图（右侧固定槽位；有没有它版式都一样）
    // ============================================================

    /// <summary>
    /// 片尾图在本机的缓存文件（与 Services/LoadingAssets 那几张图放同一个文件夹）。
    ///
    /// ★★ 为什么要**先下到本机再显示**，而不是直接给 BitmapImage 一个网址：
    ///   · 一是"下载"这件事能**留痕迹** —— 成功/失败、多少字节、HTTP 状态，全都写进日志，
    ///     用户不在现场也能查（直接给网址时，加载失败有时是**一声不响**的）；
    ///   · 二是解图走**本机文件** —— 与通知窗、头像那几张图同一套做法，最稳；
    ///   · 三是同一台机器上只下一次（下一次打开这一页直接用缓存）。
    /// </summary>
    private static string PosterCachePath =>
        System.IO.Path.Combine(StartupLog.Dir, "assets", "credits-poster.jpg");

    /// <summary>
    /// 准备片尾图：缓存里有就直接显示；没有就后台下一份，下好了再摆上。
    /// ★ 全程**不挡名单**：下载是异步的，槽位固定 200×300，图来晚了也不会让版式跳动。
    /// </summary>
    private void LoadPoster()
    {
        try
        {
            HidePoster();

            if (Poster.Source is not null)
            {
                // 上一轮已经解过一次（同一份缓存）：直接摆出来，不重复解码
                Poster.Visibility = Visibility.Visible;
                return;
            }

            if (System.IO.File.Exists(PosterCachePath))
            {
                StartupLog.Write("片尾图：用本机缓存显示 " + PosterCachePath);
                ShowCachedPoster();
                return;
            }

            StartupLog.Write("片尾图：本机还没有，开始下载 " + PosterUrl);
            _posterPrefetch = Task.Run(DownloadPosterAsync);
            _ = DisplayPosterAfterDownloadAsync();
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("片尾图没显示出来（不影响名单）", ex);
        }
    }

    /// <summary>
    /// 把片尾图下到本机缓存（先写 .tmp 再换过去：下到一半断网不会弄坏上一份好图）。
    /// ★ 这条路**全程留痕**：成功写"已下好 N 字节"，失败写异常（含 HTTP 状态）。
    /// </summary>
    private async Task DownloadPosterAsync()
    {
        try
        {
            var path = PosterCachePath;
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);

            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var bytes = await http.GetByteArrayAsync(PosterUrl).ConfigureAwait(false);

            if (bytes.Length == 0)
            {
                StartupLog.Write("片尾图：服务器回了 0 字节 ← " + PosterUrl);
                return;
            }

            // ★★ 2026-11-27：先验一下**是不是真的 JPEG / PNG**，再写缓存。
            //    实情：服务器上的 public/assets/p/1.jpg 其实是 HEIC
            //    （文件头 00 00 00 24 + "ftypheic"，扩展名和 Content-Type 都写着 jpg）——
            //    Windows 10 不自带 HEIF 解码器，存下来也解不开，
            //    日志里只留下一句空空的"片尾图解不开 →"。
            //    这里当场认出来、写清楚是什么容器，并且**不写缓存**（别把缓存污染了）。
            if (SniffImageKind(bytes) is null)
            {
                StartupLog.Write("片尾图：服务器给的不是 JPEG/PNG（" + SniffContainerHint(bytes)
                                 + "），不写缓存 ← " + PosterUrl);
                return;
            }

            var temp = path + ".tmp";
            await System.IO.File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
            System.IO.File.Move(temp, path, overwrite: true);

            StartupLog.Write("片尾图：已下好 " + bytes.Length + " 字节 → " + path);
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("片尾图没下下来：" + PosterUrl, ex);
        }
    }

    /// <summary>
    /// 等下载收尾，然后把图摆进右侧槽位；没下到就**什么都不显示**（这一格空着）。
    /// ★ 从 UI 线程 await，回到 UI 线程再碰控件。
    /// ★ 用户已经关掉这一层（_showing = false）时什么都不做。
    /// </summary>
    private async Task DisplayPosterAfterDownloadAsync()
    {
        try
        {
            var download = _posterPrefetch;
            if (download is not null)
            {
                try { await download; } catch { }
            }

            if (!_showing) return;

            if (!System.IO.File.Exists(PosterCachePath)) return;

            ShowCachedPoster();
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("片尾图没能显示（不影响名单）", ex);
        }
    }

    /// <summary>把本机缓存那张图摆到右侧槽位（解不开时由 Poster_ImageFailed 兜底）。</summary>
    private void ShowCachedPoster()
    {
        try
        {
            Poster.Source = new BitmapImage(new Uri(PosterCachePath));
            Poster.Opacity = 1;
            Poster.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("片尾图没能显示（不影响名单）", ex);
        }
    }

    /// <summary>把片尾图收起来（★ 不清 Source：同一份缓存下次打开直接复用，不重复解码）。</summary>
    private void HidePoster()
    {
        try
        {
            Poster.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // 收不起来也不影响别的
        }
    }

    /// <summary>
    /// 图片**解码**失败（文件下来了但打不开：格式不对 / 文件坏了 / 权限）。
    /// ★ 只记日志，**屏幕上不提示**（这一格就空着）。
    /// ★ 下载那一步的失败不在这里 —— 那个在 DownloadPosterAsync 里就记下了。
    /// </summary>
    private void Poster_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        try
        {
            StartupLog.Write("片尾图解不开：" + PosterCachePath + " → " + e.ErrorMessage);
        }
        catch
        {
            // 记不下来也不能影响界面
        }

        // ★★ 2026-11-27：解不开就把这一份缓存**删掉**。
        //    原来的做法是"缓存文件在就直接用"—— 一旦某天下到一张解不开的图
        //    （例如服务器把 HEIC 改名成 .jpg），这台机器以后**每次**打开片尾页
        //    都拿它解码、每次都失败；管理员在服务器上换了好图也不会生效。
        //    删掉之后，下次打开会重新下载，换图能自动恢复。
        try
        {
            Poster.Source = null;

            if (System.IO.File.Exists(PosterCachePath))
            {
                System.IO.File.Delete(PosterCachePath);
                StartupLog.Write("片尾图：坏缓存已删除，下次打开重新下载");
            }
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("片尾图的坏缓存没删掉（不影响名单）", ex);
        }
    }

    /// <summary>
    /// 看文件头判断是不是 Windows **自带解码器**打得开的格式（JPEG / PNG）。
    /// 认不出来返回 null —— 上层据此拒绝写缓存。
    /// </summary>
    private static string? SniffImageKind(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return "jpeg";
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50
            && data[2] == 0x4E && data[3] == 0x47) return "png";
        return null;
    }

    /// <summary>
    /// 认不出来时给日志留个线索。
    /// ★ HEIC / AVIF / MP4 都是 ISO BMFF，brand 就写在 "ftyp" 后面 4 个字节，
    ///   日志里带上它，一眼就能看出是"格式不对"而不是"网络不好"。
    /// </summary>
    private static string SniffContainerHint(byte[] data)
    {
        if (data.Length >= 12 && data[4] == (byte)'f' && data[5] == (byte)'t'
            && data[6] == (byte)'y' && data[7] == (byte)'p')
        {
            var brand = System.Text.Encoding.ASCII.GetString(data, 8, 4).Trim();
            return "ISO BMFF / ftyp=" + brand + "，多半是 HEIC 或 AVIF";
        }

        var head = BitConverter.ToString(data, 0, Math.Min(8, data.Length));
        return "文件头 " + head;
    }

    // ============================================================
    //  片尾曲
    // ============================================================

    private void StartMusic()
    {
        try
        {
            _music ??= CreatePlayer();

            _music.Source = MediaSource.CreateFromUri(new Uri(MusicUrl));
            _music.Play();

            UpdateMusicButton(playing: true);
        }
        catch (Exception ex)
        {
            // 服务器上还没传这首曲子 / 断网 / 解码不了 —— 只记一笔，名单照常显示
            StartupLog.WriteException("片尾曲没播起来（不影响名单）", ex);
        }
    }

    private void StopMusic()
    {
        try { _music?.Pause(); } catch { }

        // 按钮回到"正在播"的样子：下次打开是一首新曲，从「关闭音乐」起步
        _musicWanted = true;
        UpdateMusicButton(playing: true);
    }

    /// <summary>
    /// 建播放器：只出声、不出画面。
    ///
    /// ★★ IsLoopingEnabled = false：曲子只放一遍 —— "片尾曲 + 一屏名单"是一次收场。
    /// ★ MediaEnded：曲子放完 → 按钮回到「播放音乐」。
    /// ★ MediaFailed：记一行日志。服务器上 <c>public/audios/suger.mp3</c> 还没传时，
    ///   表现就是"名单在显示、但没有声音"，有那一行日志就能立刻看出是文件不在。
    /// </summary>
    private MediaPlayer CreatePlayer()
    {
        var player = new MediaPlayer
        {
            AudioCategory = MediaPlayerAudioCategory.Media,
            IsLoopingEnabled = false,
        };

        player.MediaEnded += (_, _) =>
        {
            // 曲子放完：按钮回到"可以再放一遍"的样子（点它就从头上再放）
            try
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    _musicWanted = false;
                    UpdateMusicButton(playing: false);
                });
            }
            catch
            {
                // 刷不出来不影响什么
            }
        };

        player.MediaFailed += (_, args) =>
        {
            try
            {
                StartupLog.Write("片尾曲播放失败：" + MusicUrl + " → " + args.ErrorMessage);
            }
            catch
            {
                // 记不下来也不能影响界面
            }
        };

        return player;
    }

    /// <summary>
    /// 右上角那个按钮：在"放"与"停"之间切。
    /// ★ 拨到"放"时用 <c>Play()</c> 而不是重新设 Source —— 它会从暂停处接着放，
    ///   不重新下载、不从头开始。
    /// </summary>
    private void Music_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_music is null) return;

            _musicWanted = !_musicWanted;

            if (_musicWanted) _music.Play();
            else _music.Pause();

            UpdateMusicButton(_musicWanted);
        }
        catch
        {
            // 切不过去就保持原状（按钮文字也不动）
        }
    }

    /// <summary>
    /// 把按钮刷成"当前状态该说的话"：
    /// 正在播 → 「关闭音乐」（点它是关）；已停 → 「播放音乐」（点它是开）。
    /// </summary>
    private void UpdateMusicButton(bool playing)
    {
        try
        {
            MusicText.Text = Loc.T(playing ? "credits.musicOff" : "credits.musicOn");
            MusicIcon.Glyph = playing ? "\uE74F" : "\uE767";     // Mute / Volume
        }
        catch
        {
            // 刷不出来不影响播放本身
        }
    }

    // ============================================================
    //  按钮 / 键盘
    // ============================================================

    /// <summary>
    /// 右上角那个「返回」：收起这一层，回到**打开它的那个界面**。
    /// ★ 行为与以前的「关闭」完全一样（都是 <see cref="Hide"/>）——
    ///   这一层是覆盖层，收起来露出的自然就是原来那一屏。
    /// </summary>
    private void Close_Click(object sender, RoutedEventArgs e) => Hide();

    /// <summary>Esc = 返回（与右上角那个「返回」是同一件事）。</summary>
    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape) return;

        e.Handled = true;
        Hide();
    }
}
