using System;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Storage.Pickers;

namespace HensieyeQuant.Views;

/// <summary>
/// 设置页：表格定时自动导出 + 后台运行（托盘 / 开机自启）。
///
/// 所有改动都即时落盘（AppSettings.Save），不需要"保存"按钮 ——
/// 这类开关型设置多一步确认只会让人怀疑到底存没存上。
/// </summary>
public sealed partial class SettingsPage : Page, IReloadable
{
    private readonly AppState _state = AppState.Current;

    /// <summary>加载设置到界面时置位，避免控件事件反过来又去保存</summary>
    private bool _loading;

    /// <summary>
    /// 左栏当前选中哪一项：**-1 = 个人信息**（首次进入的默认屏），0~4 = 五类设置。
    ///
    /// ★ 为什么用静态字段：改「界面字号」时这一页会被整个重建一次
    ///   （文字样式是**页面解析时**取用的，不重建就不生效），重建后是新的实例 ——
    ///   实例字段会跟着旧页面一起丢掉，只有静态字段才记得"用户原来停在哪一项"。
    /// </summary>
    private static int _lastCategory = -1;

    public SettingsPage()
    {
        InitializeComponent();

        // ★★ 2026-12-04 按用户要求：学生端设置页的「返回主页」按钮**移除**。
        //    学生端从底栏进设置、也从底栏走出去（底栏常驻），这个按钮多余。
        //    BackButton 在 XAML 里默认 Collapsed，这里不再把它露出来
        //    （老师端本来就不显示，此处不再区分端）。

        // ★ 退出登录同样只在学生面板显示：
        //   学生面板侧栏里只有「设置」（没有个人中心），需要一个明确的出口；
        //   班主任面板的侧栏有「个人中心」，退出登录在那里，这里不重复摆。
        SignOutButton.Visibility = _state.Panel == PanelMode.Student
            ? Visibility.Visible
            : Visibility.Collapsed;

        // ★★ 「切换身份」**学生端不显示**（2026-10 按用户要求移除）：
        //    学生端那台机器进面板时就已经是"学生操作台"了，设置页里再挂一个
        //    "切回选身份那一屏"的按钮，等于给教室里的一体机留了一道回老师端的门
        //    （App.Main.SwitchPanel 是不登出就能换身份）。
        //    所以：学生面板 → 收起；班主任面板 → 照旧显示（老师想切到学生端
        //    看效果是正经需求）。
        //  ★ 这是**唯一**的入口：全工程只有这个按钮调 SwitchPanel()
        //    （选身份那一屏自己/登录时走的是 ShowPanelChooser，与这个按钮无关）。
        SwitchPanelButton.Visibility = _state.Panel == PanelMode.Student
            ? Visibility.Collapsed
            : Visibility.Visible;

        Services.UpdateCoordinator.Changed += OnUpdateCoordinatorChanged;
        Unloaded += (_, _) =>
        {
            try { Services.UpdateCoordinator.Changed -= OnUpdateCoordinatorChanged; } catch { }
        };

        Loaded += (_, _) =>
        {
            LoadFromSettings();
            RefreshActivationCard();
            ApplyActivationLock();

            // ★ 右栏默认是「个人信息」（_lastCategory = -1，见字段说明）；
            //   重建后回到用户原来停的那一项，不会把人弹回别处。
            LoadProfile();
            SelectCategory(_lastCategory);
        };
    }

    /// <summary>
    /// 「激活」卡片那一行状态（已激活 / 未激活）。
    /// ★ 为什么每次进这一页都刷一次：用户可能是"去激活页激活完再退回来"，
    ///   不刷的话卡片上还写着"未激活"，看着像没生效。
    /// </summary>
    private void RefreshActivationCard()
    {
        try
        {
            ActivateCardState.Text = Loc.T(Services.Activation.IsOn
                ? "activate.status.on"
                : "activate.status.off");
        }
        catch
        {
            // 状态取不到就留空，不影响点这张卡
        }
    }

    /// <summary>
    /// 「外观与界面」这一块锁不锁（2026-10-15 按用户要求：
    /// 未激活时 DeepSeekAI / 标记 / 外观与界面 三块都是锁着的）。
    ///
    /// ★ 锁法：未激活时把 <c>AppearanceLockOverlay</c> 那一层露出来（见 XAML）——
    ///   它盖在整块设置上面，底下那些单选按钮 / 开关 / 下拉**一个都点不到**
    ///   （点击被上面那层接住了），而那一层自己写明了原因、还给一个「去激活」按钮。
    ///
    /// ★ 为什么不用"整块 IsEnabled=false"（试过，编译不过）：
    ///   WinUI 里 IsEnabled 只长在 Control 上，<c>Border</c> 根本没有这个属性；
    ///   而"把里面十几个控件逐个关掉"这种写法，将来往这一块里再加一项就会漏掉一个。
    ///   盖一层则与内容无关：以后加什么项都自动被盖住。
    /// </summary>
    private void ApplyActivationLock()
    {
        try
        {
            AppearanceLockOverlay.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // 盖不上最多是"这一块还能改"，比"整页打不开"好得多
        }
    }

    /// <summary>盖上那一层里的「去激活」：进激活页（带一句话说明为什么）。</summary>
    private void GoActivate_Click(object sender, RoutedEventArgs e)
        => Services.Activation.GoActivate(Loc.T("settings.appearance.title"));

    /// <summary>
    /// 「激活」卡片：进「激活 HSQuant」页（见 Views/ActivationPage）。
    /// ★ 它不在侧栏里 —— 由 MainWindow.ShowActivation 负责导航（找不到侧栏项就清掉选中态）。
    /// </summary>
    /// <summary>
    /// 左栏「激活」：密钥 / 激活的详细界面显示在**右栏**里（2026-12-04 按用户要求）。
    /// ★ 不再走 App.Main.ShowActivation() 整页跳转 —— 那样会离开设置页，
    ///   回来还得重新找；现在就是右栏换一块内容，和别的设置项一致。
    /// </summary>
    private void Activate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ProfileLayer.Visibility = Visibility.Collapsed;
            SettingsSections.Visibility = Visibility.Collapsed;
            DetailLayer.Visibility = Visibility.Collapsed;

            EmbedFrame.Visibility = Visibility.Visible;

            if (EmbedFrame.CurrentSourcePageType != typeof(ActivationPage))
            {
                EmbedFrame.Navigate(typeof(ActivationPage), null, new SuppressNavigationTransitionInfo());
            }

            UpdateNavHighlight(7);
        }
        catch
        {
            // 嵌入页打不开也不该让整个设置页挂掉
        }
    }

    /// <summary>
    /// XAML 里 {x:Bind L('key')} 的入口：取当前语言的文案。
    ///
    /// ★ x:Bind 是 OneTime —— 页面**构造时**取一次词。
    ///   语言切换会重建这一页（见 Language_Changed），所以正好重新取一遍。
    /// </summary>
    public string L(string key) => Loc.T(key);

    /// <summary>
    /// 切换身份：回到"学生端 / 老师端"那两张卡片（**不登出**）。
    ///
    /// ★★ 这个按钮**只在班主任端显示**（2026-10 按用户要求：学生端设置页里移除它）。
    ///   学生端里它连显都不显（见构造函数），所以这里也不会被调到；
    ///   留着的这段兜底逻辑只为老师端。
    /// </summary>
    private void SwitchPanel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            App.Main?.SwitchPanel();
        }
        catch
        {
            // 切不过去也不该把设置页搞乱
        }
    }

    // ============================================================
    //  左栏导航 ↔ 右栏内容（2026-12-04 重排）
    // ------------------------------------------------------------
    //  ★ 左栏是常驻的设置导航（只有图标 + 标题），一项对应右边一块；
    //  ★ -1 = 「个人信息」（首次进入默认停在这里，显示头像与账号），
    //    0~4 = 五类设置，与 SettingsSections 里五个 Border 的顺序一一对应。
    //  ★ 纯 Visibility 切换：不新建窗口、不走 Frame 导航，不会有"后退到哪一页"。
    // ============================================================

    /// <summary>点了左边某一项：右边切到对应内容。</summary>
    private void Category_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not string tag
            || !int.TryParse(tag, out var index))
        {
            return;
        }

        // 已经在那一项：什么都不做（避免白播一次入场动画）
        if (index == _lastCategory) return;

        _lastCategory = index;
        SelectCategory(index);
    }

    /// <summary>
    /// 右边显示哪一块：-1 = 个人信息；0~4 = 五类设置。
    /// ★ 重建页面后恢复位置也走这里（见构造函数末尾的 Loaded）。
    /// </summary>
    private void SelectCategory(int index)
    {
        var profile = index < 0;

        // ★ 从「激活 / 密钥」那一屏切回来时，把右栏的嵌入页收起来
        EmbedFrame.Visibility = Visibility.Collapsed;
        DetailLayer.Visibility = Visibility.Visible;

        ProfileLayer.Visibility = profile ? Visibility.Visible : Visibility.Collapsed;
        SettingsSections.Visibility = profile ? Visibility.Collapsed : Visibility.Visible;

        // 只显示当前那一块，其余收起来
        // ★ 软件信息（index 6）把「版本与更新」（4）和「托盘操作提示」（5）一起带上 ——
        //   这两块没有单独的导航项，本来就和软件信息同属"说明类"内容。
        for (var i = 0; i < SettingsSections.Children.Count; i++)
        {
            if (SettingsSections.Children[i] is UIElement child)
            {
                var show = !profile && (i == index || (index == 6 && i is 4 or 5));
                child.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        UpdateNavHighlight(index);
        PlayEntrance(DetailLayer);
    }

    /// <summary>左栏把当前那一项标出来（强调色底 + 强调色描边，其余透明）。</summary>
    private void UpdateNavHighlight(int index)
    {
        try
        {
            var active = ResBrush("AccentFillColorTertiaryBrush");
            var edge = ResBrush("AccentFillColorDefaultBrush");
            var idle = ResBrush("CardStrokeColorDefaultBrush");
            var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

            // ★ index：-1 个人信息 / 0~3 四类设置 / 4~5 版本·托盘提示（随软件信息一起）/ 6 软件信息 / 7 激活
            var buttons = new[] { NavProfile, NavAppearance, NavData, NavExport, NavBackground, NavAbout, ActivateCard };
            var tags = new[] { -1, 0, 1, 2, 3, 6, 7 };

            for (var i = 0; i < buttons.Length; i++)
            {
                var on = tags[i] == index;

                buttons[i].Background = on && active is not null ? active : clear;
                buttons[i].BorderThickness = new Thickness(1);
                buttons[i].BorderBrush = on && edge is not null ? edge : idle;
            }
        }
        catch
        {
            // 高亮画不出来不影响切换本身
        }
    }

    /// <summary>
    /// 右栏默认那一屏：当前账号的头像 + 显示名 + 账号 + 端（学生 / 老师）。
    /// ★ 数据就在 AppState.Auth.Session 里，不额外发请求。
    /// </summary>
    private async void LoadProfile()
    {
        try
        {
            var session = _state.Auth.Session;

            var name = session is null
                ? Loc.T("nav.notSignedIn")
                : (string.IsNullOrWhiteSpace(session.DisplayName) ? session.Username : session.DisplayName);

            ProfileAvatar.DisplayName = name;

            // ★ 2026-12-04 按用户要求：名字前面加「你好，」（前缀跟着语言走）
            ProfileDisplayName.Text = Loc.T("settings.profile.hello") + name;
            ProfileAccount.Text = session is null || string.IsNullOrWhiteSpace(session.Username)
                ? ""
                : "@" + session.Username;
            ProfileRoleHint.Text = _state.Panel == PanelMode.Student
                ? Loc.T("side.student")
                : Loc.T("side.head");

            // ★ 显示用户的**头像**：与底栏那个圆头像同一个数据源
            //   （UserAvatar 缓存了服务端下发的头像；冷启动没拉过就先拉一次）。
            UserAvatar.SetDisplayName(name);
            if (!UserAvatar.Fetched && _state.Auth.IsSignedIn)
            {
                await UserAvatar.RefreshAsync(_state.Auth);
            }

            await UserAvatar.ApplyAsync(ProfileAvatar);
        }
        catch
        {
            // 取不到账号 / 头像也不该让设置页打不开
        }
    }

    /// <summary>从应用资源里取一支画刷（取不到返回 null，由调用方兜底）。</summary>
    private static Brush? ResBrush(string key)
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
            // 资源字典换了主题包时可能取不到
        }

        return null;
    }

    // ============================================================
    //  外观与界面：强调色 / 界面字号 / 语言
    // ------------------------------------------------------------
    //  ★ 三项都存进设置（本机落盘，也随账号同步到服务器）。
    //  ★ "只管界面、不碰表格"：
    //    强调色只写强调族资源，界面字号只改界面用的那几套文字样式；
    //    表格用的是自己那套中性画刷与自己的字号（见 Services/Appearance.cs）。
    // ============================================================

    /// <summary>正在把设置勾回控件：这期间控件触发的事件不算用户操作。</summary>
    private bool _appearanceLoading;

    /// <summary>把外观设置勾回控件。</summary>
    private void LoadAppearanceSettings(AppSettings s)
    {
        _appearanceLoading = true;
        try
        {
            var accent = Services.Appearance.NormalizeAccent(s.AccentPreset);
            AccentBlue.IsChecked = accent == "blue";
            AccentGreen.IsChecked = accent == "green";
            AccentPurple.IsChecked = accent == "purple";
            AccentOrange.IsChecked = accent == "orange";
            AccentRed.IsChecked = accent == "red";
            AccentTeal.IsChecked = accent == "teal";

            var scale = Services.Appearance.NormalizeScale(s.UiFontScale);
            FontSmall.IsChecked = scale == "small";
            FontStandard.IsChecked = scale == "standard";
            FontLarge.IsChecked = scale == "large";
            FontHuge.IsChecked = scale == "huge";

            ComboBoxItem? match = null;
            foreach (var node in LanguageBox.Items)
            {
                if (node is ComboBoxItem item && item.Tag is string code
                    && string.Equals(code, s.Language, StringComparison.OrdinalIgnoreCase))
                {
                    match = item;
                    break;
                }
            }

            LanguageBox.SelectedItem = match ?? LanguageBox.Items[0];
        }
        finally
        {
            _appearanceLoading = false;
        }
    }

    private void Accent_Changed(object sender, RoutedEventArgs e)
    {
        if (_appearanceLoading) return;
        if (sender is not FrameworkElement element || element.Tag is not string key || key.Length == 0) return;

        _state.Settings.AccentPreset = key;
        _state.Settings.Save();

        // ★ 立刻生效：写强调族资源 **并让可视树重新取一遍资源**。
        //   只写资源是不够的 —— 已经解析过的 {ThemeResource} 不会自己回头重查，
        //   用户看到的会是"点了主题色没变化，切到别的页面才变"（这就是之前的问题）。
        //   交给主窗口统一处理：它用与 ApplyTheme 完全相同的方式判断当前是不是深色，
        //   免得这里一处判断、主题那边另一处判断（侧栏/按钮那套覆写是按主题分支的）。
        App.Main?.RefreshAppearance();
    }

    private void FontScale_Changed(object sender, RoutedEventArgs e)
    {
        if (_appearanceLoading) return;
        if (sender is not FrameworkElement element || element.Tag is not string key || key.Length == 0) return;

        _state.Settings.UiFontScale = key;
        _state.Settings.Save();

        // 字号样式是页面解析时取用的，所以对"之后打开的界面"生效（表格字号始终不变）
        Services.Appearance.Apply(
            _state.Settings.AccentPreset, _state.Settings.UiFontScale, ActualTheme == ElementTheme.Dark);

        // ★ 把当前页重建一遍：不然当前这屏要等下次打开才变，用户会以为"没生效"
        App.Main?.RebuildShell();
    }

    private void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_appearanceLoading) return;
        if (LanguageBox.SelectedItem is not ComboBoxItem item || item.Tag is not string code) return;

        _state.Settings.Language = code;
        _state.Settings.Save();

        // ★ 立刻生效：先换词条表，再让整个界面重来一遍。
        //   内容页里的文字是 {x:Bind} 取的（重建页面即重新取词），
        //   窗口标题与左侧栏则由 ApplyLanguage 直接改文字。
        Loc.SetLanguage(code);
        App.Main?.ApplyLanguage();
    }

    /// <summary>
    /// 切换设置层时的进场动画：淡入 + 从下方 16px 滑上来。
    ///
    /// ★ 用的是 WinUI 自带的动画 API（Storyboard + DoubleAnimation + 缓动），
    ///   没有任何自绘：时长 180ms、缓出曲线，对齐 Fluent 的动效规范
    ///   （够快、不挡操作；只是把"换了一层"这件事说清楚）。
    /// ★ 动画加在被切换的那一层上（详情层 / 卡片首页都走同一段），
    ///   所以两张方向都有过渡，不会"点进去一闪就换完"。
    /// </summary>
    private static void PlayEntrance(UIElement element)
    {
        var transform = new Microsoft.UI.Xaml.Media.CompositeTransform { TranslateY = 16 };
        element.RenderTransform = transform;
        element.Opacity = 0;

        var duration = new Microsoft.UI.Xaml.Duration(TimeSpan.FromMilliseconds(180));
        var easing = new Microsoft.UI.Xaml.Media.Animation.CubicEase
        {
            EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
        };

        var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = duration,
            EasingFunction = easing,
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, element);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");

        var slide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = 16,
            To = 0,
            Duration = duration,
            EasingFunction = easing,
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(slide, transform);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(slide, "TranslateY");

        var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        storyboard.Children.Add(fade);
        storyboard.Children.Add(slide);
        storyboard.Begin();
    }

    /// <summary>
    /// 退出登录（学生面板）。
    ///
    /// ★ 登录窗口此前已经关掉了，所以退出后由外壳重新打开登录窗口 ——
    ///   也就是回到"首次登录界面"。
    /// ★ 退出前先把还没推上去的设置推一次（刚改完设置就退出的情况）。
    /// </summary>
    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("settings.signOut"),
            Content = Loc.T("settings.signOutBody"),
            PrimaryButtonText = Loc.T("settings.signOut"),
            CloseButtonText = Loc.T("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        SignOutButton.IsEnabled = false;
        try
        {
            // ★★ 顺序（2026-10-15 统一修：用户报"退出登录要等很久"）：
            //    先把"推设置 + 作废服务端会话"这两件事**发出去**，再立刻切界面，
            //    最后才回来等它们 —— 用户看到的是"一点就走"。
            //    ★ 两件事的先后不能反：推设置要用**还没作废**的令牌
            //      （见 FinishSignOutAsync），而 SignOutAsync 会当场把本地凭据清掉。
            var work = FinishSignOutAsync();

            App.ShowLogin(Loc.T("settings.signedOut"));

            await work;
        }
        catch
        {
            SignOutButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 退出登录的网络那一截：先把还没推上去的设置推一次（刚改完设置就退出的情况），
    /// 再通知服务端作废这条会话。
    ///
    /// ★ 单独抽出来，就是为了让调用方能"先把界面切走、再来等它"（见 SignOut_Click）——
    ///   这两件事都是网络活，没有任何理由让界面停在原地等。
    /// </summary>
    private async Task FinishSignOutAsync()
    {
        try { await _state.SettingsSync.FlushAsync(); } catch { }
        try { await _state.Auth.SignOutAsync(); } catch { }
    }

    // ============================================================
    //  右列「软件信息」
    // ------------------------------------------------------------
    //  ★ 这一栏是常驻的：不管左列停在"卡片首页"还是"某一类设置"，它都在。
    //  ★ 托盘图标那五条是**署名**：图标来自 Flaticon，链接是可点的
    //    HyperlinkButton（原生控件），点了用系统浏览器打开 ——
    //    见 Credit_Click。署名文案按 Flaticon 要求的写法原样给出，不要改写。
    //  ★ 图标与托盘菜单读的是同一批 assets\*.ico（同一支读法），
    //    所以这里显示的图形就是托盘里实际用的那几枚。
    // ============================================================

    private void LoadAboutPanel()
    {
        try
        {
            AboutLegalRights.Text = Services.Legal.RightsText;
            AboutLegalNote.Text = Services.Legal.NoteText;
            RefreshPendingUpdateLink();

            CreditIconFolder.Source = TrayIcon("location.ico");   // 文件（导出位置）
            CreditIconClock.Source = TrayIcon("time.ico");        // 闹钟（定时自动导出）
            CreditIconPc.Source = TrayIcon("screen.ico");         // 电脑（显示主界面）
            CreditIconExport.Source = TrayIcon("generate.ico");   // 导出（立即导出）
            CreditIconExit.Source = TrayIcon("out.ico");          // 退出（退出程序）
        }
        catch
        {
            // 展示性内容，取不到图标/版本也不该影响设置页可用
        }
    }

    private void RefreshPendingUpdateLink()
    {
        try
        {
            var pending = Services.UpdateCoordinator.Pending;
            if (pending is null || !Services.AppVersion.IsNewer(pending.Version))
            {
                PendingUpdateLink.Visibility = Visibility.Collapsed;
                PendingUpdateLink.Content = null;
                return;
            }

            PendingUpdateLink.Content = Loc.T("settings.update.pendingLink", pending.Version);
            PendingUpdateLink.Visibility = Visibility.Visible;
        }
        catch
        {
            PendingUpdateLink.Visibility = Visibility.Collapsed;
        }
    }

    private void PendingUpdate_Click(object sender, RoutedEventArgs e)
    {
        var pending = Services.UpdateCoordinator.Pending;
        if (pending is null) return;
        UpdateWindow.PromptAndInstall(pending);
    }

    private void OnUpdateCoordinatorChanged()
    {
        DispatcherQueue.TryEnqueue(RefreshPendingUpdateLink);
    }

    /// <summary>
    /// 按绝对路径取 assets 下的 .ico —— 与托盘菜单、窗口图标同一支读法。
    /// ★ 为什么不用 ms-appx:/// 那种写法：这几个 .ico 是随程序一起复制的
    ///   普通文件（见 csproj 的 Content），用真实路径读在任何打包方式下都成立。
    /// </summary>
    private static Microsoft.UI.Xaml.Media.ImageSource? TrayIcon(string fileName)
    {
        try
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "assets", fileName);
            return System.IO.File.Exists(path)
                ? new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path))
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>点署名链接：用系统默认浏览器打开（不是软件内开网页）。</summary>
    private async void Credit_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is FrameworkElement element &&
                element.Tag is string text &&
                Uri.TryCreate(text, UriKind.Absolute, out var uri))
            {
                await Windows.System.Launcher.LaunchUriAsync(uri);
            }
        }
        catch
        {
            // 没有默认浏览器等情况：点不开也不该抛到界面
        }
    }

    // ============================================================
    //  载入
    // ============================================================
    private void LoadFromSettings()
    {
        _loading = true;
        try
        {
            var s = _state.Settings;

            // ★★ 导出那一块的控件已经搬进共用面板（Views/ExportSettingsPanel）：
            //    它自己会在加载时按当前设置摆好，也会订阅"设置变了"实时刷新 ——
            //    这一页不必再去碰它（见下面那段说明）。

            CloseToTrayCheck.IsChecked = s.CloseToTray;
            MinimizeToTrayCheck.IsChecked = s.MinimizeToTray;

            DataFolderBox.Text = LocalData.Root;

            // 外观
            ThemeSystemRadio.IsChecked = s.Theme is not ("light" or "dark");
            ThemeLightRadio.IsChecked = s.Theme == "light";
            ThemeDarkRadio.IsChecked = s.Theme == "dark";
            RainbowLinesSwitch.IsOn = s.RainbowRowLines;

        // 强调色 / 界面字号 / 语言：把当前值勾回控件（见外观与界面那张卡片）
        LoadAppearanceSettings(s);


            // ★ 以注册表实际状态为准，而不是配置里记的。
            //   用户可能在别处（比如任务管理器）取消过自启，
            //   界面必须反映真实情况，否则会给出错误的安全感。
            var actuallyEnabled = AutoStart.IsEnabled();
            AutoStartCheck.IsChecked = actuallyEnabled;
            s.StartWithWindows = actuallyEnabled;

            // 静默启动 / 延迟秒数：这两项只影响"开机自启这一次启动"，
            // 值存在本机配置里（不上云 —— 每台机器的开机状况不一样，
            // 从服务器同步一个别人机器的延迟秒数没有意义）
            StartBackgroundCheck.IsChecked = s.StartInBackground;
            StartupDelayBox.Value = s.StartupDelaySeconds;
            UpdateStartupOptionState();

            // 版本与更新（只读展示；真正的检查在"版本与更新"那个区块的按钮里）
            VersionText.Text = Loc.T("settings.versionText", Services.AppVersion.Text);
            RefreshPendingUpdateLink();
            // （版本说明已整段移入词条 settings.versionText）
            //

            // 右列「软件信息」（版本号 + 五枚托盘图标的署名与图标）
            LoadAboutPanel();

            UpdateAutoStartHint();
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateAutoStartHint()
    {
        if (AutoStart.IsEnabled())
        {
            var cmd = AutoStart.CurrentCommand();

            // ★ 按注册表里那条命令**实际**带没带参数来说，而不是按界面上的勾选状态：
            //   万一有人手工改过注册表、或这条是旧版本登记的，这里显示的仍然是真相。
            var silent = cmd.Contains(StartupArgs.BackgroundFlag, StringComparison.OrdinalIgnoreCase);

            AutoStartHint.Text = (cmd.Length > 0 ? Loc.T("settings.autoStart.cmd", cmd) + "\n" : "")
                               + (silent
                                    ? Loc.T("settings.autoStart.silent")
                                    : Loc.T("settings.autoStart.direct"));
        }
        else
        {
            AutoStartHint.Text = Loc.T("settings.autoStart.hint");
            //
        }
    }

    // ============================================================
    //  本地数据
    // ============================================================
    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        if (LocalData.OpenInExplorer())
        {
            ShowInfo(InfoBarSeverity.Success, Loc.T("settings.data.opened", LocalData.Root));
        }
        else
        {
            ShowInfo(InfoBarSeverity.Warning, Loc.T("settings.data.openFailed", LocalData.Root));
        }
    }

    // ★★ 「自动导出」那一整段**已经不在这一页了**（2026-10 按用户要求）：
    //    它抽成了共用面板 Views/ExportSettingsPanel ——
    //    软件设置页与"托盘菜单点「定时自动导出」弹出的小窗"（Views/TrayExportWindow）
    //    装的是**同一个控件**，界面与操作完全一致，并且两边实时同步
    //    （同步机制见 ExportSettingsPanel 的说明）。
    //    ★ 原来住在这里的那些方法（AutoExport_Toggled / Interval_Changed / Keep_Changed /
    //      ExportOnExit_Changed / ToInt / OpenExportFolder_Click / PinExportFolder_Click /
    //      ExportNow_Click / LastExportText / FormatTime）连同控件一起搬过去了。

    // ============================================================
    //  后台运行
    // ============================================================
    private void TrayOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        _state.Settings.CloseToTray = CloseToTrayCheck.IsChecked == true;
        _state.Settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        _state.Settings.Save();
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        var wanted = AutoStartCheck.IsChecked == true;

        // 自启命令里要带什么参数，由旁边那两个选项决定：
        //   --background  开机静默运行（不弹主界面）
        //   --delay N     开机后延迟 N 秒再起步
        var (ok, message) = AutoStart.Apply(wanted, StartBackgroundCheck.IsChecked == true, DelaySeconds());

        if (!ok)
        {
            // 写注册表失败：把开关拨回真实状态，并说明原因
            _loading = true;
            AutoStartCheck.IsChecked = AutoStart.IsEnabled();
            _loading = false;

            ShowInfo(InfoBarSeverity.Warning, Loc.T("settings.autoStart.failed", message));
            UpdateStartupOptionState();
            UpdateAutoStartHint();
            return;
        }

        _state.Settings.StartWithWindows = wanted;
        _state.Settings.Save();

        UpdateStartupOptionState();
        UpdateAutoStartHint();

        ShowInfo(InfoBarSeverity.Success, wanted ? Loc.T("settings.autoStart.on") : Loc.T("settings.autoStart.off"));
    }

    // ------------------------------------------------------------
    //  开机启动方式：静默运行 / 延迟启动
    //  ★ 这两项不各自去写注册表，改的是**同一条启动命令的写法**
    //    （"…\HensieyeQuant.exe" --background --delay 20），
    //     所以它们必须有"随 Windows 启动"开着才有意义。
    // ------------------------------------------------------------

    /// <summary>静默启动勾选变了。</summary>
    private void StartupOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        _state.Settings.StartInBackground = StartBackgroundCheck.IsChecked == true;
        _state.Settings.Save();
        ReapplyAutoStart();
    }

    /// <summary>延迟秒数变了（改数字、点微调、清空都走这里）。</summary>
    private void StartupDelay_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading) return;

        var seconds = DelaySeconds();
        if (_state.Settings.StartupDelaySeconds == seconds) return;   // 值没变（含清空按 0 算）不必反复写盘

        _state.Settings.StartupDelaySeconds = seconds;
        _state.Settings.Save();
        ReapplyAutoStart();
    }

    /// <summary>
    /// 读延迟秒数。
    /// ★ NumberBox 被清空时 Value 是 NaN（不是 0），直接取整会得到垃圾值 —— 按 0 处理；
    ///   负数和超大值由控件的 Minimum/Maximum 挡住，这里再兜一次底。
    /// </summary>
    private int DelaySeconds()
    {
        var value = StartupDelayBox.Value;
        if (double.IsNaN(value) || value <= 0) return 0;
        return value > 600 ? 600 : (int)Math.Round(value);
    }

    /// <summary>
    /// 延迟 / 静默改完之后的收尾：更新界面状态，并在自启开着时把注册表里那条命令重写一遍。
    /// ★ 不重写的话会出现最难排查的那种不一致：设置改过了、注册表里还是旧命令，
    ///   下次开机照旧按老样子启动，而界面上显示"已生效"。
    /// </summary>
    private void ReapplyAutoStart()
    {
        UpdateStartupOptionState();

        if (!AutoStart.IsEnabled()) return;   // 没开自启：不用碰注册表，配置先记下来即可

        var (ok, message) = AutoStart.Apply(true, StartBackgroundCheck.IsChecked == true, DelaySeconds());
        if (!ok)
        {
            ShowInfo(InfoBarSeverity.Warning, Loc.T("settings.autoStart.reapplyFailed", message));
            return;
        }

        UpdateAutoStartHint();
        ShowInfo(InfoBarSeverity.Success, Loc.T("settings.autoStart.reapplied"));
    }

    /// <summary>
    /// 静默 / 延迟这两项只在"随 Windows 启动"开着时才有用，没开自启就让它们灰着 ——
    /// 免得出现"勾了静默启动、却没开开机自启"这种半截状态。
    /// </summary>
    private void UpdateStartupOptionState()
    {
        var on = AutoStartCheck.IsChecked == true;
        StartBackgroundCheck.IsEnabled = on;
        StartupDelayBox.IsEnabled = on;
    }

    // ------------------------------------------------------------
    //  版本与更新
    // ------------------------------------------------------------

    /// <summary>手动检查更新。查到就弹右下角那个更新提示窗（与自动检查是同一个入口）。</summary>
    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        ShowInfo(InfoBarSeverity.Informational, Loc.T("settings.update.checking"));

        try
        {
            // ★ 用带"失败与否"的那个版本：CheckAsync 把失败和"确实没有新版本"都算 null，
            //   在这里会变成"检查失败却显示已经是最新版本"，是句假话。
            var result = await Services.UpdateService.CheckDetailedAsync();

            if (result.Info is not null)
            {
                Services.UpdateCoordinator.Remember(result.Info);
                UpdateWindow.Prompt(result.Info);
                RefreshPendingUpdateLink();
                ShowInfo(InfoBarSeverity.Informational,
                    Loc.T("settings.update.found", result.Info.Version));
                return;
            }

            if (result.Failed)
            {
                ShowInfo(InfoBarSeverity.Warning, Loc.T("settings.update.failed", result.Error));
                return;
            }

            ShowInfo(InfoBarSeverity.Success,
                Loc.T("settings.update.latest", Services.AppVersion.Text));
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Warning, Loc.T("settings.update.failed", ex.Message));
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    // ============================================================
    // ============================================================
    //  外观：主题 / 行间七彩分割线
    // ============================================================
    private void Theme_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        var mode = ThemeDarkRadio.IsChecked == true ? "dark"
                 : ThemeLightRadio.IsChecked == true ? "light"
                 : "system";

        _state.Settings.Theme = mode;
        _state.Settings.Save();

        // ★ 立刻套用：设置页自己也必须马上变色，
        //   否则用户会怀疑"到底生效没有"，进而反复点。
        App.Main?.ApplyTheme();
    }

    /// <summary>
    /// 彩色渐变分割条：关掉后，表格里行与行之间换成一条普通细线。
    ///
    /// ★ 真正决定"画哪种线"的地方在 ClassQuantPage.RenderTable：
    ///   它读 AppSettings.RainbowRowLines，在 RainbowRowLine（渐变刷）
    ///   与 TableLine（普通表格线色）之间二选一。
    /// ★ 表格页切走时实例会被丢弃、下次进来重新读设置，所以
    ///   "改完切回表格"就生效，这里不需要去通知它重画。
    /// ★ Save() 之后 SettingsSync 会去抖推到服务器，两端的观感就一致了。
    /// </summary>
    private void RainbowLines_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        _state.Settings.RainbowRowLines = RainbowLinesSwitch.IsOn;
        _state.Settings.Save();

        ShowInfo(InfoBarSeverity.Informational, RainbowLinesSwitch.IsOn
            ? "已开启彩色渐变分割条，回到表格即可看到。"
            : "已换成普通分割线，回到表格即可看到。");
    }

    private void ShowInfo(InfoBarSeverity severity, string message)
    {
        PageInfo.Severity = severity;
        PageInfo.Message = message;
        PageInfo.IsOpen = true;
    }
}
