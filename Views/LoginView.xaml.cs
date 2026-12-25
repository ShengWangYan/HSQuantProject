using System;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace HensieyeQuant.Views;

/// <summary>
/// 账号窗口：注册 / 验证邮箱 / 登录 / 找回口令。
///
/// ★ 这个窗口里只有一件事是敏感的：口令。
///   口令只从 PasswordBox 读出来、直接交给 AuthApi、立刻丢弃：
///   不写日志、不进设置文件、不留在控件里（提交后清空）。
///   本地磁盘上只会出现加密后的令牌（见 SessionStore，DPAPI）。
/// </summary>
public sealed partial class LoginView : UserControl
{
    private readonly AuthApi _api = AppState.Current.Auth;
    private bool _busy;

    /// <summary>登录成功（或验证成功即登录）。外层据此进入主界面。</summary>
    public event EventHandler? SignedIn;

    /// <summary>XAML 里 {x:Bind L('key')} 的入口：取当前语言的文案。</summary>
    public string L(string key) => Loc.T(key);

    public LoginView()
    {
        InitializeComponent();

        // ★ 这个类原先是独立的账号窗口（LoginWindow）：自己设标题、自己定尺寸、
        //   自己上窗口材质、自己换窗口图标。
        //   按"所有操作都在一个容器里"的要求，它现在是主窗口里的**一层登录面板**：
        //   窗口的尺寸 / 位置 / 材质 / 图标统一由 MainWindow 负责，
        //   这里只保留"注册 / 验证邮箱 / 登录 / 找回口令"四个面板自身的逻辑。
        //   于是从打开软件到进入管理界面，窗口在桌面上的位置和大小全程不变。

        // ★★ 回车即登录（2026-10：这两个框现在住在右侧那张表单里）——
        //    以前走的是聊天窗那条"发送"（LoginSend_Click，按步骤判断该发账号还是口令），
        //    现在直接调登录逻辑：口令框里按回车 = 点「登录」按钮，
        //    这是任何登录界面最基本的期望。
        LoginPassword.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) Login_Click(this, e); };
        LoginIdentifier.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) Login_Click(this, e); };
        VerifyCode.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) Verify_Click(this, e); };

        // ★ 激活这一步（2026-10-15 新增）：在密钥框里按回车 = 点「激活」——
        //   和上面几个框同一个期望，用户不用去够鼠标。
        ActivateKey.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) ActivateSubmit_Click(this, e); };

        // ★ 预填上次登录成功用过的账号 / 邮箱（见 AppSettings.RememberedLogin）。
        //   每天都要手打一遍邮箱很烦，而"记住账号"不涉及口令，没有额外风险；
        //   而且它只存本机、不进同步白名单（PortableSnapshot），不会跟着账号上云。
        try
        {
            // ★ 上次登录成功用过的账号仍然预填着（见 AppSettings.RememberedLogin）。
            //   ★★ 2026-10 之后它不再触发那一屏对话（口令登录已按用户要求从界面上移除），
            //      而是给"忘记口令"那一条路当默认值 —— 见 ShowForgot_Click
            //      （它会把这里的内容抄进 ForgotIdentifier）。
            LoginIdentifier.Text = AppState.Current.Settings.RememberedLogin;
        }
        catch
        {
            // 读不到设置不影响登录
        }

        // 开源演示版：预填公开账号，方便协作者直接登录查看。
        try
        {
            if (LocalDemoBackend.Enabled)
            {
                if (string.IsNullOrWhiteSpace(LoginIdentifier.Text))
                    LoginIdentifier.Text = LocalDemoBackend.DemoUser;
                LoginPassword.Password = LocalDemoBackend.DemoPassword;
            }
        }
        catch
        {
        }

        // ★★ 2026-12：品牌动画与输入线等代码创建的元素也跟随深浅色主题（原来写死黑色，
        //   深色模式下黑字压在深色纯色背景上看不见）。见 ApplyBrandTheme。
        ActualThemeChanged += (_, _) => ApplyBrandTheme();
        ApplyBrandTheme();

        // ★ 排版完成后再量几个面板的高度（必须等 Loaded：这时才知道卡片实际有多宽，
        //   文案换行才量得准）。见 FixPanelSize 的说明。
        Loaded += (_, _) =>
        {
            FixPanelSize();
            ApplyBrandTheme();
            FitAllFormScrolls();
            PlaceFieldText();
        };

        SizeChanged += (_, _) => FitAllFormScrolls();

        // ★ 这一层被换掉（进主界面）时把扫码轮询停掉：
        //   定时器挂在界面队列上，界面都不在了还每 1.5 秒问一次服务器是白耗
        //   （而且回来时会拿着一个已经废掉的票号）。
        Unloaded += (_, _) =>
        {
            StopQr();
            try { _typingTimer?.Stop(); } catch { }     // 打字机也别在页面没了以后还在跑

            // ★ 开发者那一层（放视频的那个）：它开着的时候视频正在响 ——
            //   登录层被换掉（进主界面 / 窗口关了）时一定要停，不然声音会跟着走。
            //   （正常情况下它盖在整屏上、用户点不了登录，这条是"兜底"那条路。）
            try { Credits.Hide(); } catch { }
        };

        // ★★ 右下角那两行（版权 / 版本 + 团队）：取自 Services/Legal，
        //    与"学生首页底部那两行"**同一个来源**（见 Services/Legal.cs 的说明）。
        //    ★ 放在构造函数里而不是 Show 里：这两行跟当前停在哪一屏无关，打开就该有。
        RefreshLegal();

        // ★★ 右上角的语言选择（2026-10 按用户要求，纯原生控件见 LoginView.xaml）：
        //    菜单项按 Loc.Supported 生成，当前语言打个对勾。
        BuildLanguageMenu();

        Show(login: true);
    }

    /// <summary>
    /// 填右下角那两行（版权 / 版本 + 团队）。
    /// ★ 与 StudentHubPage.RefreshLegal 同一套做法：取不到就留空 ——
    ///   一行声明绝不能让人用不了软件（见 Services/Legal.cs 里那条说明）。
    /// </summary>
    private void RefreshLegal()
    {
        try
        {
            LegalRights.Text = Legal.RightsText;
            LegalNote.Text = Legal.NoteText;
        }
        catch
        {
            // 留空即可
        }
    }

    // ============================================================
    //  右上角的语言选择（2026-10 按用户要求）
    // ------------------------------------------------------------
    //  ★ 纯原生：控件是 DropDownButton + MenuFlyout（见 LoginView.xaml），
    //    连弹出的动画都是系统自带的 —— 这里只负责"有哪些语言、点了哪个"。
    //  ★★ 与设置页是**同一套**切法（见 SettingsPage 里那段）：先写进设置并落盘、
    //    再换词条表、最后让整个界面重来一遍（App.Main.ApplyLanguage）。
    //    绝不自己发明第二套 —— 否则两个入口切出来的状态迟早会不一致。
    // ============================================================

    /// <summary>按 Loc.Supported 生成语言列表，并给当前语言打一个对勾。</summary>
    private void BuildLanguageMenu()
    {
        try
        {
            LangListItems.Children.Clear();

            foreach (var (code, name) in Loc.Supported)
            {
                var selected = string.Equals(code, Loc.Current, StringComparison.OrdinalIgnoreCase);
                var row = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(0),
                    Tag = code,
                };
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                line.Children.Add(new FontIcon
                {
                    Glyph = selected ? "\uE73E" : "\uE8FB",
                    FontSize = 12,
                    Opacity = selected ? 1 : 0,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                line.Children.Add(new TextBlock
                {
                    Text = name,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 14,
                });
                row.Content = line;
                row.Click += (_, _) =>
                {
                    CloseLanguageList();
                    SwitchLanguage(code);
                };
                LangListItems.Children.Add(row);
            }

            LangButtonText.Text = ShortLanguageName();
        }
        catch
        {
            // 菜单建不出来也不影响登录：只是按钮上没字而已
        }
    }

    private void LangButton_Click(object sender, RoutedEventArgs e)
    {
        if (LangListPanel.Visibility == Visibility.Visible) CloseLanguageList();
        else OpenLanguageList();
    }

    private void OpenLanguageList()
    {
        try
        {
            LangListPanel.Visibility = Visibility.Visible;
            var transform = LangListPanel.RenderTransform as Microsoft.UI.Xaml.Media.CompositeTransform
                            ?? new Microsoft.UI.Xaml.Media.CompositeTransform();
            LangListPanel.RenderTransform = transform;

            var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            var ease = new Microsoft.UI.Xaml.Media.Animation.CubicEase
            {
                EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
            };

            void Add(string property, double from, double to, object target)
            {
                var anim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                    EasingFunction = ease,
                };
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(anim, (DependencyObject)target);
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(anim, property);
                storyboard.Children.Add(anim);
            }

            Add("Opacity", 0, 1, LangListPanel);
            Add("ScaleX", 0.96, 1, transform);
            Add("ScaleY", 0.96, 1, transform);
            Add("TranslateY", -8, 0, transform);
            storyboard.Begin();
        }
        catch
        {
            LangListPanel.Visibility = Visibility.Visible;
            LangListPanel.Opacity = 1;
        }
    }

    private void CloseLanguageList()
    {
        try
        {
            LangListPanel.Visibility = Visibility.Collapsed;
            LangListPanel.Opacity = 0;
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>
    /// 按钮上显示的语言名：取 Supported 里那个名字**去掉括号注释**的部分
    /// （例如 "简体中文（中国大陆）" → "简体中文"）—— 那一长串在按钮上放不下。
    /// </summary>
    private static string ShortLanguageName()
    {
        foreach (var (code, name) in Loc.Supported)
        {
            if (!string.Equals(code, Loc.Current, StringComparison.OrdinalIgnoreCase)) continue;

            var cut = name.IndexOf('（');
            return cut > 0 ? name.Substring(0, cut) : name;
        }

        return Loc.Current;
    }

    /// <summary>
    /// 切到某个语言。★ 顺序与设置页完全一致（见 SettingsPage）：
    /// 先写进设置并落盘 → 换词条表 → 让整个界面重来一遍。
    /// ★ 任何一步失败都吞掉：绝不能因为换语言把人挡在登录页外面。
    /// </summary>
    private static void SwitchLanguage(string code)
    {
        try
        {
            if (string.Equals(Loc.Normalize(code), Loc.Current, StringComparison.OrdinalIgnoreCase)) return;

            var settings = AppState.Current.Settings;
            settings.Language = code;
            settings.Save();

            Loc.SetLanguage(code);
            App.Main?.ApplyLanguage();
        }
        catch
        {
            // 切不动就维持原语言
        }
    }

    /// <summary>
    /// 语言变了：把**这一屏自己的文案**重新取一遍（2026-10 修的 bug）。
    ///
    /// ★★ 为什么必须由这一屏自己做：
    ///    界面文字是 {x:Bind} 取的，而 {x:Bind} 默认**只在加载时算一次** ——
    ///    换语言后它不会自己重算，于是这一屏一直是老文字
    ///    （用户报的"语言更换后不改变"就是这个）。
    ///    ★ 窗口标题 / 左侧栏：MainWindow.ApplyChromeText 直接改文字；
    ///      Frame 里的内容页：RebuildShell() 重建 —— 但**登录层不在 Frame 里**
    ///      （它是 MainWindow.xaml 里的一层，整个运行期只建一次），两边都管不到它。
    ///
    /// ★ Bindings.Update() 就是"把所有 {x:Bind} 重新算一遍"（x:Bind 生成的那个绑定类）。
    /// ★ 另外两处**不是** x:Bind 的，各自再调一次：
    ///   右下角那两行（代码赋值）、右上角语言菜单（按 Loc.Supported 生成）。
    /// </summary>
    public void ReapplyLanguage()
    {
        try { Bindings.Update(); } catch { }

        RefreshLegal();
        BuildLanguageMenu();

        // ★ 激活屏那句说明是**代码拼的**（里面带当前账号名），x:Bind 管不到它 ——
        //   换了语言要重拼一遍（见 CurrentAccountText）。
        //   ★ 只在这一屏正露着的时候做：没露着就没有可显示的文本。
        try
        {
            if (ActivateFormLayer.Visibility == Visibility.Visible)
            {
                ActivateAccountText.Text = CurrentAccountText();
            }
        }
        catch
        {
            // 拼不出来也不影响切语言
        }

        // ★ 片尾字幕那一层：它的按钮文字也是 {x:Bind} 取的，同样不会自己重算
        //   （见 CreditsPanel.ReapplyLanguage）。
        try { Credits.ReapplyLanguage(); } catch { }

        // ★ 首屏那句标题是**打字机写上去的**（走代码，不是 x:Bind）——
        //   这里直接把新语言的整句写回去（不再重播打字机：换语言时静静地换掉更稳）。
        //   ★ 只在首屏露着的时候写：别的表单露着时它藏在那层下面，写了也看不见。
        try
        {
            if (MenuLayer.Visibility == Visibility.Visible)
            {
                MenuTitleGhost.Text = MenuTitleText;
                MenuTitle.Text = MenuTitleText;
            }
        }
        catch
        {
            // 写不上就保持原样
        }

        // 中间那行副标题（现在只有"验证邮箱"用得上）也是代码赋值的，跟着换一次
        try
        {
            SubtitleText.Text = VerifyFormLayer.Visibility == Visibility.Visible
                ? Loc.T("login.subtitle.verify")
                : "";
        }
        catch
        {
            // 取不到就保持原样
        }
    }

    // ============================================================
    //  固定面板尺寸
    // ============================================================
    private bool _panelSizeFixed;

    // 每张面板各自量出来的高度（0 = 还没量过，见 FixPanelSize / ApplyPanelHeight）
    private double _loginHeight;
    private double _registerHeight;
    private double _verifyHeight;
    private double _forgotHeight;      // 取「找回口令」两步里高的那个
    private double _qrHeight;

    /// <summary>
    /// 逐张量出「登录 / 注册 / 验证邮箱 / 找回口令 / 扫码」各自的高度。
    ///
    /// ★★ 2026-10 按用户要求改成**每张面板各自定高**
    ///    （原来是四张一起摆出来、取最高的那个写进 PanelHost）。
    ///    旧做法下登录卡（只有两个输入框）被撑到注册卡那么高，上下各留一大片空白 ——
    ///    用户截图里那一大块空白就是它。现在一张一张量：登录卡只占它自己那么大。
    ///    ★ 代价（用户已知悉并选择）：切到更高的那张（注册）时，卡片会变高一次。
    ///
    /// ★ 为什么量而不是写死一个数字：文案随语言变（中/英长度不同）、
    ///   系统的文字缩放也会变，量出来的高度永远刚好；
    ///   写死 480 这种数字，换个语言或加大字号就会把内容顶出去。
    ///
    /// ★ 整个过程是同步的（中间没有 await），量的时候虽然面板在开关，
    ///   也来不及渲染出画面，用户看不到闪烁。
    /// </summary>
    private void FixPanelSize()
    {
        if (_panelSizeFixed) return;
        _panelSizeFixed = true;

        try
        {
            // 先记住原本的可见状态，量完原样还原
            var loginVis = LoginPanel.Visibility;
            var registerVis = RegisterPanel.Visibility;
            var verifyVis = VerifyPanel.Visibility;
            var forgotVis = ForgotPanel.Visibility;
            var qrVis = QrPanel.Visibility;
            var step1Vis = ForgotStep1.Visibility;
            var step2Vis = ForgotStep2.Visibility;

            // ★ 一张一张量（每次只把那一张摆出来 —— 见 MeasureOnePanel）
            _loginHeight = MeasureOnePanel(LoginPanel, 0);
            _registerHeight = MeasureOnePanel(RegisterPanel, 0);
            _verifyHeight = MeasureOnePanel(VerifyPanel, 0);
            _qrHeight = MeasureOnePanel(QrPanel, 0);

            // 「找回口令」分两步、两步高度不同 —— 取高的那个（切到第二步时不会把内容顶掉）
            _forgotHeight = Math.Max(MeasureOnePanel(ForgotPanel, 1), MeasureOnePanel(ForgotPanel, 2));

            // 还原成"只有一个面板可见"的正常状态
            LoginPanel.Visibility = loginVis;
            RegisterPanel.Visibility = registerVis;
            VerifyPanel.Visibility = verifyVis;
            ForgotPanel.Visibility = forgotVis;
            QrPanel.Visibility = qrVis;
            ForgotStep1.Visibility = step1Vis;
            ForgotStep2.Visibility = step2Vis;

            // 量完立刻按"此刻露出来的那一张"设一次高度（不然还是上一次那个数）
            ApplyPanelHeight(login: loginVis == Visibility.Visible,
                             register: registerVis == Visibility.Visible,
                             verify: verifyVis == Visibility.Visible,
                             forgot: forgotVis == Visibility.Visible,
                             qr: qrVis == Visibility.Visible);
        }
        catch
        {
            // 量不出来就退回原来的"跟着内容变高"：难看一点，但不影响登录
        }
    }

    /// <summary>
    /// 只把某一张面板摆出来，量一次它的高度。
    /// ★ 不用自己清高度：<see cref="MeasurePanelHost"/> 第一件事就是清掉写死的 Height，
    ///   否则量到的是"上一次写死的那个值"而不是内容的真实高度。
    /// </summary>
    private double MeasureOnePanel(FrameworkElement panel, int forgotStep)
    {
        LoginPanel.Visibility = Visibility.Collapsed;
        RegisterPanel.Visibility = Visibility.Collapsed;
        VerifyPanel.Visibility = Visibility.Collapsed;
        ForgotPanel.Visibility = Visibility.Collapsed;
        QrPanel.Visibility = Visibility.Collapsed;

        panel.Visibility = Visibility.Visible;

        if (ReferenceEquals(panel, ForgotPanel))
        {
            ForgotStep1.Visibility = forgotStep == 1 ? Visibility.Visible : Visibility.Collapsed;
            ForgotStep2.Visibility = forgotStep == 2 ? Visibility.Visible : Visibility.Collapsed;
        }

        return MeasurePanelHost();
    }

    /// <summary>
    /// 按"现在露出来的是哪一张"把 PanelHost 的高度设成**那张自己的**高度。
    /// ★ 由 <see cref="Show"/> 在每次切面板时调用 —— 这就是"每张面板各自定高"的落点。
    /// ★ 还没量过（=0）时不动：保持 XAML 里的默认，总比设成 0 把内容压没强。
    /// </summary>
    private void ApplyPanelHeight(bool login = false, bool register = false, bool verify = false,
                                  bool forgot = false, bool qr = false)
    {
        var h = login ? _loginHeight
              : register ? _registerHeight
              : verify ? _verifyHeight
              : forgot ? _forgotHeight
              : qr ? _qrHeight
              : _loginHeight;

        if (h > 0) PanelHost.Height = h;
    }

    /// <summary>按当前可用宽度量一次面板区，返回它自然需要的高度。</summary>
    private double MeasurePanelHost()
    {
        // 先把写死的高度清掉，否则量到的是上一次写死的值，不是内容的真实高度
        PanelHost.ClearValue(FrameworkElement.HeightProperty);

        // 宽度用实际排版宽度；万一还没排过版（=0），按 440 减去 StackPanel 左右内边距算
        var width = PanelHost.ActualWidth > 0 ? PanelHost.ActualWidth : 440 - 48;
        PanelHost.Measure(new Size(width, double.PositiveInfinity));
        return PanelHost.DesiredSize.Height;
    }

    // ============================================================
    //  界面小工具
    // ============================================================
    /// <summary>品牌描完并钉到顶部后，再露出登录表单。</summary>
    private void RevealLoginAfterBrand()
    {
        try
        {
            if (ActivateFormLayer.Visibility == Visibility.Visible) return;
            LoginFormLayer.Visibility = Visibility.Visible;
            PlayFormIntro(LoginFormLayer);
            PlaceFieldText();
            RevealLoginForm();
        }
        catch
        {
            // 露不出来也不挡登录
        }
    }

    private void FitAllFormScrolls()
    {
        FitFormLayer(LoginFormLayer);
        FitFormLayer(RegisterFormLayer);
        FitFormLayer(ForgotFormLayer);
        FitFormLayer(QrFormLayer);
        FitFormLayer(VerifyFormLayer);
        FitFormLayer(ActivateFormLayer);
    }

    private static void FitFormLayer(Grid? layer)
    {
        if (layer is null) return;
        if (layer.Children.Count == 0 || layer.Children[0] is not ScrollViewer scroll) return;

        if (scroll.Content is StackPanel stack)
        {
            scroll.Content = null;
            stack.VerticalAlignment = VerticalAlignment.Center;
            stack.HorizontalAlignment = HorizontalAlignment.Center;
            scroll.Content = new Grid { Children = { stack } };
        }

        if (scroll.Content is FrameworkElement body)
        {
            var viewport = scroll.ViewportHeight > 0 ? scroll.ViewportHeight : scroll.ActualHeight;
            if (viewport > 0) body.MinHeight = viewport;
        }
    }

    /// <summary>
    /// 把登录流程里各输入框的文字放到框内正中，并保持放大后的字号。
    /// WinUI 的 TextBox / PasswordBox 模板里，文字有时会贴上沿，这里按可视树再摆一次。
    /// </summary>
    private void PlaceFieldText()
    {
        Control[] fields =
        {
            LoginIdentifier, LoginPassword,
            RegUsername, RegEmail, RegPassword, RegPassword2,
            ForgotIdentifier, ResetCode, ResetPassword, ResetPassword2,
            VerifyCode, ActivateKey,
        };

        foreach (var field in fields)
        {
            try
            {
                field.ApplyTemplate();
                CenterFieldContent(field);
            }
            catch
            {
                // 某一个框摆不正，不影响其它框
            }
        }
    }

    private static void CenterFieldContent(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scroll)
            {
                scroll.VerticalAlignment = VerticalAlignment.Center;
                scroll.VerticalContentAlignment = VerticalAlignment.Center;
            }
            else if (child is ContentPresenter presenter)
            {
                presenter.VerticalAlignment = VerticalAlignment.Center;
            }
            else if (child is TextBlock text)
            {
                text.VerticalAlignment = VerticalAlignment.Center;
            }

            CenterFieldContent(child);
        }
    }

    private void FormScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is ScrollViewer scroll && scroll.Parent is Grid layer)
            FitFormLayer(layer);
    }

    private void Show(bool login = false, bool register = false, bool verify = false, bool forgot = false,
                      bool qr = false, bool menu = false, bool replayMenu = true)
    {
        // ★★ 首屏菜单与另外几张卡片**互斥**（2026-10 按用户要求）：
        //    菜单那一层是铺满整个窗口的，卡片那几张是居中的一小块 ——
        //    同一时刻只可能有一个露着，否则会叠在一起。
        //    ★ 例外是那几张**右侧表单**（登录 / 注册 / 找回口令 / 扫码）：
        //      它们是"加"在首屏**右边**的（见四个 *FormLayer）—— 点一下之后
        //      左边那几项操作**继续留着**，右边长出对应的表单，
        //      所以这里把它们也算成"菜单要露面"。
        MenuLayer.Visibility = Visibility.Collapsed;
        CloseLanguageList();

        // ★★ 登录表单（2026-10 按用户要求）：右侧那张"只有文字与输入框"的表单，
        //    两个输入框是一条黑线、点进去也不出方框（见 LoginView.xaml 的 LoginFormLayer）。
        LoginFormLayer.Visibility = login ? Visibility.Visible : Visibility.Collapsed;

        // ★★ 注册表单（2026-10 按用户要求"和登录的显示一样"）：同样贴右侧、同样的黑线输入、
        //    同样没有卡片 —— 见 RegisterFormLayer。这几张表单是**互斥**的
        //    （Show 一次只会让其中一个为 true）。
        RegisterFormLayer.Visibility = register ? Visibility.Visible : Visibility.Collapsed;

        // ★★ 找回口令 / 扫码登录（2026-10 按用户要求"和那两个一样"）：
        //    同样贴右侧、同样的黑线输入、同样没有卡片 —— 见 ForgotFormLayer / QrFormLayer。
        ForgotFormLayer.Visibility = forgot ? Visibility.Visible : Visibility.Collapsed;
        QrFormLayer.Visibility = qr ? Visibility.Visible : Visibility.Collapsed;

        // ★★ 激活这一步（2026-10-15 新增）**不在 Show 的体系里** ——
        //    它不是"请选择你的操作"里的某一项，而是登录成功之后的第二关
        //    （见 EnterWorkspaceOrActivate / ShowActivateForm）。
        //    所以这里一律收起来：任何一次"回到某一屏"都不该把上一回的激活屏留在那儿。
        ActivateFormLayer.Visibility = Visibility.Collapsed;

        // ★★ 表单的入场动画（2026-10 按用户要求"点左侧那几项后右侧要有原生动画"）：
        //    哪一张露出来就给哪一张播一段 —— 淡入 + 从右侧滑入（见 PlayFormIntro）。
        //    ★ 必须放在 Visibility 那几行**之后**：先让它可见，动画才有东西可动。
        //    ★ 首屏菜单本身不走这里：它那套是"打字机 + 四项依次淡入"（见 ResetMenu）。
        // 品牌还在正中描线时，先把表单收起来，避免字和输入框叠在一起。
        var holdForBrand = login && (!_brandPlayed || _brandRunning);
        if (holdForBrand)
        {
            LoginFormLayer.Visibility = Visibility.Collapsed;
            RegisterFormLayer.Visibility = Visibility.Collapsed;
            ForgotFormLayer.Visibility = Visibility.Collapsed;
            QrFormLayer.Visibility = Visibility.Collapsed;
            VerifyFormLayer.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (login) PlayFormIntro(LoginFormLayer);
            if (register) PlayFormIntro(RegisterFormLayer);
            if (forgot) PlayFormIntro(ForgotFormLayer);
            if (qr) PlayFormIntro(QrFormLayer);
        }

        // ★★ 左侧那四项的"当前项"提示（2026-10 按用户要求）：
        //    哪一项打开了右边的内容，它**文字左边**就亮起一个"右箭头"
        //    （系统原生图标 Symbol.Forward，见 LoginView.xaml 那四个槽）。
        //    ★ 用 Opacity 而不是 Visibility：图标**一直占着位置** ——
        //      切换选中项时四项文字与标题一个像素都不会挪（这是前面几轮反复要求的那条）。
        MenuLoginMark.Opacity = login ? 1 : 0;
        MenuRegisterMark.Opacity = register ? 1 : 0;
        MenuForgotMark.Opacity = forgot ? 1 : 0;
        MenuQrMark.Opacity = qr ? 1 : 0;

        // ★ 下面这四张卡片**都不再露面**（2026-10）：内容要么搬去了右侧表单、
        //   要么已经不用了；它们只留作"将来要接回来"的备份（结构与代码都完整）。
        LoginPanel.Visibility = Visibility.Collapsed;
        RegisterPanel.Visibility = Visibility.Collapsed;
        ForgotPanel.Visibility = Visibility.Collapsed;
        QrPanel.Visibility = Visibility.Collapsed;

        // ★ 验证邮箱那一屏**仍然是原来的居中卡片**（2026-10 这一轮没动它）：
        //   它是注册成功之后的下一步，也是这几张里唯一还用卡片外观的。
        VerifyPanel.Visibility = Visibility.Collapsed;
        VerifyFormLayer.Visibility = verify ? Visibility.Visible : Visibility.Collapsed;
        if (verify) PlayFormIntro(VerifyFormLayer);

        // ★★ 卡片高度跟着**这一张**走（2026-10 按用户要求"每张面板各自定高"）：
        //    登录卡就不再被注册卡撑高、上下留一大片空白了。
        ApplyPanelHeight(login: login, register: register, verify: verify, forgot: forgot, qr: qr);

        // ★★ 副标题（居中那一行的说明文字）：2026-10 之后**只有"验证邮箱"还需要它** ——
        //    登录 / 注册 / 找回口令 / 扫码都搬去右侧表单了，各自在表单里带着自己的说明
        //    （再在屏幕中间写一句就成了重复、而且位置上跟表单对不上）。
        //    ★ 空串时这行 TextBlock 不占高度，界面上等于没有它。
        //    ★ 首屏菜单也不写副标题：它那个打字机标题就够说明了（见 MenuTitle）。
        SubtitleText.Text = verify ? Loc.T("login.subtitle.verify") : "";

        // ★★ 表单露面时安放焦点（见两个 Reveal*）：
        //    登录 → 账号已预填就把光标放到口令上，少敲一步；
        //    注册 → 放第一个框（用户名）上，直接开始填。
        if (login) RevealLoginForm();
        if (register) RevealRegisterForm();

        // ★ 找回口令 → 光标落在"账号或邮箱"上（第一步就是填它）；
        //   扫码那一屏不需要焦点（没有可输入的框，见 QrFormLayer）。
        if (forgot) RevealForgotForm();

        // ★★ 离开扫码那一屏就把轮询停掉（2026-10 补的）：
        //    否则"扫一下 → 又点了别的操作"之后，它会每 1.5 秒接着问服务器，
        //    一直到那张票过期为止 —— 白耗电、白耗流量，而界面早就不看它了。
        //    ★ 只在这一屏**不再露出**时停：点「换一张」走的是 StartQrAsync（不经过这里），
        //      所以不会把正等着的那张票误停。
        if (!qr) StopQr();

        // ★★ 首屏：**先播顶部那行 HSQuant 的描线动画，播完之后**才开始下方那列文字
        //    （2026-10 按用户要求："HSQuant 加载完毕后下方才加载"）。
        //    ★ 只播一次：退出账号再回登录层时不重播（见 PlayBrandIntro 的 _brandPlayed）。
        //    ★ 顺序由此变成：描线（7 个字母依次）→ 上墨 → 打字机标题 → 四项依次淡入。
        //
        // ★★ _menuStarted 拦的是"同一屏被连续叫了两回"（2026-10 修的 bug）：
        //    启动时 Show(menu: true) 会被调用**两次** —— 构造函数一次、
        //    MainWindow.ShowLoginLayer 里的 ShowStartMenu 又一次。
        //    第一回开始播那段动画；第二回因为"已经播过"就**立刻**把下方那列跑了一遍，
        //    随后动画收尾又跑一遍 —— 表现就是用户看到的"左侧文字列加载了两次"。
        //    ★ 离开首屏（切到任意一张表单）时把它清掉：这样"点返回登录"回来时
        //      首屏仍然照旧重播一次（一直以来的行为），只是同一屏内不再重复。
        if (login || menu)
        {
            if (replayMenu && !_menuStarted)
            {
                _menuStarted = true;
                PlayBrandIntro(login ? RevealLoginAfterBrand : null);
            }
        }
        else
        {
            _menuStarted = false;
        }

        PlaceFieldText();
    }

    /// <summary>
    /// 找回口令那一屏露面时安放焦点：落在"账号或邮箱"上，直接可以开始填。
    /// ★ 只放第一步那一个框：第二步（验证码 + 新口令）是发码成功后才露出来的，
    ///   那会儿用户正看着网页/邮箱里的验证码，回来自己会点进去（见 ForgotSend_Click）。
    /// </summary>
    private void RevealForgotForm()
    {
        try { ForgotIdentifier.Focus(FocusState.Programmatic); }
        catch
        {
            // 焦点设不上不影响找回口令
        }
    }

    /// <summary>
    /// 注册表单露面时安放焦点：落在第一个框（用户名）上，省得用户还要先点一下。
    /// ★ 与 <see cref="RevealLoginForm"/> 是同一个道理，只是那一屏有"上次用过的账号"可预填，
    ///   所以它会直接把光标推到口令框；这一屏没有可预填的东西，一律从头开始。
    /// </summary>
    private void RevealRegisterForm()
    {
        try { RegUsername.Focus(FocusState.Programmatic); }
        catch
        {
            // 焦点设不上不影响注册
        }
    }

    /// <summary>
    /// 登录表单露面时安放焦点。
    /// ★ 账号已经预填（上次登录成功用过的那个，见构造函数里的 RememberedLogin）
    ///   → 光标直接落在口令上；否则落在账号上。
    /// ★ 为什么这里不再调 ResetChat：那一屏按用户要求是**只有文字与输入框**的静态表单，
    ///   没有对话气泡、也没有"打完才出现"的那条黑线（见 LoginView.xaml 的 LoginFormLayer）。
    ///   ★ ResetChat 与聊天那一屏的代码仍然完整留着（它现在没人调）——
    ///     将来要把聊天式登录接回来，这里换回去即可。
    /// </summary>
    private void RevealLoginForm()
    {
        try
        {
            if (LoginIdentifier.Text.Trim().Length > 0) LoginPassword.Focus(FocusState.Programmatic);
            else LoginIdentifier.Focus(FocusState.Programmatic);
        }
        catch
        {
            // 焦点设不上不影响登录
        }
    }

    /// <summary>
    /// 口令框右边那颗"查看"按钮（2026-10 按用户要求）——**登录 / 注册口令 / 确认口令**三处共用这一个。
    ///
    /// ★ 它怎么知道该管哪个框：口令框与这颗按钮是**同一个格子（Grid）里的兄弟**，
    ///   所以从按钮往上找到那个格子、再从孩子里挑出 PasswordBox 就行（见下面的 ①）。
    ///   斜杠则是**按钮自己内容**里的那个 Rectangle（见 ②）。
    ///   于是"每加一个口令框"只需要在 XAML 里复制一份结构，**代码一行都不用改**。
    ///
    /// ★ 只做两件事：把 PasswordBox 自己的 <c>PasswordRevealMode</c> 在 Hidden / Visible 之间
    ///   切一下，并把那条斜杠的显隐对上。
    /// ★★ 明文的显示与隐藏**仍然由 PasswordBox 自己负责** —— 我们没有自己造一个 TextBox
    ///   去冒充口令框，所以不会出现"两套状态对不上"（比如清空口令时明文残留）。
    /// ★ 为什么不用控件自带的那个显示按钮：把 PasswordRevealMode 设成 Visible 之后，
    ///   它在本页这套"透明底 + 黑线"的重写下没有露出来（试过，用户看不到）——
    ///   于是自己放一颗按钮（见 LoginView.xaml 里那三组 Grid）。
    /// </summary>
    private void TogglePasswordReveal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not FrameworkElement button) return;

            // ① 口令框：与按钮同在一个 Grid 里的那个 PasswordBox
            PasswordBox? box = null;
            if (button.Parent is Panel host)
            {
                foreach (var child in host.Children)
                {
                    if (child is PasswordBox found)
                    {
                        box = found;
                        break;
                    }
                }
            }

            if (box is null) return;

            // ② 斜杠：在按钮自己的内容里（那个 Grid 里除了眼睛图标，就是这条线）
            Microsoft.UI.Xaml.Shapes.Rectangle? slash = null;
            if (button is Button { Content: Panel content })
            {
                foreach (var child in content.Children)
                {
                    if (child is Microsoft.UI.Xaml.Shapes.Rectangle found)
                    {
                        slash = found;
                        break;
                    }
                }
            }

            // ③ 切状态（明文的显示 / 隐藏交给 PasswordBox 自己）
            var shown = box.PasswordRevealMode == PasswordRevealMode.Visible;
            box.PasswordRevealMode = shown ? PasswordRevealMode.Hidden : PasswordRevealMode.Visible;

            // ④ 斜杠按**切换之后**的状态重新算（2026-10 的教训，见下）：
            //    口令**看不到**（圆点）→ 斜线在；口令**看得到**（明文）→ 斜线收起。
            //    ★★ 必须从"同一个源头"（box.PasswordRevealMode）各算各的，不能拿上面那个 shown 推 ——
            //       上一版就是写成了 `shown ? Collapsed : Visible`，用的是**点之前**的状态，
            //       于是第一次点击的表现是"口令变成明文了、斜杠却还挂着"（看着像点了没反应）。
            if (slash is not null)
            {
                slash.Visibility = box.PasswordRevealMode == PasswordRevealMode.Hidden
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
        catch
        {
            // 切不动就保持原样：口令框本身仍然可用
        }
    }

    // ============================================================
    //  顶部 HSQuant 的描线动画（2026-10 按用户要求）
    // ------------------------------------------------------------
    //  思路照 Apple 激活页那个 "hello"：**沿着笔画把线一点点画出来**，不是"字出现"。
    //  WinUI 里能原样做到这一点的是 Shape 的两个属性：
    //    · StrokeDashArray  —— 画一段"长 = 整条路径长度"的虚线；
    //    · StrokeDashOffset —— 把虚线的相位从"整条都落在空白段"推到"整条都落在实线段"，
    //      于是看起来就是被一笔一笔"描"出来的。
    //  ★ 这两个属性的单位是**线宽的倍数**（不是像素），所以生成脚本算好的
    //    dash = 路径长度 / 线宽 可以直接用（见 LoginBrandGlyphs.Dashes）。
    //  ★★ 数据是**单线笔迹**（Hershey 连笔草书的折线，不是字体的轮廓线）——
    //    所以**只描线、绝不填充**：
    //      · 描一条折线 = 笔尖走过的那条线（就像手写的墨迹）✓
    //      · 给它 Fill 就是拿"一支从上到下划过的笔迹"当闭合区域去填 ——
    //        填出来是一坨一坨的黑块 ✗（2026-10 就这么错过一次，用户一眼看出来了）。
    //    因此这里没有"上墨 / 填充"那一步：描完的样子就是最终的样子（一条手写线）。
    //  ★ 全程只用一段 Storyboard（合成线程跑、播完自动结束）：不引任何库、不用图片、
    //    不留定时器（与首屏那几段动画同一套做法）。
    // ============================================================

    /// <summary>顶部那行 HSQuant 的描线动画（同时只会有一段在跑）。</summary>
    private Microsoft.UI.Xaml.Media.Animation.Storyboard? _brandIntro;

    /// <summary>
    /// 顶部那行已经播过了吗？
    /// ★ 用户要求：**整个运行期只播一次** —— 登录过、又退出账号回到登录层时不再重播。
    ///   这是个实例字段，而这个界面（LoginView）在整个运行期只有一个实例
    ///   （由 MainWindow 一直持有，登录/退出只是显隐），所以它就等于"本次运行"。
    /// </summary>
    private bool _brandPlayed;

    /// <summary>
    /// 这一屏（首屏）的加载是否已经在进行中？
    /// ★ 拦的是"同一屏被连续叫两回"：启动时 Show(menu: true) 会来自构造函数与
    ///   MainWindow.ShowLoginLayer 两处（见 <see cref="Show"/> 里那段说明）——
    ///   少了它，下方那列文字会被加载两遍（用户看到的就是"加载了两次"）。
    /// ★ 切到任意一张表单（menu = false）时清掉，所以"返回登录"回来仍会重播一次。
    /// </summary>
    private bool _menuStarted;

    // ============================================================
    //  "重新打开"要用的三个标记（2026-10-15 按用户要求新增）
    // ------------------------------------------------------------
    //  用户要求："软件如果进入了激活界面，关闭软件再次打开，则 HSQuant 会再次加载"。
    //  这里就是让那行字的加载动画能被**再演一遍**（以及"演完之后该停在哪儿"）的三件套。
    // ============================================================

    /// <summary>
    /// 品牌动画（描线 → 上墨 → 上移钉顶）此刻是不是正在演。
    /// ★ 用来让"输入密钥"那一屏**排队等它播完**（见 ShowActivateStep）——
    ///   否则用户一睁眼看到的就是要密钥，加载动画等于白播。
    /// </summary>
    private bool _brandRunning;

    /// <summary>
    /// 品牌动画**整段**收尾之后要做的一次性动作（见 <see cref="StartWithBrandIntro"/>）。
    /// ★ 只做一次：<see cref="FinishBrand"/> 取走之后立刻清空。
    /// ★ 特意**独立于** <c>whenDone</c>：<see cref="ShowActivateStep"/> 那条路会用
    ///   自己的 <c>whenDone</c>（= null）重开一段动画，挂在原来那一段上的回调不能跟着丢。
    /// </summary>
    private Action? _afterBrand;

    /// <summary>
    /// 品牌动画收尾之后，要不要**直接停在"输入密钥"那一屏**（而不是跑下方的菜单进场）。
    /// ★ 由 <see cref="ShowActivateStep"/> 置上：调它的人要的就是"加载动画演完 → 输入密钥"。
    /// </summary>
    private bool _activateAfterBrand;

    /// <summary>描完之后"上墨"用的那条共享填充画刷（见 PlayBrandIntro）。</summary>
    private readonly Microsoft.UI.Xaml.Media.SolidColorBrush _brandFill =
        new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0, 0, 0))
        {
            Opacity = 0,
        };

    /// <summary>品牌标记描边用的共享画刷（颜色随主题切换，见 ApplyBrandTheme）。</summary>
    private readonly Microsoft.UI.Xaml.Media.SolidColorBrush _brandStroke =
        new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0, 0, 0));

    /// <summary>深浅色主题切换时，同步品牌动画画刷的颜色：浅色黑、深色白。</summary>
    private void ApplyBrandTheme()
    {
        try
        {
            var ink = ActualTheme == ElementTheme.Dark
                ? Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0xFF, 0x00, 0x00, 0x00);

            _brandFill.Color = ink;
            _brandStroke.Color = ink;
        }
        catch
        {
            // 颜色同步失败不影响登录
        }
    }

    /// <summary>
    /// 播顶部那行 HSQuant 的描线动画，**播完**再执行 <paramref name="whenDone"/>。
    /// ★ 用户要求："HSQuant 加载完毕后下方才加载" —— 于是这里把"开始下方菜单"这件事
    ///   挂在动画的收尾上（见 Show 里那句 `if (menu) PlayBrandIntro(ResetMenu);`）。
    /// ★ 已经播过（本次运行内）就直接执行后续动作：调用方不必自己判断。
    /// </summary>
    private void PlayBrandIntro(Action? whenDone)
    {
        if (_brandPlayed)
        {
            // ★ 品牌动画只播一次（进程内）：退出到登录层 / 进激活屏都不再重演。
            //   走 FinishBrand，好让 _afterBrand（启动等激活答复）与 whenDone 仍被调用。
            ShowCorners();
            FinishBrand(whenDone);
            return;
        }

        _brandPlayed = true;

        // ★ 从这一刻起"正在演" —— 这一段要跑到 PlayBrandMove 收尾才结束（见 FinishBrand）：
        //   · ShowActivateStep 靠它判断"要不要排队等"（见那里）；
        //   · 重播前 ResetBrandForReplay 也要把它清掉。
        _brandRunning = true;

        try
        {
            // 路径只搭一次（Canvas 建好就一直留着 —— 动画结束也不用撤）
            if (BrandCanvas.Children.Count == 0) BuildBrandPaths();

            var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();

            for (var i = 0; i < LoginBrandGlyphs.Paths.Length && i < BrandCanvas.Children.Count; i++)
            {
                if (BrandCanvas.Children[i] is not Microsoft.UI.Xaml.Shapes.Path path) continue;

                var dash = LoginBrandGlyphs.Dashes[i];

                // 起始状态：整条路径都在"空白段"里 → 一个字都看不见
                path.StrokeDashArray = new Microsoft.UI.Xaml.Media.DoubleCollection { dash, dash };
                path.StrokeDashOffset = dash;

                var draw = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
                {
                    From = dash,
                    To = 0,
                    // ★ 每个字母画多久 = BrandStrokeSpan（见那三个常量）
                    Duration = new Duration(TimeSpan.FromMilliseconds(BrandStrokeSpan)),

                    // ★★ 必须显式打开（2026-10 修的 bug）：
                    //    StrokeDashOffset **不是**"合成线程能动画"的属性，WinUI 会
                    //    **静默忽略**没打开这个开关的那条动画 —— 表现就是描线一动不动、
                    //    整行字一个都不出现（第一次就是因为这个，用户看不到任何东西）。
                    //    ★ 代价：这条动画跑在界面线程上（7 个字母、路径很短，
                    //      实测观感没问题）；描完就结束，不留后台动作。
                    EnableDependentAnimation = true,

                    EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
                    {
                        EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseInOut,
                    },

                    // ★"一个字母接一个字母"的节奏就在这一行：
                    //   第 i 个字母晚 Start + i×Step 起笔（两个数都在上面那三个常量里，
                    //   放慢/加快只改那里 —— 末笔时刻会自动跟着算）。
                    BeginTime = TimeSpan.FromMilliseconds(BrandStrokeStart + i * BrandStrokeStep),
                };

                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(draw, path);
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(draw, "StrokeDashOffset");
                storyboard.Children.Add(draw);
            }

            // ★★ 描完 → 整行"上墨"（填充淡入）：把描好的**轮廓**变成实心字母。
            //   ★ 2026-10 的一进一出：这一步在"轮廓数据"下**必须**有、
            //     在"单线笔迹数据"下**必须**没有（见 _brandFill 那段的 remarks）。
            //   ★ 排在**最后一个字母收笔之后**（BrandLastStrokeEnd）—— 不能提前，
            //     否则最后一个字母还没画完就开始上墨了。
            var tint = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(260)),
                BeginTime = TimeSpan.FromMilliseconds(BrandLastStrokeEnd()),

                // ★ 改的是一支**画刷**的透明度，不属于合成线程动画，
                //   不打开这个开关同样会被静默忽略 —— 那"上墨"这一下就不会发生。
                EnableDependentAnimation = true,

                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
                {
                    EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
                },
            };

            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(tint, _brandFill);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(tint, "Opacity");
            storyboard.Children.Add(tint);

            // ★ 收尾（第一段）：描线 + 上墨播完 → 交给下面那段"搬家"动画。
            //   ★★ 这里**不能** Stop()：那两条描线动画是 HoldEnd（结束后"按住"最后那个值），
            //      Stop 会把 StrokeDashOffset 退回本地值（= 整条落在空白段）——
            //      刚描好的字会当场消失。
            storyboard.Completed += (_, _) => PlayBrandMove(whenDone);

            _brandIntro = storyboard;
            storyboard.Begin();
        }
        catch
        {
            // 动画起不来 → 至少把后续动作做了：绝不能让这行字挡着登录
            // ★ 角落里那两处也得直接摆出来（否则永远不亮，因为淡入就挂在动画收尾上）
            ShowCorners();

            FinishBrand(whenDone);
        }
    }

    /// <summary>
    /// 第二段：把整块从**屏幕中间**搬到**上方中间**，到位后收尾（钉在顶部 + 执行 whenDone）。
    ///
    /// ★★ 为什么单独起一段 Storyboard，而不是把位移并进前面那一段（2026-10 修的 bug）：
    ///    位移量取决于**窗口高度**，而 <see cref="PlayBrandIntro"/> 是在**启动那一刻**
    ///    被调用的 —— 那时还没排版，量出来是 0，于是"To = 0"就等于没动，
    ///    用户看到的就是"描完之后没有移动到上方"。
    ///    现在位移量在**这一段开始时**才算：那时离启动已 1.9 秒，肯定排好了。
    ///
    /// ★ 位移动画跑在合成线程上，**不需要** EnableDependentAnimation
    ///   （与前面那两条描线 / 上墨的动画不同，见 PlayBrandIntro 里的说明）。
    /// </summary>
    private void PlayBrandMove(Action? whenDone)
    {
        try
        {
            var shift = BrandCanvas.RenderTransform as Microsoft.UI.Xaml.Media.TranslateTransform;
            if (shift is null)
            {
                shift = new Microsoft.UI.Xaml.Media.TranslateTransform();
                BrandCanvas.RenderTransform = shift;
            }

            var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();

            var move = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = 0,
                To = BrandMoveOffset(),
                Duration = new Duration(TimeSpan.FromMilliseconds(340)),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
                {
                    EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseInOut,
                },
            };

            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(move, shift);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(move, "Y");
            storyboard.Children.Add(move);

            storyboard.Completed += (_, _) =>
            {
                try
                {
                    // 先 Stop 再改：这条是 HoldEnd（结束后"按住"最后那个值），
                    // 不 Stop 的话下面设的 Y = 0 会被它盖掉。
                    storyboard.Stop();

                    // ★ 把"位移"换成**布局本身**：这样之后窗口缩放 / 最大化，
                    //   它仍然钉在顶部，不会带着偏移跑。
                    BrandCanvas.VerticalAlignment = VerticalAlignment.Top;
                    BrandCanvas.Margin = new Thickness(0, 12, 0, 0);
                    shift.Y = 0;
                }
                catch
                {
                    // 摆不回顶部也只是位置差一点：不影响下面的加载
                }

                // ★★ 到这里 HSQuant 那行**已经"写"完、并且钉在顶部**了 ——
                //    从这一刻起才让角落里那两处（右下角版权 / 左下角开发人员）露出来
                //    （2026-10-15 按用户要求："固定之后才会出现"）。
                //    ★ 顺序：先钉位置（上面那几行）→ 再淡入，不能反 ——
                //      反了就是"字还在往上走，角落已经亮了"。
                PlayCornerIntro();

                FinishBrand(whenDone);
            };

            storyboard.Begin();
        }
        catch
        {
            // 起不来就直接执行后续动作（停在中间也比卡住强）
            // ★ 角落里那两处也一并摆出来
            ShowCorners();

            FinishBrand(whenDone);
        }
    }

    /// <summary>
    /// 品牌动画**整段**（描线 → 上墨 → 上移钉顶）跑完（或起不来）时的收口。
    /// ★ 全流程**只有这里**把 <see cref="_brandRunning"/> 放回 false ——
    ///   三段动画的每一个出口（正常收尾 / 两处兜底 catch）都汇到这儿，
    ///   否则"正在演"这个状态会一直挂着，激活屏就永远排不上队。
    /// ★ 收口的两种去向（见用户要求："演完之后该停在哪儿"）：
    ///   · <see cref="_activateAfterBrand"/> 为真 → 直接露"输入密钥"，**不跑**下方菜单进场；
    ///   · 否则照旧执行 <paramref name="whenDone"/>（首屏那列文字的进场）。
    /// </summary>
    private void FinishBrand(Action? whenDone)
    {
        _brandRunning = false;

        // ★ 先取走"演完要做的那件事"并立刻清空：它只该做一次
        var after = _afterBrand;
        _afterBrand = null;

        if (_activateAfterBrand)
        {
            _activateAfterBrand = false;
            try { SignedIn?.Invoke(this, EventArgs.Empty); } catch { }
        }
        else
        {
            try { whenDone?.Invoke(); } catch { }
        }

        // ★ 排在这一段**最后**：让上面那一屏先摆好，再让主窗口决定"接着进哪儿"
        try { after?.Invoke(); } catch { }
    }

    /// <summary>
    /// "启动时先演一遍加载动画、演完再决定进哪一屏"的开场（2026-10-15 新增）。
    ///
    /// ★★ 谁会用：主窗口在**会话还在、但本地看不出"已激活"**时（见 MainWindow 构造函数）——
    ///   那时候不能直接进软件：未激活的账号会"先闪一下表格、窗口还被放大，
    ///   然后服务器答复没激活再被赶回来"（用户 2026-10-15 报的就是这个）。
    ///   所以先停在这一层演动画，等服务器那一句答复（见参数说明）。
    ///
    /// ★ 只露品牌那行字：**不发首屏菜单**（"请选择你的操作" + 那几项）——
    ///   这条路最后要么进软件、要么停在"输入密钥"，中间闪一下菜单只会让人以为点错了。
    ///
    /// ★ <paramref name="afterBrand"/> 就是"演完之后该做的事"，它会在动画整段收尾时被调一次
    ///   （见 <see cref="FinishBrand"/>）；中途有人插进来要求看"输入密钥"也不影响它 ——
    ///   那是另一条 <c>whenDone</c>，丢不了这一条。
    /// </summary>
    public void StartWithBrandIntro(Action? afterBrand)
    {
        try
        {
            _afterBrand = afterBrand;
            _activateAfterBrand = false;

            // 只留品牌那一行：首屏菜单与几张卡片全部收起来
            Show(menu: false);
        }
        catch
        {
            // 摆不成"纯动画"也接着往下走：动画本身照旧
        }

        // ★ 动画多半**已经在演**了 —— LoginView 的构造函数那句 Show(menu: true) 刚刚起的那一段。
        //   构造到现在只有几毫秒，所以直接搭上去就行（不必重播，重播反而会看到"抖动一下"）。
        if (_brandRunning) return;

        // ★ 2026-12-03：已经播过就不再 Reset/重播 —— 只把收尾回调跑掉。
        PlayBrandIntro(null);
    }

    /// <summary>
    /// 立刻露"输入密钥"这一屏，**不再重演**加载动画。
    /// ★ 给"动画已经演完、只是服务器答复晚了一步"那条路用
    ///   （见 MainWindow.OnStartupBrandDone）—— 那时候再演一遍就是纯粹干等。
    /// </summary>
    public void ShowActivateStepNow()
    {
        try
        {
            if (!_api.IsSignedIn) return;
            SignedIn?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // 摆不出来就停在当前这一屏
        }
    }

    /// <summary>
    /// 把品牌动画**重置成"从没播过"的样子**，好让它从头再演一遍
    /// （2026-10-15 按用户要求："软件如果进入了激活界面，关闭软件再次打开，
    ///   则 HSQuant 会再次加载"）。
    ///
    /// ★★ 为什么非得重置，而不是直接再 Begin 一次：
    ///   启动那一刻 LoginView 的构造函数已经拿"没人看见"的登录层演过一遍了
    ///   （那时会话还在、界面直接进了软件里），于是：
    ///     · <see cref="_brandPlayed"/> 已经是 true —— 再调 PlayBrandIntro 会被它直接挡回去；
    ///     · 那行字已经被搬到**屏幕顶部**（见 PlayBrandMove 收尾），不重置就会"从顶上再描一遍"；
    ///     · 上墨那支画刷（_brandFill）的不透明度停在 1，不归零的话重播时字一出来就是实心的。
    ///   所以先把这三样推回起点，再播。
    /// ★ 顺带把 <see cref="_menuStarted"/> 置真：这次重播**只为了激活屏**，
    ///   不该再顺带把首屏那列操作也点着（见 Show 里那段说明）。
    /// </summary>
    private void ResetBrandForReplay()
    {
        // 停机：上一次（很可能还看不见的那一次）没播完也不能由着它继续改属性
        try { _brandIntro?.Stop(); } catch { }

        _brandPlayed = false;
        _brandRunning = false;
        _menuStarted = true;

        try
        {
            // 回到"屏幕正中"的起始姿态（播完那次已经把它钉在顶部了）
            BrandCanvas.VerticalAlignment = VerticalAlignment.Center;
            BrandCanvas.Margin = new Thickness(0);

            if (BrandCanvas.RenderTransform is Microsoft.UI.Xaml.Media.TranslateTransform shift)
            {
                shift.Y = 0;
            }

            // 上墨那支画刷回到全透明：重播时要重新"上"一次墨
            _brandFill.Opacity = 0;
        }
        catch
        {
            // 摆不回起始姿态也只是观感差一点：不影响这一屏能不能出来
        }
    }

    /// <summary>
    /// 第三段：屏幕四周那三处（右上角**语言按钮**、右下角「版权 / 版本」、
    /// 左下角「开发人员」）**淡入**。
    ///
    /// ★★ 为什么要有这一段（2026-10-15 按用户要求）：
    ///    品牌那行 HSQuant 从出现在屏幕正中、"写"出来、再上移钉到顶部的**整个过程**里，
    ///    屏幕四周必须干干净净 —— 这三处要等它**固定住之后**才出现。
    ///    否则一进软件就是"字还没成形，角落已经堆着按钮和两行字"的样子。
    ///
    /// ★ 纯原生做法（用户要求"使用纯原生动画"）：
    ///    XAML 里这三处写的就是 <c>Opacity="0"</c>（一开始根本不亮），
    ///    这里只把**透明度**从 0 提到 1 —— 一条 Opacity 动画，跑在合成线程上，
    ///    **不需要** EnableDependentAnimation（与描线 / 上墨那两条不同），
    ///    也不会让任何东西重新排版。
    /// ★ 为什么三处错开（60 / 180 / 300ms）：它们分别在右上、右下、左下，离得远，
    ///    同时亮会像"整屏闪了一下"；错开后从上往下、从右往左一个个亮，看着有先后。
    /// ★ 幂等：重复调用只是又演一遍从 0→1，不会出错（正常只会在品牌动画收尾时走一次）。
    /// </summary>
    private void PlayCornerIntro()
    {
        try
        {
            var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();

            AddCornerFade(storyboard, LangPickerHost, 60);
            AddCornerFade(storyboard, LegalGroup, 180);
            AddCornerFade(storyboard, CreditsButton, 300);

            // ★ 淡入**结束**后才允许点击：见 XAML 里它们一开始 IsHitTestVisible="False"
            //   （看不见的时候不该被点中 —— 虽然透明，它们在布局里却一直占着那块位置）。
            storyboard.Completed += (_, _) =>
            {
                try { LangButton.IsHitTestVisible = true; } catch { }
                try { CreditsButton.IsHitTestVisible = true; } catch { }
            };

            storyboard.Begin();
        }
        catch
        {
            // 起不来就直接摆出来：绝不能因为一段动画让人看不到语言按钮 / 版权 / 开发人员入口
            ShowCorners();
        }
    }

    /// <summary>
    /// 往一段 Storyboard 里加一条"某个控件淡入"（纯 Opacity，合成线程动画）。
    /// ★ 不打开 EnableDependentAnimation —— Opacity 是合成线程能动的属性，
    ///   打开了反而多此一举（描线那条才必须打开，见 PlayBrandIntro 的说明）。
    /// </summary>
    private static void AddCornerFade(
        Microsoft.UI.Xaml.Media.Animation.Storyboard storyboard,
        Microsoft.UI.Xaml.UIElement target,
        double delayMs)
    {
        var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(420)),
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
            {
                EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
            },
        };

        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, target);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
    }

    /// <summary>
    /// 不播动画、**直接把屏幕四周那三处摆成"已经出现"的样子**。
    /// ★ 用在两处场合：
    ///   · 品牌动画只播一次 —— 回屏时不再演那整套（见 PlayBrandIntro 的早退分支）；
    ///   · 动画起不来时的兜底（否则它们永远不亮，因为淡入是挂在动画收尾上的）。
    /// </summary>
    private void ShowCorners()
    {
        try
        {
            LangPickerHost.Visibility = Visibility.Visible;
            LangPickerHost.Opacity = 1;
            LangPickerHost.IsHitTestVisible = true;
            LegalGroup.Opacity = 1;
            CreditsButton.Opacity = 1;
            LangButton.IsHitTestVisible = true;
            CreditsButton.IsHitTestVisible = true;
        }
        catch
        {
            // 摆不出来也不影响登录
        }
    }

    // ============================================================
    //  描线的三个节奏数（毫秒）—— **只在定义一处**，别的地方都用它们算
    // ------------------------------------------------------------
    //  ★ 2026-10 按用户要求整体放慢（"像苹果那样"）：
    //    原来 140 / 190 / 420（整行约 1.7 秒），现在 240 / 300 / 760（整行约 2.8 秒）。
    //  ★ 每个字母画 760ms、彼此只错开 300ms —— 也就是说**相邻字母是重叠着画的**，
    //    看着像一笔连着一笔地写下去；想改成"写完一个再写下一个"，
    //    把 BrandStrokeStep 调到 ≥ BrandStrokeSpan 即可（数字在下面）。
    //  ★ 为什么提成常量：逐字母那条动画与"最后一个字母何时收笔"（BrandLastStrokeEnd）
    //    必须用同一组数，否则"上墨"会早于末笔开始 —— 原来两边各写一遍数字，
    //    2026-10 就因为改一处忘一处出过一次。
    // ============================================================

    /// <summary>起笔延迟：第一笔之前先静一下（毫秒）。</summary>
    private const double BrandStrokeStart = 240;

    /// <summary>每个字母之间错开多少（毫秒）。</summary>
    private const double BrandStrokeStep = 300;

    /// <summary>每个字母画多久（毫秒）。</summary>
    private const double BrandStrokeSpan = 760;

    /// <summary>
    /// 最后一个字母**收笔**的时刻（毫秒，相对动画开始）—— 后面那两段（上墨、搬家）都排在它之后。
    /// ★ 用的是上面那三个常量，所以改速度只改那三处数字，这里自动跟着变。
    /// </summary>
    private static double BrandLastStrokeEnd()
        => BrandStrokeStart
           + Math.Max(0, LoginBrandGlyphs.Paths.Length - 1) * BrandStrokeStep
           + BrandStrokeSpan;

    /// <summary>
    /// 从"屏幕中间"搬到"上方离顶 26"要移动多少（**负数 = 往上**）。
    /// ★ 居中时画布的顶边 =（视口高 − 画布高）/ 2；目标顶边 = 26 —— 两者之差就是要移动的距离。
    /// ★ 量不到（还没排版、或窗口小得放不下）就返回 0：不搬也不出错，只是停在中间。
    /// </summary>
    private double BrandMoveOffset()
    {
        try
        {
            var viewport = RootGrid.ActualHeight;
            var canvas = BrandCanvas.ActualHeight;

            if (viewport > canvas + 52) return 12 - (viewport - canvas) / 2;
        }
        catch
        {
            // 量不到就不搬
        }

        return 0;
    }

    /// <summary>
    /// 把各个字母的矢量路径搭进 <see cref="BrandCanvas"/>（只做一次）。
    /// ★ 路径字符串是**生成**出来的（见 LoginBrandGlyphs）：这里只负责把它变成 Geometry。
    /// ★★ 描边 + **填充**都要（数据是 Segoe Script 的**字形轮廓**）：
    ///   · 描边 = 先把轮廓一笔一笔描出来（"写字"的过程）；
    ///   · 填充 = 描完由 PlayBrandIntro 淡入（"上墨"，把空的字母变成实心）。
    ///   ★ 反过来必须记住：如果哪天再换回**单线笔迹**数据，填充就要去掉 ——
    ///     一条划过去的折线被当闭合区域填，画出来是一坨黑块（2026-10 出过这个洋相）。
    /// ★ 笔头与拐角都用圆头（Round），看着像笔尖而不是被切断的线段。
    /// ★ 颜色跟随主题（见 ApplyBrandTheme）：浅色黑、深色白，不再是写死的黑。
    /// </summary>
    private void BuildBrandPaths()
    {
        try
        {
            BrandCanvas.Width = LoginBrandGlyphs.Width;
            BrandCanvas.Height = LoginBrandGlyphs.Height;

            ApplyBrandTheme();

            for (var i = 0; i < LoginBrandGlyphs.Paths.Length; i++)
            {
                var data = ParseGeometry(LoginBrandGlyphs.Paths[i]);
                if (data is null) continue;      // 某一个字母读不出来也不影响其它字母

                BrandCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
                {
                    Data = data,
                    Stroke = _brandStroke,
                    StrokeThickness = LoginBrandGlyphs.Thickness,
                    StrokeLineJoin = Microsoft.UI.Xaml.Media.PenLineJoin.Round,
                    StrokeStartLineCap = Microsoft.UI.Xaml.Media.PenLineCap.Round,
                    StrokeEndLineCap = Microsoft.UI.Xaml.Media.PenLineCap.Round,

                    // 共享的填充画刷：初始透明，描完之后由"上墨"那一步淡入
                    Fill = _brandFill,
                });
            }
        }
        catch
        {
            // 搭不出来就当作没有这行动画：登录本身不受影响
        }
    }

    /// <summary>
    /// 路径小语言字符串 → Geometry。
    /// ★ 先走 XamlBindingHelper.ConvertValue（WinUI 认这种字符串）；
    ///   万一它不认，再退回 XamlReader.Load（读一小段 &lt;Path Data="…"/&gt; 出来取它的 Data）。
    ///   两条路都不通就返回 null（调用方会跳过这个字母）。
    /// </summary>
    private static Microsoft.UI.Xaml.Media.Geometry? ParseGeometry(string data)
    {
        try
        {
            if (Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(
                    typeof(Microsoft.UI.Xaml.Media.Geometry), data) is Microsoft.UI.Xaml.Media.Geometry converted)
            {
                return converted;
            }
        }
        catch
        {
            // 换第二条路
        }

        try
        {
            var xaml = "<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Data=\""
                       + data + "\" />";

            if (Microsoft.UI.Xaml.Markup.XamlReader.Load(xaml) is Microsoft.UI.Xaml.Shapes.Path path)
            {
                return path.Data;
            }
        }
        catch
        {
            // 这个字母只能放弃
        }

        return null;
    }

    // ============================================================
    //  首屏菜单（2026-10 按用户要求）
    // ------------------------------------------------------------
    //  「请选择你的操作」+ 三项（注册新账号 / 忘记口令 / 扫码登录）。
    //  ★ 三项的显隐是**打字机的收尾动作**（见 TypeIn 的 then 参数）——
    //    于是节奏是"字一个一个出来 → 停一下 → 三项出现"，
    //    与原来登录那屏"话说完 → 黑线出现"是同一个道理。
    // ============================================================

    /// <summary>
    /// 首屏那句标题的文案（**只此一处**）。
    /// ★★ 2026-10 起了词条（<c>login.menuTitle</c>）—— 这里原来是**写死的中文**，
    ///    于是换语言之后标题始终是中文，是"换了语言不改变"里最显眼的一处。
    ///    现在它跟着词条走，中/英/日/韩都齐了。
    /// ★ 仍然只此一处：它同时喂给两个控件 —— 打字机那个（MenuTitle）
    ///   与**占位**那个（MenuTitleGhost，见 ResetMenu 与 XAML 说明），抄两遍迟早对不上。
    /// </summary>
    private static string MenuTitleText => Loc.T("login.menuTitle");

    /// <summary>
    /// 首屏恢复成"刚打开"的样子：标题重新打一遍，三项先收起来、打完再露。
    /// ★ 每次回到首屏都会重播（点了「返回登录」回来时也重播）——
    ///   这是这个界面的"招牌动作"，用户看的就是它。
    /// ★★ 位置固定（2026-10 按用户要求"位置不变"）：先把占位那个控件（MenuTitleGhost）
    ///   的文案补上 —— 它不显示，但**从第一帧就把这句话的宽度占住了**，
    ///   于是打字过程中整块宽度不变、标题左边缘一动不动（见 LoginView.xaml 那段说明）。
    /// </summary>
    private void ResetMenu()
    {
        // 先把三项收回去（同时停掉上一次没播完的那段，免得它把透明度又改回来）
        StopMenuIntro();

        try { MenuTitleGhost.Text = MenuTitleText; } catch { }

        // ★★ 标题打完 → 三项**从上到下依次**淡入（见 PlayMenuIntro）。
        //    ★ retract: false —— 2026-10 按用户要求"移除退回动画"：
        //      最后一个字落定就停在那儿（原来是再一个个缩回去、然后整句重打一遍）。
        //      于是节奏变成"字一个字出来 → 定住 → 三项依次出现"，一次都不回缩。
        TypeIn(MenuTitle, MenuTitleText, MenuTitleText, PlayMenuIntro, retract: false);
    }

    /// <summary>首屏三项"依次淡入"的那段动画（见 <see cref="PlayMenuIntro"/>）。</summary>
    private Microsoft.UI.Xaml.Media.Animation.Storyboard? _menuIntro;

    /// <summary>
    /// 三项**从上到下依次**淡入（2026-10 按用户要求"有加载顺序 + 加载完毕后不卡顿"）。
    ///
    /// ★ 为什么用 Storyboard，而不是来个定时器逐帧改 Opacity：
    ///   透明度动画由**合成线程**直接跑，不占界面线程每一帧；播完自己就结束了，
    ///   界面上不留任何还在跑的定时器 / 回调 —— 所以"加载完毕之后"的手感
    ///   与压根没做过动画时完全一样（这正是用户要的"不卡顿"）。
    ///
    /// ★ 为什么把三条塞进**一段** Storyboard（各带延迟），而不是起三个定时器：
    ///   只有一个 Begin、节奏写在一个地方（下面那个 140ms），好调也好停 ——
    ///   回屏重播时一句 StopMenuIntro 就能把上一次收拾干净。
    ///
    /// ★ 每项 180ms + 缓出：能看出"依次"，又不至于让人等的就是这个量。
    /// </summary>
    private void PlayMenuIntro()
    {
        StopMenuIntro();       // 保险：万一上次还没播完

        try
        {
            var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();

            // ★★ 顺序就是数组顺序（= 界面上的上下顺序）：
            //    「登录」在标题正下方（2026-10 按用户要求），所以它排第一、延迟 0 ——
            //    也就是**与标题一起出现**（标题打完那一刻它先淡入），其余三项各晚 140ms。
            // ★★ 淡入的是**整行**（MenuXxxRow），不是按钮本身（2026-10 改）：
            //    箭头现在住在按钮外面（见 LoginView.xaml），初始 Opacity="0" 也挂在行上 ——
            //    只动按钮的话，行还停在全透明，四项就永远不出现了。
            //    ★ 顺带的好处：箭头与文字一起淡入，不会出现"箭头先亮着、文字才出来"。
            var items = new UIElement[]
            {
                MenuLoginRow, MenuRegisterRow, MenuForgotRow, MenuQrRow,
            };

            for (var i = 0; i < items.Length; i++)
            {
                // ★★ 每一项补一个位移变换（2026-10 按用户要求"左侧文字加原生动画"）：
                //    淡入的同时**轻轻往上滑一点**（14px → 0）—— 这就是 WinUI 里
                //    "元素进场"的标准观感（同 EntranceThemeTransition 那一套的样子），
                //    仍然是由合成线程跑的一段 Storyboard，不占界面线程。
                //    ★ 变换的**基底值留成 0**、滑动的起点写在动画的 From 上：
                //      这样动画被 Stop 掉（回屏重播、退出软件）之后元素回到原位，
                //      不会留在偏移的位置上。
                if (items[i].RenderTransform is not Microsoft.UI.Xaml.Media.TranslateTransform shift)
                {
                    shift = new Microsoft.UI.Xaml.Media.TranslateTransform();
                    items[i].RenderTransform = shift;
                }

                var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = new Duration(TimeSpan.FromMilliseconds(300)),
                    EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
                    {
                        EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
                    },

                    // ★"从上到下依次"的节奏就在这一行：第 i 项晚 i×220ms 起跑
                    //   ★ 2026-10 按用户要求**整体放慢**（原来这个数是 140）——
                    //     四项排完的总时长从约 0.6 秒变成约 1 秒，看着更从容。
                    BeginTime = TimeSpan.FromMilliseconds(i * 220),
                };

                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, items[i]);
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
                storyboard.Children.Add(fade);

                // 位移那条：**同一个起跑时间**、稍长一点点（360 vs 300）——
                // 停下时正好落位，看着像是"滑到位才亮起来"。
                var slide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
                {
                    From = 14,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(360)),
                    EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
                    {
                        EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
                    },
                    BeginTime = TimeSpan.FromMilliseconds(i * 220),
                };

                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(slide, shift);
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(slide, "Y");
                storyboard.Children.Add(slide);
            }

            _menuIntro = storyboard;
            storyboard.Begin();
        }
        catch
        {
            // 动画起不来（极端情况）→ 直接把四项摆出来：绝不能因为动画让人看不到入口
            try
            {
                // ★ 露的是**行**（箭头住在行里，见 PlayMenuIntro 的说明）
                MenuLoginRow.Opacity = 1;
                MenuRegisterRow.Opacity = 1;
                MenuForgotRow.Opacity = 1;
                MenuQrRow.Opacity = 1;
            }
            catch
            {
                // 控件都拿不到就没什么可做的了
            }
        }
    }

    /// <summary>
    /// 停掉"依次淡入"，并把三项恢复到"还没出现"（重播时用；用户按了别处提前离开也一样安全）。
    /// ★ 必须先 Stop 再改 Opacity：动画还在跑时，它会把直接设的值盖掉。
    /// </summary>
    private void StopMenuIntro()
    {
        try { _menuIntro?.Stop(); } catch { }
        _menuIntro = null;

        try
        {
            // ★ 四项都要收（含标题下方那个「登录」）——
            //   漏一个就会出现"上次留下的某一项还亮着"这种脏状态。
            // ★ 收的是**行**（箭头住在行里，见 PlayMenuIntro 的说明）。
            MenuLoginRow.Opacity = 0;
            MenuRegisterRow.Opacity = 0;
            MenuForgotRow.Opacity = 0;
            MenuQrRow.Opacity = 0;
        }
        catch
        {
            // 控件还没加载出来，下次再收
        }
    }

    // ============================================================
    //  表单入场动画（2026-10 按用户要求"点左侧按钮后右侧要有原生动画"）
    // ------------------------------------------------------------
    //  点左边那几项操作 → 右边那张表单**淡入 + 从右侧滑入**（48px → 0）。
    //  ★ 仍然是"一段 Storyboard"（合成线程跑、播完自动结束），不是逐帧定时器 ——
    //    与首屏那几项是同一套做法：播完界面上不留任何还在跑的东西（不卡顿）。
    //  ★ 为什么滑入方向是"从右往左"：表单贴右摆（见四个 *FormLayer），
    //    从它自己那一侧滑进来，观感上就是"从这边长出来"。
    //  ★ 变换的**基底值是 0**、滑动起点写在动画的 From 上 ——
    //    动画被 Stop 掉之后元素回到原位，不会留在偏移的位置。
    //  ★ 同时只会露一张表单，所以一段动画、一个字段就够（见 _formIntro）。
    // ============================================================

    /// <summary>上一次那段表单入场动画（同时只会露一张表单，一个就够）。</summary>
    private Microsoft.UI.Xaml.Media.Animation.Storyboard? _formIntro;

    /// <summary>
    /// 让某张表单"淡入 + 从右侧滑入"（说明见上面那一段）。
    /// ★ 传进来的就是那一层的 Grid：它本身是透明的（没有底色），
    ///   所以淡入、滑动的都只是里面的文字与黑线。
    /// </summary>
    private void PlayFormIntro(UIElement? layer)
    {
        if (layer is null) return;

        try { _formIntro?.Stop(); } catch { }
        _formIntro = null;

        try
        {
            if (layer.RenderTransform is not Microsoft.UI.Xaml.Media.TranslateTransform shift)
            {
                shift = new Microsoft.UI.Xaml.Media.TranslateTransform();
                layer.RenderTransform = shift;
            }

            var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();

            var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
                {
                    EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
                },
            };

            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, layer);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(fade);

            // ★ 滑入的起点 48px 就是"从右侧进来多远"：想更利落就调小（比如 24），
            //   想更明显就调大 —— 一个数的事。
            var slide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = 48,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(260)),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
                {
                    EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
                },
            };

            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(slide, shift);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(slide, "X");
            storyboard.Children.Add(slide);

            _formIntro = storyboard;
            storyboard.Begin();
        }
        catch
        {
            // 动画起不来 → 直接可见：绝不能因为动画让人看不到表单
            try { layer.Opacity = 1; } catch { }
        }
    }

    // ============================================================
    //  聊天式登录（2026-10 按用户要求）
    // ------------------------------------------------------------
    //  界面就是一个对话窗：系统的话靠左，用户的话靠右，底部一条输入框 + 发送。
    //  一步一步问：账号 → 口令 → 登录。
    //  ★★ 关键设计：**真正的登录逻辑一字没动** —— 口令那一步点发送时，
    //     仍然是把手上的 LoginIdentifier / LoginPassword 交给原来那个 Login_Click。
    //     于是校验、记住账号、SignedIn、错误提示全都与改造前完全一致。
    // ============================================================

    /// <summary>对话进行到哪一步：false = 正在问账号，true = 已经在问口令。</summary>
    private bool _chatAskingPassword;

    /// <summary>把登录这一屏恢复成"刚打开"的样子（重新走一遍这段对话）。</summary>
    private void ResetChat()
    {
        ChatBubbles.Children.Clear();

        // 黑线先收起来：等打字机那句话说完，再由 OnTypingTick 露出来（见那里的说明）
        try { ComposerRow.Opacity = 0; } catch { }

        // 上次登录成功用过的账号还在输入框里 → 当成"用户已经答过这一句"，直接问口令
        _chatAskingPassword = LoginIdentifier.Text.Trim().Length > 0;

        LoginIdentifier.Visibility = _chatAskingPassword ? Visibility.Collapsed : Visibility.Visible;
        LoginPassword.Visibility = _chatAskingPassword ? Visibility.Visible : Visibility.Collapsed;

        // ★★ 第一句：打字机打出"欢迎你使用HSQuant" → **退回一次** → 换成"请输入你的邮箱"
        //    （纯原生实现，见 TypeIn / OnTypingTick：一个 DispatcherQueueTimer 改字符串，
        //      不用 Storyboard、不用逐帧动画 API。）
        //    ★ 这两个串是文案，暂未进词条表（先按用户原话写死，流程定稿后再补中/英/日/韩）。
        //    ★★ 2026-10 之后界面上没有这一屏了（口令登录已按用户要求移除，见 Show 的说明），
        //       但"打完之后把黑线露出来"这个动作照样传进去（RevealComposer）——
        //       将来要把这一屏接回来，这里一行都不用改。
        TypeIn(AppendBubble(false, ""), "欢迎你使用HSQuant", "请输入你的邮箱", RevealComposer);

        try
        {
            if (_chatAskingPassword)
            {
                AppendBubble(true, LoginIdentifier.Text.Trim());
                AppendBubble(false, Loc.T("login.password"));
                LoginPassword.Focus(FocusState.Programmatic);
            }
            else
            {
                LoginIdentifier.Focus(FocusState.Programmatic);
            }
        }
        catch
        {
            // 焦点设不上不影响登录
        }
    }

    /// <summary>
    /// 打字机说完之后，把输入那条**黑线**露出来并聚焦。
    /// ★ 由 <see cref="TypeIn"/> 的 then 参数调用（见 <see cref="ResetChat"/>）——
    ///   之所以单独列一个方法，是为了让打字机本身不必认识"黑线"这种界面细节。
    /// ★ 现在这条线所在的整屏都不露面了，但动作留着：接回那一屏时它就是现成的。
    /// </summary>
    private void RevealComposer()
    {
        try
        {
            ComposerRow.Opacity = 1;
            LoginIdentifier.Focus(FocusState.Programmatic);
        }
        catch
        {
            // 露不出来 / 聚焦不上都不影响输入
        }
    }

    /// <summary>
    /// 往对话里加一条气泡：<paramref name="mine"/>=true 靠右（用户说的话），
    /// false 靠左（系统说的话）。
    /// ★ 颜色走与表格 / 悬浮栏同一套主题画刷（<see cref="HubDataTable.ThemeBrush"/>），
    ///   深浅色自动跟随，不写死色值。
    /// </summary>
    private TextBlock? AppendBubble(bool mine, string text)
    {
        try
        {
            var bubble = new Border
            {
                MaxWidth = 320,
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(8),
                HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Background = mine
                    ? HubDataTable.ThemeBrush("AccentFillColorDefaultBrush", 0xFF)
                    : HubDataTable.ThemeBrush("CardBackgroundFillColorDefaultBrush", 0xFF),
                BorderBrush = HubDataTable.ThemeBrush("CardStrokeColorDefaultBrush", 0x60),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 14,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = mine
                        ? HubDataTable.ThemeBrush("TextOnAccentFillColorPrimaryBrush", 0xFF)
                        : HubDataTable.ThemeBrush("TextFillColorPrimaryBrush", 0xFF),
                },
            };

            ChatBubbles.Children.Add(bubble);

            // 滚到最新那条（气泡区超过 240 高就会滚动）
            try { ChatScroll.ChangeView(null, ChatScroll.ScrollableHeight, null, false); } catch { }

            // ★ 返回那条气泡里的文字控件：打字机动画（TypeIn）要一个字一个字改它
            return bubble.Child as TextBlock;
        }
        catch
        {
            // 少一条气泡无妨，绝不能因此挡住登录
            return null;
        }
    }

    // ============================================================
    //  打字机动画（2026-10 按用户要求，纯原生实现）
    // ------------------------------------------------------------
    //  一个字一个字打出来 → **整行退回一次** → 换成最终那句（例如"请输入你的邮箱"）。
    //  ★ 纯原生：一个 DispatcherQueueTimer + Substring，不用 Storyboard、
    //    也不用任何逐帧动画 API —— 只是定时改一个字符串，任何机器上都不会卡。
    //  ★ 动画失败/起不来时：直接把最终那句写上去 —— 绝不能因为动画挡住登录。
    // ============================================================

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _typingTimer;
    private TextBlock? _typingTarget;
    private string _typingText = "";
    private string _typingAfter = "";
    private int _typingIndex;
    private bool _typingBack;

    /// <summary>
    /// 打字机**收尾时**要做的那一下（由调用方给，见 <see cref="TypeIn"/> 的 then 参数）。
    /// ★ 为什么要有它：同一个打字机现在服务两处 ——
    ///   首屏菜单（打完后**列出三项操作**）与口令登录那一屏（打完后**把黑线露出来**）。
    ///   把"打完之后干什么"交给调用方，打字机本身就不必认识这两个界面。
    /// </summary>
    private Action? _typingThen;

    /// <summary>
    /// 这一次要不要"退回"（打完再把字一个个缩回去，然后换成最终那句）。
    /// ★ 默认 true = 保留原来那一屏（口令登录）的动作；
    ///   ★★ 首屏标题传 false（2026-10 按用户要求"移除退回动画，加载后就固定在那里"）——
    ///   打完最后一个字就停在原地，一个字都不回缩。
    /// </summary>
    private bool _typingRetract = true;

    /// <summary>在 <paramref name="target"/> 上播放打字机：先打出 <paramref name="typed"/>，退回一次，再换成 <paramref name="after"/>，最后执行 <paramref name="then"/>。</summary>
    private void TypeIn(TextBlock? target, string typed, string after, Action? then = null,
                        bool retract = true)
    {
        if (target is null) return;

        try
        {
            _typingTarget = target;
            _typingText = typed ?? "";
            _typingAfter = after ?? "";
            _typingThen = then;
            _typingRetract = retract;
            _typingIndex = 0;
            _typingBack = false;

            target.Text = "";

            if (_typingTimer is null)
            {
                _typingTimer = DispatcherQueue.CreateTimer();
                _typingTimer.Interval = TimeSpan.FromMilliseconds(70);
                _typingTimer.IsRepeating = true;
                _typingTimer.Tick += (_, _) => OnTypingTick();
            }

            _typingTimer.Interval = TimeSpan.FromMilliseconds(70);
            _typingTimer.Stop();
            _typingTimer.Start();
        }
        catch
        {
            try { target.Text = after ?? ""; } catch { }
        }
    }

    /// <summary>打字机每一拍：先一字一字打出来，打完转"退回"，退完换成最终那句并停表。</summary>
    private void OnTypingTick()
    {
        var target = _typingTarget;

        if (target is null)
        {
            try { _typingTimer?.Stop(); } catch { }
            return;
        }

        try
        {
            if (!_typingBack)
            {
                _typingIndex = Math.Min(_typingText.Length, _typingIndex + 1);
                target.Text = _typingText.Substring(0, _typingIndex);

                if (_typingIndex >= _typingText.Length)
                {
                    // ★★ 打完最后一个字了，分两种情况（2026-10）：
                    //    · **不退回**的（首屏标题）→ 直接收尾：这句话就**固定在这儿**，
                    //      一个字都不回缩（用户要求"移除退回动画，加载后就固定在那里"）；
                    //    · 要退回的（口令登录那一屏）→ 换成"退回"（比打字稍快，
                    //      看着像把话收回去，再换成最终那句）。
                    if (!_typingRetract)
                    {
                        FinishTyping(target);
                        return;
                    }

                    _typingBack = true;
                    if (_typingTimer is not null) _typingTimer.Interval = TimeSpan.FromMilliseconds(30);
                }

                return;
            }

            _typingIndex = Math.Max(0, _typingIndex - 1);
            target.Text = _typingText.Substring(0, _typingIndex);

            if (_typingIndex == 0) FinishTyping(target);
        }
        catch
        {
            try { _typingTimer?.Stop(); } catch { }
            try { target.Text = _typingAfter; } catch { }
        }
    }

    /// <summary>
    /// 打字机收尾（两种走法都汇到这儿：打完直接停、或退回退到底）：
    /// 停表 → 写上最终那句 → 执行"打完之后要做的那一下"（<see cref="TypeIn"/> 的 then 参数）。
    /// ★ 合在一处是为了两条路的收尾**完全一致**：不会出现"退回那一屏触发了 then、
    ///   不退回这一屏忘了触发"这种只在某一条路上才有的毛病。
    /// </summary>
    private void FinishTyping(TextBlock target)
    {
        try { _typingTimer?.Stop(); } catch { }
        if (_typingTimer is not null) _typingTimer.Interval = TimeSpan.FromMilliseconds(70);

        target.Text = _typingAfter;      // ★ 最终那句（提问 / 标题）

        // ★★ 打完之后那一下**交给调用方**（见 TypeIn 的 then 参数）：
        //    · 首屏菜单 → 在这里把三项操作露出来（ResetMenu）；
        //    · 口令登录那屏 → 在这里把下面那条黑线露出来（RevealComposer）。
        //    打字机因此不必认识这两个界面。
        try { _typingThen?.Invoke(); } catch { }
    }

    /// <summary>
    /// 底部「发送」（回车也走它）：把输入变成右侧气泡，然后问下一句、或真正去登录。
    /// ★ 最后那一下**转调原来的 Login_Click** —— 登录逻辑一行没改。
    /// </summary>
    private void LoginSend_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        if (!_chatAskingPassword)
        {
            var account = (LoginIdentifier.Text ?? "").Trim();

            if (account.Length == 0)
            {
                AppendBubble(false, Loc.T("login.identifierHint"));
                return;
            }

            AppendBubble(true, account);

            _chatAskingPassword = true;
            LoginIdentifier.Visibility = Visibility.Collapsed;
            LoginPassword.Visibility = Visibility.Visible;

            AppendBubble(false, Loc.T("login.password"));

            try { LoginPassword.Focus(FocusState.Programmatic); } catch { }
            return;
        }

        // 口令那一步：气泡里只留一串圆点（口令本身不上屏）
        var secret = LoginPassword.Password ?? "";

        if (secret.Length == 0)
        {
            AppendBubble(false, Loc.T("login.passwordHint"));
            return;
        }

        AppendBubble(true, new string('•', Math.Min(12, secret.Length)));

        // ★ 交给原来那套（校验 + 调接口 + 记住账号 + SignedIn + 出错提示）
        Login_Click(this, new RoutedEventArgs());
    }

    private void Notice_(InfoBarSeverity severity, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Notice.Severity = severity;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    private void ClearNotice() => Notice.IsOpen = false;

    /// <summary>给外层用：窗口刚打开时先显示一句提示（例如"登录状态已过期"）。</summary>
    public void ShowNotice(InfoBarSeverity severity, string message) => Notice_(severity, message);

    /// <summary>
    /// 忙碌态开关（按钮禁用 + 提示文字；按钮自带加载圈时，圈也跟着转 / 停）。
    ///
    /// ★ <paramref name="ring"/> 传了就用**原生加载动画**：那一圈 ProgressRing 就在按钮里
    ///   （见 LoginView.xaml 的 LoginFormLoading）—— 转圈全由系统控件负责。
    ///   这时**不动按钮的 Content**：圈与文案都是按钮自己在 XAML 里带来的，
    ///   我们只负责让它转起来、停下来（2026-10 按用户要求"给登录按钮加原生加载动画"）。
    /// ★ 没传 ring 的老路子照旧：把按钮文案临时换成"正在登录…"，
    ///   原内容存在 Tag 里，恢复时原样放回去。
    /// </summary>
    private void SetBusy(bool busy, Button? button = null, string? busyText = null, ProgressRing? ring = null)
    {
        _busy = busy; busyText ??= Loc.T("login.busy");   // 没传文案时用"处理中…"（按当前语言）

        // ★ 加载提示：请求跑着的时候写着"正在登录…"，跑完就清空。
        //   ★ 2026-10 按用户要求移除了登录页正中间那张动图（小猫），
        //     这句话挪到一段纯文字上（见 LoginView.xaml 的 BusyText）——
        //     提示本身不能跟着图一起丢。
        BusyText.Text = busy ? busyText : "";

        // ★ 加载圈：转 = 露出来；停 = 收起来（收起来不占位置，按钮与平时一模一样）
        if (ring is not null)
        {
            try
            {
                ring.IsActive = busy;
                ring.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            }
            catch
            {
                // 圈转不动也不能影响这次请求本身
            }
        }

        if (button is null) return;

        if (busy)
        {
            button.IsEnabled = false;

            // ★ 按钮自带加载圈 → 不动它的 Content（见上面那段说明）
            if (ring is not null) return;

            button.Tag ??= button.Content;
            button.Content = busyText;
        }
        else
        {
            button.IsEnabled = true;

            if (ring is not null) return;

            // ★★ 2026-10 修的一个 bug：原来这里写的是 `if (button.Tag is string original)`，
            //    可这些按钮的 Content 是**一个 TextBlock**（见 LoginView.xaml）
            //    —— 类型对不上，于是"把文案放回去"这一步悄悄失败：
            //    按钮虽然重新能点了，上面却永远留着"正在登录…"。
            //    ★ 改成"存下什么就原样放回什么"（Tag 里是什么类型就还什么类型）。
            if (button.Tag is not null) button.Content = button.Tag;
        }
    }

    /// <summary>
    /// 把所有"提交按钮"的忙碌态清干净：恢复文案 / 收起加载圈 / 恢复可点。
    ///
    /// ★★ 为什么要专门兜这一下（2026-10 修的 bug）：
    ///    登录成功那条路是"发请求 → SignedIn → 整个登录层被收走"，
    ///    按钮就停在"正在登录… + 灰色"上；等用户退出登录回到这一屏，
    ///    它还是那个样子 —— 于是"登录按钮变灰、点不动、写着登录中…"。
    ///    ★ 每次回到首屏（ShowStartMenu：退出登录、会话失效、各面板的「返回登录」）
    ///      都先清一遍，任何一个按钮被卡住都会在这里被救回来。
    /// </summary>
    private void ResetBusy()
    {
        try { SetBusy(false, LoginFormButton, ring: LoginFormLoading); } catch { }
        try { SetBusy(false, RegisterButton); } catch { }
        try { SetBusy(false, VerifyButton); } catch { }
        try { SetBusy(false, ForgotSendButton); } catch { }
        try { SetBusy(false, ResetButton); } catch { }

        // 聊天那一屏的"发送"（它现在不露面，留着是为了将来接回来时也一起清）
        try { SetBusy(false, LoginButton); } catch { }
    }

    private static bool RequireNotEmpty(params (string Value, string Name)[] fields)
    {
        foreach (var (value, name) in fields)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }
        }
        return true;
    }

    // ============================================================
    //  面板切换
    // ============================================================
    /// <summary>
    /// 首屏那一项「登录」（就在标题正下方）：进**账号 + 口令**那一屏。
    /// ★ 2026-10 按用户要求重新加回的入口 —— 见 LoginView.xaml 的 MenuLoginButton。
    /// ★ 与下面的 ShowLogin_Click 是**一进一出**：这个进登录那一屏，
    ///   那个（各卡片底下的「返回登录」）回到首屏菜单。
    /// ★ Show(login: true) 会调 ResetChat：打字机重新问一遍账号 / 口令，
    ///   并在打完后把那条黑线露出来 —— 那一屏的代码一直原样留着，这里只是重新有了入口。
    /// </summary>
    private void MenuLogin_Click(object sender, RoutedEventArgs e)
    {
        ClearNotice();
        Show(login: true);
    }

    /// <summary>
    /// 回到**首屏**「请选择你的操作」（注册 / 找回口令 / 扫码 / 验证邮箱那几张卡片底下的
    /// 「返回登录」都是它）。
    /// ★ 2026-10 之前它回的是"打字机问答 + 黑线"那一屏（Show(login: true)）；
    ///   口令登录从首屏移除后，返回的目标就是首屏菜单（要进登录那一屏走 Show 的 login）。
    /// </summary>
    private void ShowLogin_Click(object sender, RoutedEventArgs e) => ShowStartMenu();

    /// <summary>
    /// 右侧那张表单上的「关闭」（2026-10 按用户要求：这条原来写的是「返回登录」）：
    /// **只收起当前这张表**，回到"只有左侧那列操作"的样子。
    ///
    /// ★ 与「返回登录」的区别就在这里：
    ///   · 返回登录 = 首屏**重新来一遍**（标题重打、四项重播淡入，见 ShowStartMenu）；左侧那列本来
    ///     一直在屏幕上没动过，重播只会让人以为整屏刷新了一遍 —— 所以这条改成了"关闭"。
    ///   · 关闭 = 走 Show(menu: true, replayMenu: false)：收起四张表单、露首屏、
    ///     熄掉"当前项"那枚箭头、把扫码的轮询停掉（Show 里 `if (!qr) StopQr()`），
    ///     而标题与四项**一个像素都不动**。
    /// </summary>
    private void CloseForm_Click(object sender, RoutedEventArgs e)
    {
        ClearNotice();
        Show(login: true, replayMenu: false);
    }

    /// <summary>
    /// 回到首屏菜单。
    /// ★ MainWindow 切到登录层时也调它（见 MainWindow.ShowLoginLayer）——
    ///   否则"退出登录"回来时会停在上一次那一张（比如扫码页）上。
    /// ★ 每次回来都**重播**一遍打字机（见 ResetMenu）：那是这个界面的招牌动作，
    ///   而且从别的面板回来时正好把状态清干净。
    /// </summary>
    public void ShowStartMenu()
    {
        ClearNotice();

        // ★★ 2026-10 修：回到首屏时顺手把"忙碌态"清干净 ——
        //    否则上一个动作（登录 / 注册 / 找回口令…）留在按钮上的
        //    "正在登录… + 灰色"会跟着一起回来，用户看到的就是"登录按钮点不动"
        //    （见 ResetBusy 里那段说明）。
        ResetBusy();

        Show(login: true);
    }

    private void ShowRegister_Click(object sender, RoutedEventArgs e)
    {
        ClearNotice();
        Show(register: true);
    }

    private void ShowForgot_Click(object sender, RoutedEventArgs e)
    {
        ClearNotice();
        ForgotStep1.Visibility = Visibility.Visible;
        ForgotStep2.Visibility = Visibility.Collapsed;
        ForgotIdentifier.Text = LoginIdentifier.Text.Trim();
        Show(forgot: true);
    }

    // ============================================================
    //  扫码登录（2026-10 新增）
    // ------------------------------------------------------------
    //  流程：网页上先登录 → 点网页顶部「扫码」→ 扫这个码 → 网页上点确认 → 本机登录。
    //  ★ 领码与问结果都发生在**登录之前**，所以走的是 AuthApi 那两个公开接口
    //    （QrCreateAsync / QrPollAsync）；成功后回来的就是一份登录响应体，
    //    接会话走的是与口令登录**同一个** TryApplyLoginBody —— 之后一切都不用区别对待。
    //  ★ 轮询 1.5 秒一次：够快（网页一点确认这边几乎立刻进去），
    //    又不至于把一体机的网络打满（服务端另有限流，见 qr_poll）。
    //  ★ 二维码由服务端算成 0/1 矩阵发下来（桌面端不引二维码库），这里只画格子。
    // ============================================================

    /// <summary>轮询用的定时器（同时只会跑一个）。</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _qrTimer;

    private string _qrId = "";
    private string _qrSecret = "";

    /// <summary>这张码什么时候作废（unix 秒，与服务端同一个钟）。</summary>
    private long _qrExpiresAt;

    private void ShowQr_Click(object sender, RoutedEventArgs e)
    {
        ClearNotice();
        Show(qr: true);
        _ = StartQrAsync();
    }

    // ============================================================
    //  开发者页面（左下角「开发人员 | 主要贡献者」）
    // ------------------------------------------------------------
    //  ★★ 2026-10-15 按用户要求定下：点一下 → 整个窗口变黑 + **一组一组出字幕**
    //     （每组 = 一个标题 + 它的内容，出现在屏幕正中，每组停 5 秒）
    //     + 同时放片尾曲 suger.mp3（右上角「关闭音乐」可随时静音）。
    //     ★ 中途试过的"开页先铺满放一段视频 me.MOV"已按用户要求去掉 —— 这一页没有视频。
    //  ★ 真正的活儿全在 Views/CreditsPanel 里（黑底、放视频、加载失败那行说明、
    //    关闭按钮、Esc）—— 这边只负责"把它露出来"：
    //    登录页这一层只提供入口与"退出登录层时顺手关掉"。
    // ============================================================

    /// <summary>左下角那个链接：露出开发者那一层（放视频）。</summary>
    private void Credits_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Credits.Show();
        }
        catch (Exception ex)
        {
            // 打不开就留在登录页（绝不影响登录本身）
            StartupLog.WriteException("片尾字幕打不开（不影响登录）", ex);
        }
    }

    /// <summary>换一张（过期了、或者扫错了票号时点）。</summary>
    private void QrRefresh_Click(object sender, RoutedEventArgs e) => _ = StartQrAsync();

    /// <summary>领一张新码并开始轮询。</summary>
    private async Task StartQrAsync()
    {
        StopQr();

        try
        {
            // ★★ 加载图标转起来（2026-10 按用户要求"给二维码加加载图标动画"）：
            //    用的是 WinUI **原生**的 ProgressRing（见 LoginView.xaml 的 QrLoading）——
            //    转圈这件事全由系统控件负责，我们只管"什么时候转、什么时候停"。
            //    ★ 白框先摆出来：转圈就画在它的正中间，待会儿二维码也画在这儿。
            try { QrBox.Visibility = Visibility.Visible; } catch { }
            QrLoading.IsActive = true;

            QrCanvas.Children.Clear();
            QrCodeText.Text = "";
            QrStatusText.Text = Loc.T("login.qrWaiting");

            var result = await _api.QrCreateAsync();

            if (!result.Ok || result.Body is null)
            {
                QrStatusText.Text = result.Message.Length > 0 ? result.Message : Loc.T("login.qrFailed");
                return;
            }

            var body = result.Body;

            _qrId = QrText(body, "qrId");
            _qrSecret = QrText(body, "secret");
            _qrExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                           + (long)Math.Max(30, QrNumber(body, "expiresIn", 180));

            // 编号：摄像头不方便时可以直接在网页上输这串（也是服务端没装 qrcode 时的退路）
            QrCodeText.Text = QrText(body, "code");

            DrawQr(body["matrix"] as System.Text.Json.Nodes.JsonArray);

            StartQrPolling();
        }
        catch
        {
            QrStatusText.Text = Loc.T("login.qrFailed");
        }
        finally
        {
            // ★★ 无论上面走的是哪条路（拿到票 / 服务端没算矩阵 / 网络不通 / 抛异常），
            //    到这里一定把那圈停下来 —— 一个转不停的加载图标比没有它更糟。
            //    （用 finally 就是想把这个"一定"写在一处，不必在每条 return 前抄一遍。）
            try { QrLoading.IsActive = false; } catch { }
        }
    }

    private void StartQrPolling()
    {
        try
        {
            _qrTimer ??= DispatcherQueue.CreateTimer();
            _qrTimer.Interval = TimeSpan.FromMilliseconds(1500);
            _qrTimer.IsRepeating = true;
            _qrTimer.Tick += async (_, _) => await PollQrAsync();
            _qrTimer.Start();
        }
        catch
        {
            QrStatusText.Text = Loc.T("login.qrFailed");
        }
    }

    private void StopQr()
    {
        try { _qrTimer?.Stop(); } catch { }

        // ★ 离开扫码这一屏（或重新领一张）时，加载图标也一起停（2026-10）：
        //   它那会儿是 Collapsed 的、看不见，但"转着的动画"仍在后台占资源 ——
        //   用户要的"不卡顿"就是把这种看不见的空转也一起收掉。
        try { QrLoading.IsActive = false; } catch { }

        _qrId = "";
        _qrSecret = "";
    }

    /// <summary>问一次结果。任何异常都不该打断登录页 —— 下一拍接着问。</summary>
    private async Task PollQrAsync()
    {
        try
        {
            if (_qrId.Length == 0 || _qrSecret.Length == 0) return;

            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > _qrExpiresAt)
            {
                StopQr();
                QrStatusText.Text = Loc.T("login.qrExpired");
                return;
            }

            var result = await _api.QrPollAsync(_qrId, _qrSecret);

            // 网络抖一下不该把码废掉（票还在，下一拍接着问）
            if (result.Offline)
            {
                QrStatusText.Text = Loc.T("login.qrOffline");
                return;
            }

            switch (QrText(result.Body, "status"))
            {
                case "waiting":
                    QrStatusText.Text = Loc.T("login.qrWaiting");
                    return;

                case "scanned":
                    QrStatusText.Text = Loc.T("login.qrScanned");
                    return;

                case "approved":
                    StopQr();

                    if (!_api.TryApplyLoginBody(result.Body))
                    {
                        QrStatusText.Text = result.Message.Length > 0 ? result.Message : Loc.T("login.qrFailed");
                        return;
                    }

                    // ★ 与口令登录完全同一条出路（MainWindow 订着这个事件）——
                    //   2026-10-15 起这条出路先过"激活这道门"（见 EnterWorkspaceOrActivate）：
                    //   扫码登进来的账号要是没激活，照样得先输密钥。
                    EnterWorkspaceOrActivate(result.Body);
                    return;

                case "expired":
                    StopQr();
                    QrStatusText.Text = Loc.T("login.qrExpired");
                    return;

                case "denied":
                    StopQr();
                    QrStatusText.Text = Loc.T("login.qrFailed");
                    return;

                default:
                    // 票据作废 / 已被用过 / 账号不可用：把服务端那句话显示出来，让人换一张
                    StopQr();
                    QrStatusText.Text = result.Message.Length > 0 ? result.Message : Loc.T("login.qrFailed");
                    return;
            }
        }
        catch
        {
            // 轮询里出点小错不影响登录页
        }
    }

    /// <summary>
    /// 把服务端下发的 0/1 矩阵画成二维码。
    /// ★ 同行连续的 1 合并成一个矩形：41×41 的码从 1600 多个元素降到两百来个 ——
    ///   一体机上第一次展开不会顿一下。
    /// ★ 白底由 XAML 那层 Border 提供（深色主题下没有白底摄像头认不出来）。
    /// </summary>
    private void DrawQr(System.Text.Json.Nodes.JsonArray? matrix)
    {
        QrCanvas.Children.Clear();
        if (matrix is null || matrix.Count == 0) return;

        var modules = matrix.Count;
        var cell = QrCanvas.Width / modules;
        var brush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0, 0, 0));

        for (var y = 0; y < modules; y++)
        {
            if (matrix[y] is not System.Text.Json.Nodes.JsonArray line) continue;

            var x = 0;
            while (x < line.Count)
            {
                if (!QrOne(line[x]))
                {
                    x++;
                    continue;
                }

                var start = x;
                while (x < line.Count && QrOne(line[x])) x++;

                var rect = new Microsoft.UI.Xaml.Shapes.Rectangle
                {
                    Width = (x - start) * cell,
                    Height = cell,
                    Fill = brush,
                };

                Canvas.SetLeft(rect, start * cell);
                Canvas.SetTop(rect, y * cell);
                QrCanvas.Children.Add(rect);
            }
        }
    }

    private static bool QrOne(System.Text.Json.Nodes.JsonNode? node)
    {
        try { return node is not null && node.GetValue<int>() == 1; }
        catch { return false; }
    }

    private static string QrText(System.Text.Json.Nodes.JsonObject? body, string key)
    {
        try { return body?[key]?.ToString() ?? ""; }
        catch { return ""; }
    }

    private static double QrNumber(System.Text.Json.Nodes.JsonObject? body, string key, double fallback)
    {
        try { return body?[key]?.GetValue<double>() ?? fallback; }
        catch { return fallback; }
    }

    // ============================================================
    //  注册
    // ============================================================
    private async void Register_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var username = RegUsername.Text.Trim();
        var email = RegEmail.Text.Trim();
        var password = RegPassword.Password;
        var again = RegPassword2.Password;

        if (!RequireNotEmpty((username, "账号"), (email, "邮箱"), (password, "口令")))
        {
            Notice_(InfoBarSeverity.Warning, Loc.T("login.needAllRegister"));
            return;
        }
        if (password != again)
        {
            Notice_(InfoBarSeverity.Warning, Loc.T("login.passwordMismatch"));
            return;
        }

        ClearNotice();
        SetBusy(true, RegisterButton, Loc.T("login.creating"));
        try
        {
            var result = await _api.RegisterAsync(username, email, password);

            if (result.Ok)
            {
                // 口令已经交给服务端，控件里不留任何东西
                RegPassword.Password = "";
                RegPassword2.Password = "";
                VerifyHint.Text = Loc.T("login.codeSent", JsonHelp.GetString(result.Body, "email") is { Length: > 0 } masked ? masked : email);
                //
                VerifyCode.Text = "";
                Show(verify: true);
                VerifyCode.Focus(FocusState.Programmatic);
                Notice_(InfoBarSeverity.Success, Loc.T("login.created"));
                return;
            }

            if (result.NeedVerify)
            {
                // 账号建了但验证邮件没发出去（多为服务器邮件通道没配好）
                VerifyHint.Text = Loc.T("login.codeSendFailed");
                Show(verify: true);
            }
            Notice_(result.Offline ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : Loc.T("login.registerFailed"));
        }
        finally
        {
            SetBusy(false, RegisterButton);
        }
    }

    // ============================================================
    //  验证邮箱（通过即登录）
    // ============================================================
    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var identifier = RegUsername.Text.Trim();
        if (identifier.Length == 0) identifier = LoginIdentifier.Text.Trim();

        var code = VerifyCode.Text.Trim().ToUpperInvariant();
        if (identifier.Length == 0 || code.Length == 0)
        {
            Notice_(InfoBarSeverity.Warning, Loc.T("login.enterCode"));
            return;
        }

        ClearNotice();
        SetBusy(true, VerifyButton, Loc.T("login.verifying"));
        try
        {
            var result = await _api.VerifyEmailAsync(identifier, code);
            if (result.Ok)
            {
                VerifyCode.Text = "";

                // ★ 与口令登录 / 扫码同一条出路：先过"激活这道门"（2026-10-15 改）
                EnterWorkspaceOrActivate(result.Body);
                return;
            }
            Notice_(result.Offline ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : Loc.T("login.verifyFailed"));
        }
        finally
        {
            SetBusy(false, VerifyButton);
        }
    }

    private async void ResendCode_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var identifier = RegUsername.Text.Trim();
        if (identifier.Length == 0) identifier = LoginIdentifier.Text.Trim();
        if (identifier.Length == 0)
        {
            Notice_(InfoBarSeverity.Warning, Loc.T("login.enterIdentifier"));
            return;
        }

        SetBusy(true, null);
        try
        {
            var result = await _api.ResendCodeAsync(identifier, "verify");
            Notice_(result.Ok ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                    result.Ok
                        ? Loc.T("login.codeResent")
                        : (result.Message.Length > 0 ? result.Message : Loc.T("login.sendFailed")));
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    // ============================================================
    //  登录
    // ============================================================
    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var identifier = LoginIdentifier.Text.Trim();
        var password = LoginPassword.Password;

        if (!RequireNotEmpty((identifier, "账号"), (password, "口令")))
        {
            Notice_(InfoBarSeverity.Warning, Loc.T("login.enterAccountPassword"));
            return;
        }

        ClearNotice();

        // ★★ 忙碌时置灰的是**当前那一屏**的提交按钮（2026-10 加了右侧表单）：
        //    右侧表单露着 → 置灰它那个「登录」（LoginFormButton，文案换成"正在登录…"）；
        //    万一将来把聊天那一屏接回来 → 它露出时就置灰它那个"发送"（LoginButton）。
        //    ★ 用可见性判断而不是写死一个：两条路共用这一个 Login_Click，
        //      哪天换回来也不必再来改这里。
        // ★★ 2026-10 修的 bug：下面那个 finally 原来清的是**写死的 LoginButton**
        //    （聊天那一屏的"发送"），可置忙的却是右侧表单这个「登录」——
        //    于是它被禁用了就**没人恢复**，一直停在"正在登录… + 灰色"上。
        //    ★ 现在"置忙谁、恢复谁"用的是同一对变量；右侧表单那个按钮还自带
        //      原生加载圈（LoginFormLoading），一并交给 SetBusy 开关。
        var onForm = LoginFormLayer.Visibility == Visibility.Visible;
        var submit = onForm ? LoginFormButton : LoginButton;
        var submitRing = onForm ? LoginFormLoading : null;

        SetBusy(true, submit, Loc.T("login.signingIn"), submitRing);
        try
        {
            var result = await _api.LoginAsync(identifier, password);
            LoginPassword.Password = "";

            if (result.Ok)
            {
                // ★ 记住这次用的账号 / 邮箱，下次打开登录页预填（只存本机，不涉及口令）
                try
                {
                    var settings = AppState.Current.Settings;

                    if (settings.RememberedLogin != identifier)
                    {
                        settings.RememberedLogin = identifier;
                        settings.Save();
                    }
                }
                catch
                {
                    // 记不住也不该拦住登录
                }

                // ★★ 口令登录成功 → 交给"激活这道门"（2026-10-15 改）：
                //    服务器说这个账号已激活（或服务器还没部署激活模块）→ 直接进软件；
                //    没激活 → 停在这一层让他输密钥（见 EnterWorkspaceOrActivate）。
                //    ★ 把登录响应体一起递过去：它里面那个 activation 字段就是判据
                //      （没有那一项 = 服务器还没部署激活模块 = 不能拦人）。
                EnterWorkspaceOrActivate(result.Body);
                return;
            }

            if (result.NeedVerify)
            {
                // 口令是对的，只差邮箱验证：直接把人送到验证面板
                RegUsername.Text = identifier;
                VerifyHint.Text = Loc.T("login.needVerify",
                                  JsonHelp.GetString(result.Body, "email") is { Length: > 0 } masked ? masked : identifier);
                //
                VerifyCode.Text = "";
                Show(verify: true);
                VerifyCode.Focus(FocusState.Programmatic);
                return;
            }

            Notice_(result.Offline ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : Loc.T("login.signInFailed"));
        }
        finally
        {
            // ★ 与上面 SetBusy(true, …) 是**同一对**变量（见那段说明）：
            //   谁被置忙，就由谁被恢复 —— 包括那个加载圈。
            SetBusy(false, submit, ring: submitRing);
        }
    }

    // ============================================================
    //  激活这一步（2026-10-15 新增）
    // ------------------------------------------------------------
    //  ★★ 为什么放在登录这一步（用户要求）：
    //     ① 密钥与**账号**绑定 —— 激活记录记在服务器上 storage/Activition/<账号>.txt；
    //     ② 所以激活必须"先登录、再输密钥"：没有账号，就没有地方记这次激活；
    //     ③ 而**进软件之前**就得过这一关：没激活的账号停在登录层，
    //        不再走原来那条"先进去、三块功能锁着"的路；
    //     ④ 激活过的账号以后再登录**不用再激活** —— 登录响应里服务器已经把
    //        activation 带回来了（见 AuthApi.ApplySessionBody），这里照着它决定放不放行。
    //  ★ 一切以服务器的答复为准（Services.Activation 里那个内存标记）：
    //    客户端自己说了不算，改本机配置也绕不过去。
    // ============================================================

    /// <summary>
    /// 登录成功之后的**那道门**：已激活 → 直接进软件；没激活 → 停在激活屏输密钥。
    ///
    /// ★ 口令登录 / 扫码登录 / 验证邮箱 三条路都走它
    ///   （它们原来各自直接触发 <see cref="SignedIn"/>）。
    /// ★ "已激活"从哪来：这一次登录响应里的 activation 字段 —— 已经由
    ///   AuthApi.ApplySessionBody 交给 <see cref="Activation.ApplyServerState"/>。
    ///   · 服务器说已激活 → IsOn = true → 放行；
    ///   · 服务器还没部署激活模块（unknown）→ 也当作已激活（宁可少锁一层，
    ///     也不能因为一次部署遗漏把所有用户关在门外，见 Services/Activation 的说明）。
    /// </summary>
    private void EnterWorkspaceOrActivate(JsonObject? body = null)
    {
        // ★★ 服务器**没给** activation 这一项时不能拦人（2026-10-15）：
        //    那说明它那边还没部署激活模块（老版本的 api.py），或者这次响应格式不对 ——
        //    这两种情况下拦下来 = 把所有用户关在门外，而部署遗漏是"我们自己"的问题，
        //    不该让用户承担。
        //    （与服务器 _activation_json 的 unknown 兜底、客户端 ApplyServerState 的
        //      "state 为 null 就什么都不动"是同一条规矩：宁可少锁一层。）
        // 2026-12：登录后直接进软件。未开通月付的账号也能用基础功能，
        // 付费能力在软件里按订阅状态锁定，不再停在「输入密钥」。
        SignedIn?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 给主窗口用的入口：把登录层停在"输入密钥"那一屏（2026-10-15 新增）。
    ///
    /// ★ 什么时候会走到这里：服务器**明确**说"这个账号没激活"
    ///   （见 MainWindow.GuardActivation）—— 人可能是"恢复上次登录"直接进软件的、
    ///   也可能是在用着的时候服务器把记录删了。
    /// ★ 已经激活 / 根本没登录时不做事：
    ///   前者没什么可输的；后者该停在首屏（"请选择你的操作"），
    ///   而不是对着一个还没登录的界面要求密钥。
    /// </summary>
    public void ShowActivateStep()
    {
        // ★★ 2026-12-03：按用户要求，HSQuant 动画只在进程内第一次打开软件时加载；
        //    进入激活屏 / 退出再回登录层都不再重播。这里与 ShowActivateStepNow 同路。
        ShowActivateStepNow();
    }

    /// <summary>
    /// 露出"输入密钥"这一屏，并把其它层全部收起来。
    ///
    /// ★ 为什么不留着左边那列操作：这一刻用户**已经登录成功了**，
    ///   屏幕上只该有"输入密钥"这一件事（见 LoginView.xaml 的 ActivateFormLayer）。
    /// ★ 为什么这里直接改那几层的 Visibility、而不复用 Show(...)：
    ///   激活屏**不是**"请选择你的操作"里的一项（见 Show 里那行 ActivateFormLayer 的说明），
    ///   走 Show 反而要给它加参数、还要照顾"菜单是否露面"那一套互斥规则。
    /// </summary>
    private void ShowActivateForm()
    {
        try
        {
            ClearNotice();
            _busy = false;

            MenuLayer.Visibility = Visibility.Collapsed;
            LoginPanel.Visibility = Visibility.Collapsed;
            RegisterPanel.Visibility = Visibility.Collapsed;
            ForgotPanel.Visibility = Visibility.Collapsed;
            QrPanel.Visibility = Visibility.Collapsed;
            VerifyPanel.Visibility = Visibility.Collapsed;
            VerifyFormLayer.Visibility = Visibility.Collapsed;
            LoginFormLayer.Visibility = Visibility.Collapsed;
            RegisterFormLayer.Visibility = Visibility.Collapsed;
            ForgotFormLayer.Visibility = Visibility.Collapsed;
            QrFormLayer.Visibility = Visibility.Collapsed;

            // 说明里带上**当前这个账号**：让他确认"我是在给谁激活"
            // （教室里一台机器换个人用，登错账号是常有的事）。
            ActivateAccountText.Text = CurrentAccountText();

            ActivateKey.Text = "";
            ActivateFormLayer.Visibility = Visibility.Visible;
            PlaceFieldText();

            // 光标直接落在密钥框上：下一步就是粘贴密钥。
            ActivateKey.Focus(FocusState.Programmatic);
        }
        catch
        {
            // 摆不出来也不能把人卡住：兜底直接放行（授权这件事宁可宽一点）
            try { SignedIn?.Invoke(this, EventArgs.Empty); } catch { }
        }
    }

    /// <summary>
    /// 激活屏那句说明（"账号 xxx 已登录……"）。
    /// ★ 取不到账号名就显示一个连字符 —— 一行说明缺个名字，不该拦住谁。
    /// </summary>
    private string CurrentAccountText()
    {
        var who = "";

        try { who = _api.Session?.Username ?? ""; } catch { }
        if (who.Length == 0) who = LoginIdentifier.Text.Trim();
        if (who.Length == 0) who = "-";

        try { return string.Format(Loc.T("activate.step.hint"), who); }
        catch { return ""; }
    }

    /// <summary>
    /// 点「激活」：拿密钥去问服务器（POST /api/v2/license/activate）。
    ///
    /// ★ 校验**全在服务器上**（源码里只存哈希，见 app/activation.py）：
    ///   客户端只是把用户贴进来的那串原样送过去 —— 清洗、比对、限流都在那一头。
    /// ★ 成功之后服务器顺带回一份 activation（套餐、激活时间、打码密钥），
    ///   交给 <see cref="Activation.ApplyServerState"/> 记到内存里，然后才真的进软件。
    /// </summary>
    private async void ActivateSubmit_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var key = ActivateKey.Text.Trim();
        if (key.Length == 0)
        {
            Notice_(InfoBarSeverity.Warning, Loc.T("activate.step.enterKey"));
            return;
        }

        ClearNotice();
        SetBusy(true, ActivateSubmitButton, Loc.T("activate.busy"), ActivateLoading);
        try
        {
            var result = await _api.ActivateAsync(key);

            if (result.Ok)
            {
                // ★★ 服务器顺带把**许可证**签回来了（带 ECDSA 签名 + 硬件指纹）：
                //    存进本地缓存 —— 从此断网也能用（见 Services/LicenseCache）。
                var cached = LicenseCache.FromServer(JsonHelp.GetObject(result.Body, "license"), "activate");
                if (cached is not null) LicenseCache.Save(cached);

                Activation.ApplyServerState(JsonHelp.GetObject(result.Body, "activation"));

                if (Activation.IsOn)
                {
                    // ★ 密钥不留在这儿：激活已经记在服务器那个账号名下了，
                    //   本地再留一串明文只是多一处泄露点。
                    ActivateKey.Text = "";
                    SignedIn?.Invoke(this, EventArgs.Empty);
                    return;
                }

                // 服务器收了请求、却没说"已激活"（极端情况）→ 不把人放进去，让他再试
                Notice_(InfoBarSeverity.Warning, Loc.T("activate.step.notOn"));
                return;
            }

            // ★ 断网 / 超时不算"密钥不对"：说清楚"要联网"（与激活页那一处同一个说法）
            Notice_(result.Offline ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                    result.Message.Length > 0
                        ? result.Message
                        : (result.Offline ? Loc.T("activate.err.offline") : Loc.T("activate.err.format")));
        }
        finally
        {
            SetBusy(false, ActivateSubmitButton, ring: ActivateLoading);
        }
    }

    /// <summary>
    /// 激活屏上的「换个账号登录」：把这次会话退掉、回登录首屏。
    ///
    /// ★ 为什么真的退会话，而不是只把界面切回去：不退的话"已经登录"这件事还留着
    ///   （顶栏、托盘都当他登着），用户以为换成功了、其实没有。
    /// ★ 退登录走的是主窗口那条路 —— 它会顺手把界面切回登录层、停掉后台任务，
    ///   与"设置页里的退出登录"是同一个动作，行为一致。
    /// </summary>
    private async void ActivateSignOut_Click(object sender, RoutedEventArgs e)
    {
        ActivateKey.Text = "";

        // ★★ 顺序（2026-10-15 修：用户报"点「换个账户登录」太慢"）：
        //    ① 先调 SignOutAsync —— 它在**第一个 await 之前**就把本地凭据清掉了
        //       （见那里的说明），所以这一行返回时"已经退登"，只是任务里还剩网络那一截；
        //    ② 立刻把界面切走 —— 用户看到的是"一点就走"；
        //    ③ 最后才 await 那一截网络（它有 5 秒硬超时，见 AuthApi.SignOutAsync）。
        //    ★ 原来是把 ③ 写在 ② 前面：网络一慢（最坏 90 秒超时）就是"点了没反应"。
        var signOut = _api.SignOutAsync();

        try { App.Main?.ShowLoginLayer(); } catch { }

        try
        {
            // 退不掉（断网 / 超时）也无所谓：本地凭据已经清了，界面也已经切走了
            await signOut;
        }
        catch
        {
        }
    }

    // ============================================================
    //  找回口令
    // ============================================================
    private async void ForgotSend_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var identifier = ForgotIdentifier.Text.Trim();
        if (identifier.Length == 0)
        {
            Notice_(InfoBarSeverity.Warning, Loc.T("login.enterIdentifier"));
            return;
        }

        ClearNotice();
        SetBusy(true, ForgotSendButton, Loc.T("login.sending"));
        try
        {
            var result = await _api.ForgotPasswordAsync(identifier);
            if (result.Ok)
            {
                ForgotStep1.Visibility = Visibility.Collapsed;
                ForgotStep2.Visibility = Visibility.Visible;
                ResetCode.Text = "";
                Notice_(InfoBarSeverity.Success,
                        Loc.T("login.forgotSent"));
                ResetCode.Focus(FocusState.Programmatic);
                return;
            }
            Notice_(result.Offline ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : Loc.T("login.sendFailed"));
        }
        finally
        {
            SetBusy(false, ForgotSendButton);
        }
    }

    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var identifier = ForgotIdentifier.Text.Trim();
        var code = ResetCode.Text.Trim().ToUpperInvariant();
        var password = ResetPassword.Password;
        var again = ResetPassword2.Password;

        if (!RequireNotEmpty((identifier, "账号"), (code, "验证码"), (password, "新口令")))
        {
            Notice_(InfoBarSeverity.Warning, Loc.T("login.needAllReset"));
            return;
        }
        if (password != again)
        {
            Notice_(InfoBarSeverity.Warning, Loc.T("login.newPasswordMismatch"));
            return;
        }

        ClearNotice();
        SetBusy(true, ResetButton, Loc.T("login.resetting"));
        try
        {
            var result = await _api.ResetPasswordAsync(identifier, code, password);
            ResetPassword.Password = "";
            ResetPassword2.Password = "";

            if (result.Ok)
            {
                // ★★ 口令重置成功 → 回**首屏**（2026-10：口令登录那一屏已按用户要求移除）。
                //    ★ ShowStartMenu 会先清掉旧提示，所以那句成功提示必须写在它**之后**，
                //      顺序反过来会把刚写上的这句话抹掉。
                //    ★ 账号照样记在输入框里：将来把那一屏接回来时它就是预填值
                //      （与新口令配套使用，见 AppSettings.RememberedLogin）。
                LoginIdentifier.Text = identifier;
                LoginPassword.Password = "";

                ShowStartMenu();
                Notice_(InfoBarSeverity.Success, Loc.T("login.resetDone"));
                return;
            }

            Notice_(result.Offline ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : Loc.T("login.resetFailed"));
        }
        finally
        {
            SetBusy(false, ResetButton);
        }
    }
}
