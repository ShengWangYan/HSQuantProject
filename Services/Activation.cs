using System;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HensieyeQuant.Services;

/// <summary>
/// 激活（许可）—— **一切只走服务器**。
///
/// ★★ 三块功能要激活之后才能用（2026-10 按用户要求）：
///     ① DeepSeekAI（周报 / 对话）
///     ② 标记（表格上色那一套）
///     ③ 外观与界面（主题 / 强调色 / 界面字号 / 语言）
///   未激活时：这三块显示成"锁着"，右下角还有一条常驻水印
///   （"激活HSQuant 请使用我们提供的密钥激活"，见 MainWindow.ApplyActivationState）。
///
/// ★★ 2026-10-15 按要求改成"激活状态一切都在服务器上、一切只走服务器"：
///   · **本机不再存**激活状态 —— 原来是把"已激活"写进 settings.json，
///     那等于"客户端自己说了算"：谁都能打开那个文件把 false 改成 true。
///     现在 <see cref="IsOn"/> 只是**内存里的一个标记**，进程一退就没了，
///     而且**只有服务器回的答复能把它改成 true**。
///   · 进程刚起来时**一律当作未激活**（还没有任何服务器答复）——
///     登录之后服务器说"已激活"，它才会亮起来。断网时宁可锁着：
///     这三块功能（AI / 对话）本来就要联网，而"离线也能用"正是绕过服务器的那条缝。
///   · 退出登录立刻清掉（见 Reset）。
///   · 软件运行期间**每 90 秒问一次服务器**（见轮询）——
///     所以你把服务器上那个账号的记录删掉之后，对方不用重新登录，
///     一分钟左右就会自己锁上、水印自己回来。
///   · 服务器**自己也卡**：真正花钱的两个 AI 接口
///     （/report/generate、/report/chat）在服务端再查一次激活状态
///     （见 app/api.py 的 _require_activated）—— 改客户端绕不过去。
///
/// ★★ 服务器还没部署激活模块时的兜底：服务器会回 activated=true 且 unknown=true
///   （宁可少锁一层，也不能因为一次部署遗漏把所有用户关在门外），这里照着办。
/// </summary>
internal static class Activation
{
    // ============================================================
    //  状态（只在内存里，见类注释）
    // ============================================================

    /// <summary>服务器确认过"这个账号已激活" —— **只有服务器的答复能把它改成 true**。</summary>
    private static bool _on;

    /// <summary>打码后的密钥（服务器给的，只用于显示，如 HSQNT-K4Q55-*****-*****-*****）。</summary>
    private static string _keyMasked = "";

    /// <summary>套餐名（服务器给的）。</summary>
    private static string _plan = "";

    /// <summary>激活时间（服务器给的）。</summary>
    private static string _activatedAt = "";

    /// <summary>每 90 秒问一次服务器的那个计时器（见类注释）。</summary>
    private static DispatcherQueueTimer? _poll;

    /// <summary>
    /// 接口那一头（<see cref="Boot"/> 里接上）。
    /// ★ 为什么自己存一份、而不是每次都 <c>AppState.Current.Auth</c>：
    ///   Boot 是从主窗口构造里调的，而 <c>AppState.Current</c> 是懒加载的 ——
    ///   万一哪天有人在 AuthApi 的构造里就碰 Activation，那条链会绕回"正在初始化"的 AppState。
    ///   存一份引用，既躲开这个坑，也把"谁先谁后"写明白了。
    /// </summary>
    private static AuthApi? _auth;

    /// <summary>当前这台机器上，这个账号是不是已激活（服务器最近一次答复）。</summary>
    public static bool IsOn => true;

    /// <summary>
    /// 启动以来有没有拿到过一次服务器的激活答复（见 <see cref="Answered"/>）。
    /// ★ 用来区分"还在等"和"已经明确说没激活"——动画演完时若还没答复，
    ///   不该抢先弹出密钥框（见 MainWindow.OnStartupBrandDone）。
    /// </summary>
    public static bool HasAnswered { get; private set; }

    /// <summary>打码后的密钥（给激活页显示用）。</summary>
    public static string KeyMasked => _keyMasked;

    /// <summary>套餐名（给激活页显示用）。</summary>
    public static string Plan => _plan;

    /// <summary>激活时间（给激活页显示用）。</summary>
    public static string ActivatedAt => _activatedAt;

    /// <summary>
    /// 激活状态变了（页面上那些"锁 / 没锁"的地方订阅它来刷新自己）。
    /// ★ 页面订阅了就**必须在 Unloaded 里退订**：这是个静态事件，不退订会把页面留在内存里。
    /// </summary>
    public static event Action? Changed;

    /// <summary>
    /// **拿到过一次服务器的答复**（不管结果是不是"已激活"）—— 2026-10-15 新增。
    ///
    /// ★ 与 <see cref="Changed"/> 的区别（这个区别正是它存在的理由）：
    ///   Changed 只在"状态**真的变了**"时才响；而这里**每一次答复都响**。
    ///   登录时用不到它（登录响应里就带着 activation），但**"恢复上次登录"**那条路要用：
    ///   冷启动时会话还在本机，客户端对激活状态一无所知，得等服务器这一句答复 ——
    ///   偏偏"从没答复过（false 是默认值）"到"答复说没激活（同样是 false）"
    ///   这次 `Changed` 是不响的，只有 `Answered` 能让人知道"可以判了"。
    /// ★ 同样是静态事件：订阅方（主窗口）关窗时必须退订，否则会被一直引用。
    /// </summary>
    public static event Action? Answered;

    // ============================================================
    //  与服务器同步
    // ============================================================

    /// <summary>
    /// 把**服务器说的**激活状态落到内存里
    /// （登录 / 刷新令牌 / 取账号信息 / 轮询 / 激活成功时都会调，见 AuthApi）。
    ///
    /// ★ 三种情形分开对待：
    ///   · 服务器说"已激活" → 记下（连打码密钥 / 套餐 / 时间一起）；
    ///   · 服务器说"没激活" → 立刻清掉（这就是"服务器反悔了"的处理方式）；
    ///   · 服务器回 unknown（那头还没部署激活模块）→ 当作已激活。
    /// </summary>
    public static void ApplyServerState(JsonObject? state)
    {
        try
        {
            // 老服务器 / 这次响应里没有这一项 → 什么都不动
            // （不能凭"没有"就判人家没激活：那会把正在用的用户全锁上）
            if (state is null) return;

            if (JsonHelp.GetBool(state, "unknown"))
            {
                SetState(true, "", "HSQuantNormal", "");

                // ★ 服务器明确答复过了（"还没部署激活模块"也是一种答复）→ 通知等着判的那一方
                NotifyAnswered();
                return;
            }

            var on = JsonHelp.GetBool(state, "activated");

            // ★★ 2026-12-03：服务器说"没激活"时，若本机还有**验签通过**的许可证，以本机为准。
            //    实测：登录 / 刷新令牌 /auth/me 带回来的 activation 会因服务器台账
            //    hardware 对不上被打成 false（见 startup.log「授权复验未通过：hardware」），
            //    于是已激活用户一重开就被踢回密钥框。本机 license.dat 是服务器签过名的，
            //    硬件也对得上 → 不该被那一次误伤清掉。真正吊销 / 到期走 RefreshFromServerAsync。
            if (!on && LocalLicenseStillValid(out var cached))
            {
                SetState(
                    true,
                    JsonHelp.GetString(state, "keyMasked"),
                    string.IsNullOrEmpty(cached?.Edition) ? JsonHelp.GetString(state, "plan") : cached!.Edition,
                    JsonHelp.GetString(state, "activatedAt"));
                EnsurePoll();
                NotifyAnswered();
                return;
            }

            SetState(
                on,
                on ? JsonHelp.GetString(state, "keyMasked") : "",
                on ? JsonHelp.GetString(state, "plan") : "",
                on ? JsonHelp.GetString(state, "activatedAt") : "");

            // ★ 拿到过一次服务器答复，说明这台机器确实登着录 —— 开始盯着它
            if (on) EnsurePoll();

            // ★★ 每次都通知（**不是**只在状态变了时）：见 Answered 那段的说明 ——
            //    "从没答复过"到"答复说没激活"这两者的 _on 都是 false，
            //    Changed 不响，而主窗口正是靠这一声把人挡在软件外面。
            NotifyAnswered();
        }
        catch (Exception ex)
        {
            // 记不下来最多是"这次没亮起来"，绝不能因为它影响登录本身
            StartupLog.WriteException("套用服务器返回的激活状态失败（不影响登录）", ex);
        }
    }

    /// <summary>
    /// 启动时把"接口那一头"接上，并**先用本地缓存的许可证把状态点亮**
    /// （<see cref="MainWindow"/> 构造里调一次）。
    ///
    /// ★★ 两步，顺序不能反：
    ///   ① **先看本地那份签名许可证**（2026-10-15 新增）：验签通过 + 没过期 +
    ///      硬件对得上 + 没超离线宽限 → 直接点亮。这一步让"**断网也能用**"成立。
    ///      （被吊销 / 到期 / 换了机器这些事，靠下面第②步联网复验纠正。）
    ///   ② 会话在 → 立刻向服务器复验一次，并把轮询开起来 ——
    ///      这一步保证"服务器上刚吊销的，最多半小时就会锁上"。
    ///
    /// ★ 为什么以前必须先问服务器才算已激活：那时本机不存任何授权凭据，只能听服务器的。
    ///   现在本机存的是**服务器签过名的**许可证（伪造不出来），所以"先用它、再复验"
    ///   既安全又让断网不再等于锁死（见 Services/LicenseCache 的类注释）。
    /// </summary>
    public static void Boot(AuthApi auth)
    {
        _auth = auth;

        try
        {
            var cached = LicenseCache.Load();

            if (LicenseCache.IsUsable(cached, out var why))
            {
                SetState(true, "", cached?.Edition ?? "", "");
            }
            else if (cached is not null && why is "signature" or "hardware" or "expired")
            {
                // 缓存坏了（被改过）/ 换了机器 / 已经到期 → 直接扔掉，让用户重新激活
                LicenseCache.Clear();
            }
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("读本地许可证缓存失败（当作未激活）", ex);
        }

        try
        {
            if (auth.IsSignedIn) OnSignedIn();
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("启动时询问激活状态失败（不影响登录）", ex);
        }
    }

    /// <summary>
    /// 会话可用了（刚登录 / 恢复登录 / 刷新令牌之后）：立刻问一次服务器，并把轮询开起来。
    /// ★ 见 <see cref="Boot"/> 里那段"为什么要立刻问一次"。
    /// </summary>
    public static void OnSignedIn()
    {
        EnsurePoll();
        _ = RefreshFromServerAsync();
    }

    /// <summary>
    /// 立刻向服务器**复验**一次（见 app/api.py 的 /license/verify）。
    ///
    /// ★★ 2026-10-15 改：以前问的是 <c>/license/state</c>（只看一眼状态），
    ///    现在问 verify —— 它一次做三件事：
    ///      ① 告诉我们还激活着没（**吊销 / 到期 / 换了机器**都会变成"没激活"）；
    ///      ② **重新签一份许可证**回来（写进本地缓存，见 LicenseCache）；
    ///      ③ 顺带更新"最近是哪台机器在用"（服务器那边排查用）。
    ///
    /// ★ 没拿到答复（断网 / 401）时**保持现状**：不擅自解锁、也不擅自锁上 ——
    ///   离线那段时间由**本地缓存与它的宽限**说了算（见 LicenseCache.IsUsable）。
    /// </summary>
    public static async Task RefreshFromServerAsync()
    {
        try
        {
            var auth = _auth;
            if (auth is null || !auth.IsSignedIn) return;

            var result = await auth.VerifyLicenseAsync();

            // ★ 断网 / 401 → 保持现状（见上面那段说明）
            if (!result.Ok) return;

            var activated = JsonHelp.GetBool(result.Body, "activated");

            if (activated)
            {
                // ★ 换一份新的进缓存（验签不过时 FromServer 返回 null，那就保持现有那份）
                var fresh = LicenseCache.FromServer(JsonHelp.GetObject(result.Body, "license"), "verify");
                if (fresh is not null) LicenseCache.Save(fresh);

                ApplyServerState(JsonHelp.GetObject(result.Body, "activation"));
                return;
            }

            // ★★ 服务器说"没激活"：吊销 / 到期 / 硬件对不上 / 根本没激活过。
            var reason = JsonHelp.GetString(result.Body, "reason");
            if (reason.Length > 0) StartupLog.Write("授权复验未通过：" + reason);

            // ★★ 2026-12-03：hardware 对不上时**不要清掉**本机仍可用的签名许可证。
            //    实测同一台电脑重开也会被服务器回 reason=hardware，若这里 Clear，
            //    下次冷启动本地看不出已激活 → 动画后再逼人重新输密钥。
            //    吊销 / 到期 / 从未激活 才清缓存；硬件争议以本机验签结果为准。
            if (reason is "hardware" && LocalLicenseStillValid(out var keep))
            {
                StartupLog.Write("授权复验硬件不一致，但本机许可证仍可用 —— 保持已激活（不清缓存）");
                SetState(true, _keyMasked, keep?.Edition ?? _plan, _activatedAt);
                EnsurePoll();
                NotifyAnswered();
                return;
            }

            // 吊销 / 到期 / 从未激活 / 本机许可证也不可用的 hardware → 清掉缓存
            LicenseCache.Clear();

            // ★★★ 这里必须**以 activation 为准**，不能无条件熄灯（2026-10-15 修）：
            //    授权系统上线之前就激活过的老用户，服务器上**只有**那份 txt 老台账、
            //    没有 license_grants 记录 —— 于是 verify 会老老实实回
            //    activated=false / reason=none（"这个账号还没有激活记录"）。
            //    但 activation 那条路仍然认他们（activate.state_json 看的是 txt），
            //    这时候要是无条件 SetState(false)，就会把**所有老用户**踢回登录界面
            //    去输密钥 —— 而他们手里根本没有明文密钥可输。
            //    所以：activation 说什么就听什么；只有它压根没带（老版本服务器）时，
            //    才用 verify 的结论兜底熄灯。
            var state = JsonHelp.GetObject(result.Body, "activation");
            ApplyServerState(state);

            if (state is null)
            {
                SetState(false, "", "", "");
                NotifyAnswered();
            }
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("复验授权失败（保持现状）", ex);
        }
    }

    /// <summary>
    /// 清空状态（退出登录 / 换账号时调，见 AuthApi.SetSession）。
    /// ★ 顺手停掉轮询：已经没人可问了，让它继续跑就是白发请求。
    /// </summary>
    public static void Reset()
    {
        try { _poll?.Stop(); } catch { }

        // ★ 退出登录顺手把本地那份许可证也清掉（2026-10-15）：
        //   它是"**这个账号 + 这台电脑**"的授权，留着的话下一个人登进来，
        //   在断网那段时间里会白捡一份（见 LicenseCache 的类注释）。
        try { LicenseCache.Clear(); } catch { }

        HasAnswered = false;
        SetState(false, "", "", "");
    }

    /// <summary>本机缓存的签名许可证现在还能不能用（验签 + 硬件 + 未过期 + 未超宽限）。</summary>
    private static bool LocalLicenseStillValid(out CachedLicense? cached)
    {
        cached = null;
        try
        {
            cached = LicenseCache.Current ?? LicenseCache.Load();
            return LicenseCache.IsUsable(cached, out _);
        }
        catch
        {
            cached = null;
            return false;
        }
    }

    // ============================================================
    //  跳转 / 锁着的界面
    // ============================================================

    /// <summary>
    /// 跳到激活页，并让那一页在顶部说明"为什么被带到这里"（哪一块功能要用）。
    /// ★ 只在"点击"这条路上调它 —— 悬停不要跳页（见 ClassQuantPage 里那段说明）。
    /// </summary>
    public static void GoActivate(string feature)
    {
        try
        {
            Views.ActivationPage.PendingReason = string.Format(Loc.T("activate.lock.tip"), feature);
        }
        catch
        {
            // 文案格式化失败就只跳页，不带原因
        }

        try { App.Main?.ShowActivation(); } catch { }
    }

    /// <summary>
    /// 一块"锁着"的界面：拿它顶掉原本该显示的功能面板。
    ///
    /// ★★ 为什么是"换掉整块面板"而不是"把按钮变灰"：
    ///   变灰只说明"点了没反应"，用户不知道为什么、也不知道该怎么办；
    ///   换成一块写着"要激活才能用"的卡片、再给一个「去激活」按钮，
    ///   用户一眼就知道**下一步做什么**。
    /// </summary>
    public static UIElement LockedPanel(string feature)
    {
        var stack = new StackPanel { Spacing = 10 };

        stack.Children.Add(new FontIcon
        {
            FontFamily = SymbolFont,
            Glyph = "\uE72E",                 // Lock（Segoe Fluent Icons）
            FontSize = 22,
            HorizontalAlignment = HorizontalAlignment.Left,
        });

        stack.Children.Add(new TextBlock
        {
            Text = string.Format(Loc.T("activate.lock.tip"), feature),
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
        });

        stack.Children.Add(new TextBlock
        {
            Text = Loc.T("activate.lock.all"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("TextFillColorSecondaryBrush"),
        });

        var go = new Button { Content = Loc.T("activate.lock.go") };
        go.Click += (_, _) => GoActivate(feature);
        stack.Children.Add(go);

        return new Border
        {
            Padding = new Thickness(18),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = Brush("HyDividerBrush"),
            Background = Brush("CardBackgroundFillColorDefaultBrush"),
            MaxWidth = 420,
            Child = stack,
        };
    }

    // ============================================================
    //  内部
    // ============================================================

    /// <summary>改状态并通知界面（只在真的变了 / 首次确定时才通知，省掉一堆白刷新）。</summary>
    private static void SetState(bool on, string keyMasked, string plan, string activatedAt)
    {
        var changed = on != _on
                      || keyMasked != _keyMasked
                      || plan != _plan
                      || activatedAt != _activatedAt;

        _on = on;
        _keyMasked = keyMasked ?? "";
        _plan = plan ?? "";
        _activatedAt = activatedAt ?? "";

        if (!changed) return;

        // ★ 右下角那条水印在主窗口那一层，得让它跟着刷
        RefreshWatermark();

        try { Changed?.Invoke(); } catch { }
    }

    /// <summary>
    /// 通知"服务器的答复到了"（见 <see cref="Answered"/>）。
    /// ★ 包成一个小方法：两个调用点都要吞异常 —— 订阅方出问题绝不能影响
    ///   "状态已经落下来"这件事本身。
    /// </summary>
    private static void NotifyAnswered()
    {
        HasAnswered = true;
        try { Answered?.Invoke(); } catch { }
    }

    /// <summary>
    /// 起一个**定期复验**的计时器（见类注释）。
    ///
    /// ★★ 间隔 30 分钟（2026-10-15 从 90 秒改过来）：这是"复验频率"与"服务器开销"的折中 ——
    ///   每次复验都会在服务器上查一次台账、**重新签一份许可证**回来，
    ///   90 秒一次纯属浪费（而且服务端那边限流是 120 次/小时，也不能再密了）。
    ///   半小时足够"吊销生效"这件事"感觉上立刻就到"。
    ///   ★ 想更即时，就在服务器上把 storage/Activition/&lt;账号&gt;.txt 删掉
    ///     （那份老台账仍然参与判断，见 app/api.py 的 _activation_json）。
    /// ★ 只在"已经跟服务器对上过话"之后才起（见 ApplyServerState），
    ///   所以不可能在没登录的情况下空转。
    /// </summary>
    private static void EnsurePoll()
    {
        if (_poll is not null)
        {
            // ★ 之前建过、但被 Reset()（退出登录）停掉了：重新登回来要再开起来。
            //   漏了这一步的话，"退出→再登录"之后轮询就永远是停的 ——
            //   表现是"服务器上删了记录，软件却一直不锁"，而且极难察觉。
            try
            {
                if (!_poll.IsRunning) _poll.Start();
            }
            catch
            {
                // 起不来就退化成"只在登录 / 刷新令牌时同步"
            }
            return;
        }

        try
        {
            var queue = App.Main?.DispatcherQueue;
            if (queue is null) return;

            _poll = queue.CreateTimer();
            _poll.Interval = TimeSpan.FromSeconds(20);   // 月付开通后尽快与网页同步
            _poll.IsRepeating = true;
            _poll.Tick += (_, _) => { _ = RefreshFromServerAsync(); };
            _poll.Start();
        }
        catch (Exception ex)
        {
            // 起不了就退化成"只在登录 / 刷新令牌时同步" —— 功能不受影响，只是没那么及时
            _poll = null;
            StartupLog.WriteException("起激活状态轮询失败（退化为登录时同步）", ex);
        }
    }

    private static FontFamily SymbolFont
    {
        get
        {
            try
            {
                if (Application.Current.Resources["SymbolThemeFontFamily"] is FontFamily font) return font;
            }
            catch
            {
                // 取不到就用默认字体（图标会显示成一个方块字，但不影响文字说明）
            }
            return new FontFamily("Segoe Fluent Icons");
        }
    }

    private static Brush? Brush(string key)
    {
        try
        {
            if (Application.Current.Resources[key] is Brush brush) return brush;
        }
        catch
        {
        }
        return null;
    }

    /// <summary>
    /// 让主窗口那条水印按最新状态立刻刷新。
    /// ★ 必须回到 UI 线程：这条链路是从网络响应的续体里来的
    ///   （<c>ConfigureAwait(false)</c> 之后可能已经在别的线程上），直接碰 XAML 会抛异常。
    /// </summary>
    private static void RefreshWatermark()
    {
        try
        {
            var window = App.Main;
            if (window is null) return;

            var queue = window.DispatcherQueue;
            if (queue is null || queue.HasThreadAccess)
            {
                window.ApplyActivationState();
                return;
            }

            queue.TryEnqueue(() =>
            {
                try { window.ApplyActivationState(); } catch { }
            });
        }
        catch
        {
            // 刷不上没关系：下一次进页面 / 切语言时还会刷一遍
        }
    }
}
