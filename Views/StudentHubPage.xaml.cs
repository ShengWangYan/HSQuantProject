using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace HensieyeQuant.Views;

/// <summary>
/// 学生端首页：上方内容区 + 底栏圆形入口（消息 / 班级数据 / 内嵌页）。
///
/// ★ 学生端**没有左侧栏**（见 MainWindow.ApplyPanelToShell），入口全在底栏。
/// ★ 数据来源：消息 = 全局消息集合；班级数据 = 服务器（见 <see cref="HubDataTable"/>）。
/// </summary>
public sealed partial class StudentHubPage : Page
{
    private readonly AppState _state = AppState.Current;

    /// <summary>
    /// 当前活着的学生首页实例（主窗口据此判断"要不要内嵌换页"，见 <see cref="TryShowEmbedded"/>）。
    /// ★ 学生端离开时（ContentFrame 换页 → Unloaded）会清空，老师端不会误命中。
    /// </summary>
    public static StudentHubPage? Current { get; private set; }

    /// <summary>左侧现在显示的是哪一块：messages / data / sheets / settings / reasons / daily。</summary>
    private string _section = "messages";

    /// <summary>
    /// 进「缘由记录 / 每日整理」之前停在哪一屏（见 ShowSection / ShowPage）。
    /// ★ 这两页左上角的返回按钮**不能**调 App.Main.ShowSheets()：那会把整个学生端
    ///   换成班主任端的整页表格（学生端底栏也跟着没了）。这里记住来处，返回时回到原那一屏。
    /// </summary>
    private string _sectionBeforeDetail = "sheets";

    /// <summary>正在读班级数据：防住"这一页被加载两次"时读两遍。</summary>
    private bool _dataLoading;

    /// <summary>
    /// 右侧表格区宽度变化的**合帧器**（见 Services/ResizeSettle）。
    ///
    /// ★★ 2026-10-15 修"拖动窗口卡顿"的关键一条：
    ///   原来这里是 <c>DataScroll.SizeChanged += (_, _) =&gt; RenderData();</c> ——
    ///   而 <see cref="RenderData"/> 会把整张表删掉重建（几百个 Border / TextBlock），
    ///   拖动窗口边缘时**每一帧都来一遍**：拖一下卡一下，垃圾全喂给 GC，整机跟着顿。
    ///   现在只重算列宽（见 <see cref="HubDataTable.RefitInPlace"/>），
    ///   并且由合帧器把频率从每秒 60 次压到每秒十来次。
    /// </summary>
    private Services.ResizeSettle? _dataResize;

    /// <summary>上一次真正套用到表上的可用宽度（宽度没怎么变就什么都不做）。</summary>
    private double _appliedDataWidth = -1;

    /// <summary>正在把开关状态写回界面（避免 Toggled 事件反过来又去动悬浮栏）。</summary>

    // ----------------------------------------------------------------------
    //  下面是**按 1920×1080 设计屏**给的基准尺寸。运行时统一乘
    //  Services/UiScale.Factor（4K@100% 的一体机上会放到 1.75 倍，1366 的老机器上就是 1.0）。
    // ----------------------------------------------------------------------

    /// <summary>底栏高度（小条）。</summary>
    private const double FuncBarHeightDesign = 48;

    /// <summary>底栏圆形入口直径（头像 / 功能 / 反馈同一套）。</summary>
    private const double NavCircleDesign = 36;

    /// <summary>圆形入口里的图标大小。</summary>
    private const double NavIconDesign = 14;

    /// <summary>消息对话列表基准字号（气泡内关键字号在 XAML 里写死为大号醒目）。</summary>
    private const double MessageFontDesign = 13;

    public StudentHubPage()
    {
        InitializeComponent();

        // ★ 主窗口靠它判断"当前是不是正停在内嵌的设置里"（见 TryShowEmbedded）
        Current = this;

        Loaded += (_, _) =>
        {
            RefreshAccount();
            HookAvatar();
            _ = ApplyHubAvatarAsync();

            // ★ 页面 Loaded 时一定有 XamlRoot，把这块屏交给自适应探测 ——
            //   主窗口构造那会儿还没显示出来、拿不到屏幕信息（见 Services/UiScale.cs）。
            UiScale.Refresh(XamlRoot);

            // ★ 顺序要紧：**先按这台机器定尺寸，再起动画**。
            //   旋转中心 = 圆心，圆心是由"当前直径"算出来的（见 ApplyAdaptive）——
            //   反过来的话动画会先按旧圆心转一下，按钮越大那一下甩得越明显。
            ApplyAdaptive();

            // 功能栏最下方那条「反馈」上方的提示气泡：20 秒首显 + 每 3 小时一次
            // （见 StartStudentFeedbackTip）。起不来也只是少一个提醒。
            StartStudentFeedbackTip();

            // 默认停在「消息」：XAML 里 MessageCard 本来就是露着的，
            // 这一步只是把功能栏那一项标出来。
            SetActiveNav(_section);

            // ★ 2026-12-04：底栏按钮的"按下缩放"，以及首屏的入场过渡
            HookPressAnimations();
            PlayContentEnter();

            // 老师把窗口拖到另一台显示器（或改了系统缩放）→ 系数变了，重新套一遍
            UiScale.Changed += ApplyAdaptive;

            // 消息中心：绑到那份全局消息集合（老师那边一操作，这里自动多一条）
            HookMessages();

            // 右侧"班级数据"：读一次表（网络优先、断网用本机缓存）。
            // ★ 不 await：这一页的显示不能被网络拖住 —— 先出"正在读取…"，数据到了再画。
            _ = LoadDataAsync();

            // 悬浮栏 / 边缘条取到新数据时，这一页也跟着重画（两边同一份数据）
            HubDataTable.Changed += RenderData;

            // 右侧那张表也能"按住拖动就能滚"：
            // 一体机上看全班数据，窄屏上横向要滑得动（详见 Services/DragScroll.cs）
            Services.DragScroll.Attach(DataScroll);

            // 表格区宽度一变就重算列宽：列宽是"按可用宽度算出来"的，
            // 不重算的话窗口一变大，右边就会空出一条（列不会自己撑开）。
            // ★ 走合帧器：拖动窗口时最多每 80ms 算一次、停手再补一次（见 Services/ResizeSettle）。
            //   ★ 用 ??= ：Loaded 有可能来第二次，重复建计时器等于同一件事干两遍。
            _dataResize ??= new Services.ResizeSettle(DispatcherQueue, 80, RefitData);
            DataScroll.SizeChanged += OnDataScrollSizeChanged;
        };

        Unloaded += (_, _) =>
        {
            if (ReferenceEquals(Current, this)) Current = null;

            UiScale.Changed -= ApplyAdaptive;
            HubDataTable.Changed -= RenderData;
            DataScroll.SizeChanged -= OnDataScrollSizeChanged;
            UnhookAvatar();

            // 排着的"宽度重算"要丢掉：这一页马上就被丢了，不能再让它去改界面
            _dataResize?.Stop();

            // 提示气泡的 3 小时计时器同理：页面走了就别在后台挂着
            StopStudentFeedbackTip();

            // AppState 是单例：这一页被换掉时必须把自己摘下来，否则消息集合一直引用着它
            UnhookMessages();
        };
    }

    private void HookAvatar()
    {
        try { UserAvatar.Changed -= OnUserAvatarChanged; } catch { }
        try { UserAvatar.Changed += OnUserAvatarChanged; } catch { }
    }

    private void UnhookAvatar()
    {
        try { UserAvatar.Changed -= OnUserAvatarChanged; } catch { }
    }

    private void OnUserAvatarChanged()
    {
        try
        {
            var q = DispatcherQueue;
            if (q is null) return;
            if (q.HasThreadAccess) _ = ApplyHubAvatarAsync();
            else q.TryEnqueue(() => _ = ApplyHubAvatarAsync());
        }
        catch { }
    }

    private async Task ApplyHubAvatarAsync()
    {
        try
        {
            // 还没向服务器要过时主动拉一次（例如冷启动直接进学生端）
            if (!UserAvatar.Fetched && _state.Auth.IsSignedIn)
                await UserAvatar.RefreshAsync(_state.Auth);

            await UserAvatar.ApplyAsync(HubAvatar);
        }
        catch { }
    }

    /// <summary>XAML 里 {x:Bind L('key')} 的入口：取当前语言的文案。</summary>
    public string L(string key) => Loc.T(key);

    /// <summary>
    /// 右侧功能栏最下方的「反馈」：打开主窗口的「反馈」浮层
    /// （与表格页工具条上那个是同一件事，见 MainWindow.ShowFeedback）。
    /// ★ 学生也会遇到问题（按钮点不动、分数不对、看不清），这是他们唯一的说话口。
    /// </summary>
    private void Feedback_Click(object sender, RoutedEventArgs e) => App.Main?.ShowFeedback();

    // ============================================================
    //  反馈入口的提示气泡（底栏上方靠右）
    //  ★ 每 3 小时露一次；进页面后 20 秒先露一次。
    // ============================================================

    /// <summary>提示间隔：每 3 小时一次。</summary>
    private static readonly TimeSpan StudentFeedbackTipInterval = TimeSpan.FromHours(3);

    /// <summary>
    /// 上一次**真正露出来**的时刻。
    /// ★ 静态的：这一页切走就丢弃实例（Frame 不缓存页面），切回来会重新构造 ——
    ///   不跨实例记一笔的话，来回切几次就每 20 秒弹一次，比不弹还烦。
    /// ★ 只用于"首显"的冷却判断；3 小时那个计时器照旧每页重新计。
    /// </summary>
    private static DateTime _studentFeedbackTipLastShownAt = DateTime.MinValue;

    private DispatcherQueueTimer? _studentFeedbackTipTimer;

    private void StartStudentFeedbackTip()
    {
        try
        {
            var queue = DispatcherQueue;
            if (queue is null) return;

            _studentFeedbackTipTimer?.Stop();
            _studentFeedbackTipTimer = queue.CreateTimer();
            _studentFeedbackTipTimer.Interval = StudentFeedbackTipInterval;
            _studentFeedbackTipTimer.IsRepeating = true;
            _studentFeedbackTipTimer.Tick += (_, _) => ShowStudentFeedbackTip();
            _studentFeedbackTipTimer.Start();

            _ = ShowStudentFeedbackTipFirstTimeAsync();
        }
        catch (Exception ex)
        {
            // 提示起不来最多是"少一个提醒"，不能影响首页本身
            StartupLog.WriteException("学生端反馈提示没起来（不影响使用）", ex);
        }
    }

    private async Task ShowStudentFeedbackTipFirstTimeAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20));

            // 3 小时内已经露过一次（刚才切走又切回来）就不再重复弹，
            // 到点了由上面那个计时器负责。
            if (DateTime.Now - _studentFeedbackTipLastShownAt < StudentFeedbackTipInterval) return;

            ShowStudentFeedbackTip();
        }
        catch
        {
        }
    }

    private void ShowStudentFeedbackTip()
    {
        try
        {
            HubFeedbackTipText.Text = Loc.T("feedback.studentTip");
            HubFeedbackTip.Visibility = Visibility.Visible;
            _studentFeedbackTipLastShownAt = DateTime.Now;
        }
        catch
        {
        }
    }

    private void DismissStudentFeedbackTip_Click(object sender, RoutedEventArgs e)
    {
        try { HubFeedbackTip.Visibility = Visibility.Collapsed; } catch { }
    }

    private void StopStudentFeedbackTip()
    {
        try
        {
            _studentFeedbackTipTimer?.Stop();
            _studentFeedbackTipTimer = null;
        }
        catch
        {
        }
    }

    /// <summary>
    /// 按当前机器的屏幕把这一页的尺寸与字号套一遍（见 Services/UiScale）。
    ///
    /// ★ 旋转中心必须跟着直径一起挪：按钮从 170 变成 297 时圆心从 85 变成 148.5。
    ///   中心还留在 85 的话，这个圆会绕着偏心点"甩"，越大越明显 —— 看着像坏了。
    /// ★ 系数是 1.0 时所有值原样写回，等于什么都没做。
    /// </summary>
    private void ApplyAdaptive()
    {
        try
        {
            // ---- 底栏（小条 + 圆形入口）----
            var barH = UiScale.D(FuncBarHeightDesign);
            var circle = UiScale.D(NavCircleDesign);
            var radius = circle / 2;
            var navIcon = UiScale.D(NavIconDesign);

            FuncBar.Height = barH;
            // ★ 蓝色浮动条：胶囊半径跟条高一起缩放（半径 = 高度一半），
            //   左右 / 底部的留白同步放大，否则 4K 机器上会变成"贴边的一条"。
            FuncBar.CornerRadius = new CornerRadius(barH / 2);
            FuncBar.Margin = new Thickness(UiScale.D(16), 0, UiScale.D(16), UiScale.D(12));
            NavGroup.Spacing = UiScale.D(8);

            SizeCircle(AvatarButton, circle, radius);
            try
            {
                HubAvatar.Width = circle;
                HubAvatar.Height = circle;
            }
            catch { }

            // ★ 头像右边那个名字（蓝底白字）：字号与截断宽度跟着屏幕缩放
            HubUserName.FontSize = UiScale.D(14);
            HubUserName.MaxWidth = UiScale.D(140);

            foreach (var (glyph, button) in new[]
                     {
                         (NavMessagesIcon, NavMessages),
                         (NavReasonsIcon, NavReasons),
                         (NavDailyIcon, NavDaily),
                         (NavDataIcon, NavData),
                         (NavSheetsIcon, NavSheets),
                         (NavPunishIcon, NavPunish),
                         (NavSettingsIcon, NavSettings),
                     })
            {
                glyph.FontSize = navIcon;
                SizeCircle(button, circle, radius);
            }

            HubFeedbackIcon.FontSize = navIcon;
            SizeCircle(HubFeedbackButton, circle, radius);
            HubFeedbackTipText.FontSize = UiScale.D(12);

            // ---- 消息（整区居中）----
            MessageCard.Margin = new Thickness(UiScale.D(48), UiScale.D(8), UiScale.D(48), UiScale.D(8));
            MessageTitle.FontSize = UiScale.D(16);
            MessageList.MaxWidth = UiScale.D(1100);
            MessageList.FontSize = UiScale.D(MessageFontDesign);
            MessageEmpty.FontSize = UiScale.D(14);

            // ---- 班级数据 ----
            DataCard.Margin = new Thickness(UiScale.D(20), UiScale.D(16), UiScale.D(20), UiScale.D(10));
            DataCard.MinHeight = UiScale.D(120);
            DataTitle.FontSize = UiScale.D(15);
            DataNote.FontSize = UiScale.D(12);
            DataHint.FontSize = UiScale.D(12.5);

            // ---- 内嵌页面（量化表 / 设置）----
            HostFrame.Margin = new Thickness(UiScale.D(16), UiScale.D(14), UiScale.D(16), UiScale.D(10));

            // ★ 表格里的字号与列宽是**造格子那一刻**定下来的（不像文字能继承），
            //   所以缩放系数一变就要整块重造一遍 —— 否则换到另一台显示器后，
            //   表里的字还是老尺寸、跟旁边的消息对不上。
            if (HubDataTable.Sheet is not null) RenderData();
        }
        catch (Exception ex)
        {
            // 缩放失败最多是"尺寸没放大"，按钮照样能点 —— 绝不能因此让首页打不开
            StartupLog.WriteException("学生首页按屏幕缩放失败（按原尺寸显示）", ex);
        }
    }

    private static void SizeCircle(Button button, double size, double radius)
    {
        button.Width = size;
        button.Height = size;
        button.CornerRadius = new CornerRadius(radius);
        button.Padding = new Thickness(0);
    }

    /// <summary>把头像 Tooltip 写成当前账号名（底栏只有圆头像，名字放提示里）。</summary>
    private void RefreshAccount()
    {
        try
        {
            var user = _state.Auth.Session;
            var name = user is null
                ? Loc.T("nav.notSignedIn")
                : (string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName);
            ToolTipService.SetToolTip(AvatarButton, name);

            // ★ 2026-12-04：头像右边的名字（学生端底栏，见 XAML 的 HubUserName）
            HubUserName.Text = name;

            if (user is not null) UserAvatar.SetDisplayName(name);
            _ = ApplyHubAvatarAsync();
        }
        catch
        {
            // 取不到账号名不影响点按钮
        }
    }

    // ============================================================
    //  过渡动画（2026-12-04 按用户要求）
    // ------------------------------------------------------------
    //  · 点底栏任何一项 → 内容区「淡入 + 轻微放大」，与悬浮窗的
    //    PopupThemeTransition（淡入 + 轻微缩放）同一观感；
    //  · 圆按钮本身 → 按下缩一下（0.90）、松开弹回（1.0）。
    //  一律用原生 Storyboard（DoubleAnimation + CubicEase），
    //  不引第三方、不改页面结构，动画失败也只是"没动画"，不影响点击。
    // ============================================================

    /// <summary>内容区切换过渡：淡入 + 轻微放大（0.97 → 1）。</summary>
    private void PlayContentEnter()
    {
        try
        {
            var sb = new Storyboard();

            var fade = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(fade, ContentArea);
            Storyboard.SetTargetProperty(fade, "Opacity");
            sb.Children.Add(fade);

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            foreach (var prop in new[] { "ScaleX", "ScaleY" })
            {
                var scale = new DoubleAnimation
                {
                    From = 0.97,
                    To = 1,
                    Duration = new Duration(TimeSpan.FromMilliseconds(240)),
                    EasingFunction = ease,
                };
                Storyboard.SetTarget(scale, ContentScale);
                Storyboard.SetTargetProperty(scale, prop);
                sb.Children.Add(scale);
            }

            sb.Begin();
        }
        catch
        {
            // 动画播不出来就跳过：内容已经切好了，绝不能因为动画失败白屏
        }
    }

    /// <summary>按下动画是否已经挂过（Loaded 有可能来第二次，重复挂会让一次点击播好几遍）。</summary>
    private bool _pressAnimationsHooked;

    /// <summary>给底栏所有圆形按钮挂上"按下缩小、松开弹回"（只挂一次）。</summary>
    private void HookPressAnimations()
    {
        if (_pressAnimationsHooked) return;

        try
        {
            _pressAnimationsHooked = true;
            AttachPressAnimation(AvatarButton);
            AttachPressAnimation(HubFeedbackButton);

            foreach (var child in NavGroup.Children)
            {
                if (child is Button button) AttachPressAnimation(button);
            }
        }
        catch
        {
            // 挂不上就只是没有按下反馈，按钮照样能点
        }
    }

    /// <summary>给一个圆按钮补上 ScaleTransform 并挂钩指针事件。</summary>
    private static void AttachPressAnimation(Button button)
    {
        if (button.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform();
            button.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            button.RenderTransform = scale;
        }

        var target = scale;

        button.PointerPressed += (_, _) => AnimateScale(target, 0.90, 90);
        button.PointerReleased += (_, _) => AnimateScale(target, 1.00, 220);
        button.PointerCanceled += (_, _) => AnimateScale(target, 1.00, 220);
        button.PointerCaptureLost += (_, _) => AnimateScale(target, 1.00, 220);
        button.PointerExited += (_, _) => AnimateScale(target, 1.00, 160);
    }

    /// <summary>把 ScaleX / ScaleY 平滑地动到目标值。</summary>
    private static void AnimateScale(ScaleTransform scale, double to, int milliseconds)
    {
        try
        {
            var sb = new Storyboard();
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            foreach (var prop in new[] { "ScaleX", "ScaleY" })
            {
                var animation = new DoubleAnimation
                {
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
                    EasingFunction = ease,
                };
                Storyboard.SetTarget(animation, scale);
                Storyboard.SetTargetProperty(animation, prop);
                sb.Children.Add(animation);
            }

            sb.Begin();
        }
        catch
        {
            // 缩放失败不影响点击本身
        }
    }

    // ============================================================
    //  底栏圆形入口 → 上方内容
    // ============================================================

    /// <summary>功能栏里任意一项被点。</summary>
    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string section }) ShowSection(section);
    }

    /// <summary>
    /// 切换上方内容：
    ///   messages → 消息卡片；data → 班级数据卡片；
    ///   sheets / settings / punish / reasons / daily → 在内嵌的 <see cref="HostFrame"/> 里导航。
    /// </summary>
    private void ShowSection(string section)
    {
        try
        {
            // ★ 记下进「缘由记录 / 每日整理」之前停在哪一屏（返回按钮要送回这里）。
            //   在这一页之间互相跳（reasons ↔ daily）时不要覆盖成 "reasons" 自己。
            if (section is "reasons" or "daily" && _section is not ("reasons" or "daily"))
            {
                _sectionBeforeDetail = _section;
            }

            _section = section;
            SetActiveNav(section);

            switch (section)
            {
                case "data":
                    ShowCards(showMessages: false);
                    break;

                case "sheets":
                    ShowPage(typeof(ClassQuantPage));
                    break;

                // ★ 2026-12-04：这两个入口从表格工具条搬到了底栏（见 XAML 的 NavReasons / NavDaily）
                case "reasons":
                    ShowPage(typeof(ReasonLogPage));
                    break;

                case "daily":
                    ShowPage(typeof(DailyViewPage));
                    break;

                case "settings":
                    ShowPage(typeof(SettingsPage));
                    break;

                case "punish":
                    // ★ 2026-11-27 新增：惩罚抽取（抽签 / 转盘，数据来自老师端的惩罚库）
                    ShowPage(typeof(PunishDrawPage));
                    break;

                default:
                    ShowCards(showMessages: true);

                    // ★ 回到消息这一屏时停在最新一条（列表最新在下）
                    ScrollMessagesToEnd();
                    break;
            }

            // ★ 切换完再播过渡：与悬浮窗弹出时那段"淡入 + 轻微放大"同一观感
            PlayContentEnter();
        }
        catch (Exception ex)
        {
            StartupWorkLog(section, ex);
        }
    }

    /// <summary>记一行日志（切换失败**不能**让首页白掉：捕获后留在原来的内容上）。</summary>
    private static void StartupWorkLog(string section, Exception ex)
    {
        StartupLog.WriteException("学生首页切换到「" + section + "」失败（保持原样）", ex);
    }

    /// <summary>显示消息 / 班级数据这两张卡片（同一格，靠可见性切换）。</summary>
    private void ShowCards(bool showMessages)
    {
        HostFrame.Visibility = Visibility.Collapsed;

        MessageCard.Visibility = showMessages ? Visibility.Visible : Visibility.Collapsed;
        DataCard.Visibility = showMessages ? Visibility.Collapsed : Visibility.Visible;

        // 第一次点「班级数据」时才需要补一次读表（已读过的话内部有防重入）
        if (!showMessages) _ = LoadDataAsync();
    }

    /// <summary>在上方内容区显示一整页（已停在该页时不重复导航，免得丢状态）。</summary>
    private void ShowPage(Type pageType)
    {
        MessageCard.Visibility = Visibility.Collapsed;
        DataCard.Visibility = Visibility.Collapsed;
        HostFrame.Visibility = Visibility.Visible;

        if (HostFrame.CurrentSourcePageType != pageType)
        {
            // ★ 关掉 Frame 自带的滑动导航：这一页的过渡统一由 PlayContentEnter 负责，
            //   两套叠加会"甩一下再淡一下"，反而毛躁。
            HostFrame.Navigate(pageType, null, new SuppressNavigationTransitionInfo());
        }

        // ★ 缘由记录 / 每日整理：这两页原有的左上角按钮走 App.Main.ShowSheets()，
        //   那是"班主任端整页表格"的路径 —— 在学生端会把底栏和整页壳一起换掉。
        //   装进这里之后，让它们改成回到学生端自己那一屏（UseAsEmbedded）。
        var back = new Action(() => ShowSection(_sectionBeforeDetail));

        if (HostFrame.Content is ReasonLogPage reasonPage)
        {
            reasonPage.UseAsEmbedded(back);
        }
        else if (HostFrame.Content is DailyViewPage dailyPage)
        {
            dailyPage.UseAsEmbedded(back);
        }
    }

    /// <summary>
    /// 学生端内嵌区里**就地换一页**（设置 ↔ 激活），壳与底栏都不动。
    ///
    /// ★ 为什么需要：设置页的「激活」卡片原来走 App.Main.ShowActivation()，那是
    ///   "整页导航"，会把 ContentFrame 里的整个学生端壳（含底栏）换成独立页面 ——
    ///   用户看到的就是"进入设置里的界面后底栏不见了"。激活页返回时再走
    ///   ShowSettings() 又落到一个**独立**的设置页，底栏再也回不来。
    ///   主窗口里两处入口现在都先问这里（见 MainWindow.ShowActivation / ShowSettings）。
    ///
    /// ★ 只有正停在「设置」这一屏时才接管；返回 false = 调用方照旧走整页导航，
    ///   免得别处（老师端、学生端其它屏）调用时被拽进这里。
    /// </summary>
    public bool TryShowEmbedded(Type pageType)
    {
        if (_section != "settings") return false;

        try
        {
            ShowPage(pageType);
            PlayContentEnter();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 把功能栏里"现在这一项"标出来：半透明白底 + 白描边，其余恢复透明。
    /// ★ 2026-12-04：底栏改成蓝色渐变后，原来那套系统强调色（深蓝）叠在蓝底上
    ///   几乎看不出来 —— 改用半透明白，浅色/深色主题下都清晰。
    /// </summary>
    private void SetActiveNav(string section)
    {
        try
        {
            var active = new SolidColorBrush(Windows.UI.Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF));
            var edge = new SolidColorBrush(Windows.UI.Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
            var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

            foreach (var (button, tag) in new[]
                     {
                         (NavMessages, "messages"),
                         (NavReasons, "reasons"),
                         (NavDaily, "daily"),
                         (NavData, "data"),
                         (NavSheets, "sheets"),
                         (NavSettings, "settings"),
                         (NavPunish, "punish"),
                     })
            {
                var on = tag == section;

                button.Background = on && active is not null ? active : clear;
                button.BorderThickness = new Thickness(1);
                button.BorderBrush = on && edge is not null ? edge : clear;
            }
        }
        catch
        {
            // 高亮画不出来不影响切换本身
        }
    }

    /// <summary>从应用资源里取一支画刷（取不到返回 null，调用方自行兜底）。</summary>
    private static Brush? TryBrush(string key)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush)
            {
                return brush;
            }
        }
        catch
        {
            // 资源字典里没有这个键（换了系统主题包）→ 交给调用方兜底
        }

        return null;
    }

    /// <summary>底栏头像 → 个人中心。</summary>
    private void Avatar_Click(object sender, RoutedEventArgs e) => App.Main?.ShowProfile();

    // ============================================================
    //  消息中心
    // ------------------------------------------------------------
    //  它以前住在左侧栏里（MainWindow 的 MessagePane）。学生端把整条侧栏收掉之后，
    //  那一份就没人看得见了 —— 现在这一页自带一份，绑的是**同一个集合**：
    //  老师一操作，服务器上的缘由记录最多 10 秒被轮询拉到（见 StartMessageWatch），
    //  集合一变这里就自动多一条，不需要这一页自己做任何刷新。
    // ============================================================

    /// <summary>绑上消息集合 + 挂上"按住拖动就能滚"（触摸一体机）。</summary>
    private void HookMessages()
    {
        try
        {
            // 先摘一次再挂：Loaded 有可能再来一次（比如这一页被重新显示），
            // 重复订阅会让同一条消息被处理两遍
            UnhookMessages();

            MessageList.ItemsSource = _state.Messages.Items;
            _state.Messages.Items.CollectionChanged += OnMessagesChanged;

            UpdateMessageEmpty();

            // ★ 2026-12-04：最新一条在**最下方**，所以打开消息这一屏就停在底部
            ScrollMessagesToEnd();
        }
        catch (Exception ex)
        {
            // 消息中心显示不出来不该影响"两个圆按钮还能点"这件正事
            StartupLog.WriteException("学生首页的消息中心挂载失败（不影响使用）", ex);
        }
    }

    private void UnhookMessages()
    {
        try { _state.Messages.Items.CollectionChanged -= OnMessagesChanged; } catch { }
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateMessageEmpty();

        // ★ 新消息插到列表最后（集合是"最早在前、最新在后"，见 MessageCenter.Items），
        //   这里跟着滚到底，保证最新一条始终看得见。
        ScrollMessagesToEnd();
    }

    /// <summary>
    /// 把消息列表滚到最下面（最新一条）。
    /// ★ 排到下一个 UI 回合再滚：列表刚变过时还没完成布局，量不到真实高度，
    ///   立刻 ScrollIntoView 会滚不准。
    /// </summary>
    private void ScrollMessagesToEnd()
    {
        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    var count = _state.Messages.Items.Count;
                    if (count > 0) MessageList.ScrollIntoView(_state.Messages.Items[count - 1]);
                }
                catch
                {
                    // 滚不动只是位置不对，不影响消息本身
                }
            });
        }
        catch
        {
            // 没有 DispatcherQueue（页面正在销毁）时直接跳过
        }
    }

    /// <summary>没有消息时给一句提示，而不是一片空白。</summary>
    private void UpdateMessageEmpty()
    {
        try
        {
            MessageEmpty.Visibility = _state.Messages.Items.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        catch
        {
        }
    }

    // ============================================================
    //  右侧：班级数据（只读表）
    // ------------------------------------------------------------
    //  ★ 取数据与画表格都在 Views/HubDataTable.cs 里（桌面悬浮栏展开后那张表
    //    用的是同一份代码）—— 这里只负责"什么时候读、读不到显示什么"。
    // ============================================================

    /// <summary>读一次表，然后画出来。读不到也只是一块提示，不影响消息和下面的按钮。</summary>
    private async Task LoadDataAsync()
    {
        if (_dataLoading) return;
        _dataLoading = true;

        try
        {
            ShowDataHint(Loc.T("hub.dataLoading"));

            if (!await HubDataTable.ReloadAsync(_state.Auth))
            {
                // 没读到（断网 / 服务器报错）：如实说"还没有数据 / 读不到"，
                // 不拿本机缓存顶上（服务器是唯一数据源）
                ShowDataHint(Loc.T("hub.dataEmpty"));
                return;
            }

            RenderData();
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("学生首页读取班级数据失败", ex);
            ShowDataHint(Loc.T("hub.dataEmpty"));
        }
        finally
        {
            _dataLoading = false;
        }
    }

    /// <summary>把读到的表画出来（数据在 <see cref="HubDataTable"/> 里）。</summary>
    private void RenderData()
    {
        try
        {
            DataHost.Children.Clear();
            DataHost.ColumnDefinitions.Clear();
            DataHost.RowDefinitions.Clear();

            var sheet = HubDataTable.Sheet;
            if (sheet is null || sheet.Students.Count == 0)
            {
                ShowDataHint(Loc.T("hub.dataEmpty"));
                return;
            }

            DataHint.Visibility = Visibility.Collapsed;

            // ★ 可用宽度取滚动容器的视口宽度 —— 表格据此把所有列铺满一屏
            //   （宽度富裕就摊开、不够就压缩，见 HubDataTable.FitWidths）。
            //   ★ 第一次布局之前视口宽度是 0，那时先按基准宽度画一版；
            //     SizeChanged 一到会自动再算一次（见 OnDataScrollSizeChanged）。
            HubDataTable.Render(DataHost, DataScroll.ViewportWidth);

            // ★ 记下"这一版是按多宽画的"：窗口宽度没怎么变时就不用再算（见 OnDataScrollSizeChanged）
            _appliedDataWidth = DataScroll.ViewportWidth;
        }
        catch (Exception ex)
        {
            // 画不出来就是这块空着 —— 消息与按钮照常
            StartupLog.WriteException("学生首页绘制班级数据失败", ex);
            ShowDataHint(Loc.T("hub.dataEmpty"));
        }
    }

    /// <summary>
    /// 表格区宽度变了 → 把新宽度交给合帧器（见 <see cref="_dataResize"/>）。
    ///
    /// ★★ 这里刻意**不直接重画**（2026-10-15 修"拖动窗口卡顿"）：
    ///   拖动窗口边缘时这个事件每一帧都来，而重画整张表是"几百个元素删掉再造一遍"的重活 ——
    ///   照单全收就是"拖一下卡一下"。现在：先看宽度是不是真的变了（小于 8px 一律不算），
    ///   再把"重算列宽"交给合帧器限流；真的对不上（换过班、列数变了）才整表重画。
    /// </summary>
    private void OnDataScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = DataScroll.ViewportWidth;
        if (width <= 0) return;

        // ★ 8px 的死区：纵向滚动条出现 / 消失会造成十几像素的视口变化，
        //   死区太小会变成"滚动条一变 → 重排 → 滚动条又变"的来回抖。
        if (Math.Abs(width - _appliedDataWidth) < 8) return;

        if (_dataResize is null)
        {
            // 理论上不会走到（Loaded 里已经建好）；真走到就退回老做法，别让表格不跟着窗口走
            RenderData();
            return;
        }

        _dataResize.Bump();
    }

    /// <summary>
    /// 合帧器真正干的那一件事：**只改列宽**（一个格子都不重建）。
    /// 列对不上（刚换过班 / 列数变了）时才退回整表重画。
    /// </summary>
    private void RefitData()
    {
        var width = DataScroll.ViewportWidth;
        if (width <= 0) return;

        if (HubDataTable.RefitInPlace(DataHost, width))
        {
            _appliedDataWidth = width;
            return;
        }

        // 画着的表和现在的列不是同一套：只能整表重画（慢，但保证画对）
        RenderData();
    }

    /// <summary>把表格让位给一句提示（读取中 / 还没有数据 / 读不到）。</summary>
    private void ShowDataHint(string text)
    {
        try
        {
            DataHost.Children.Clear();
            DataHost.ColumnDefinitions.Clear();
            DataHost.RowDefinitions.Clear();

            DataHint.Text = text;
            DataHint.Visibility = Visibility.Visible;

            // ★ 这会儿表是空的（只剩一句提示）：把宽度记成"当前值"，
            //   免得接下来每来一次尺寸变化都跑去"重算列宽 → 发现列对不上 → 又清一遍"。
            _appliedDataWidth = DataScroll.ViewportWidth;
        }
        catch
        {
        }
    }

}
