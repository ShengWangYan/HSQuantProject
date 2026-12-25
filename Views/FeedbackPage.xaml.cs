using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace HensieyeQuant.Views;

/// <summary>
/// 反馈（内容见 FeedbackPage.xaml）。
///
/// ★★ 2026-10 按用户要求：**在主窗口里打开** —— 主窗口里有一层「反馈」浮层
///   （见 MainWindow.xaml 的 FeedbackLayer），这一段内容就装在里面。
///   所以这一页：
///     · 顶部那条「返回」已经整条删掉 —— 出口是浮层标题条右上角那个关闭按钮；
///     · 它只盖在当前界面之上，关掉就回到原来的地方，窗口位置大小都不动。
///
/// ★ 内容与提交逻辑一律没变：
///   · 外形照**微软反馈中心**；三张卡片进去的那张表单照用户给的三张截图；
///   · **三种类型分别落到服务器上三个目录**（见 Submit_Click 里的 type 与
///     服务端 app/api.py 的 FEEDBACK_TYPE_FOLDERS）：
///        提出建议 → storage/feedback/softfeedback/suggesstion/
///        报告问题 → storage/feedback/softfeedback/reportquestions/
///        给予称赞 → storage/feedback/softfeedback/getreward/
///   · 附件 = 原生文件选择器挑文件，提交时把文件内容按 base64 一并送给服务器
///     （**只剩这一件**：2026-10 按用户要求，原先的「捕获屏幕截图」与「记录步骤」
///       连同那两个服务一起删掉了，见 Services 目录里已不再有 StepRecorder / ScreenShot）。
///
/// ★ 附件列表是**静态**的：浮层关掉再打开时（哪怕这一页被重建）附件还得在。
/// </summary>
public sealed partial class FeedbackPage : Page
{
    private readonly AppState _state = AppState.Current;

    /// <summary>
    /// 宿主窗口的句柄（= **主窗口**自己的 HWND，见 MainWindow.ShowFeedback）。
    /// ★ 干什么用：「附加文件」那个原生文件选择器**必须先绑定一个窗口句柄**，
    ///   否则非打包应用会直接抛异常。这一段内容现在就在主窗口里显示，
    ///   绑主窗口的句柄，选择器才会正常出现在软件之上。
    /// </summary>
    private readonly IntPtr _hostHandle;

    /// <summary>这次要提交的是哪一类：suggestion / problem / praise（词条键同名后缀，见词条表）。</summary>
    private string _type = "suggestion";

    /// <summary>
    /// 已经挑好的附件（原生文件选择器选的）。
    /// ★ 静态：见类注释 —— 弹窗关掉再打开时（这一页是新建的）附件还得在。
    /// </summary>
    private static readonly List<StorageFile> Attachments = new();

    /// <summary>单个附件的上限（与服务端 FEEDBACK_MAX_FILE_BYTES 对齐）。</summary>
    private const long MaxFileBytes = 6 * 1024 * 1024;

    public FeedbackPage(IntPtr hostHandle)
    {
        _hostHandle = hostHandle;

        InitializeComponent();

        Loaded += (_, _) =>
        {
            // 账号那一段：上一行写清"反馈会带上账号"，下一行直接显示**当前账号的名字**
            // （2026-10 按用户要求：原来的「个人中心」按钮已去掉，换成这个名字）。
            // ★ 有昵称用昵称、没有就用账号名 —— 与侧栏底部那行、学生首页左上角同一条规则。
            var user = _state.Auth.Session;

            AccountText.Text = Loc.T("fb.accountNote");
            AccountName.Text = user is null
                ? Loc.T("fb.accountNone")
                : (string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName);

            // ★ 附件是静态的（见类注释）：回到这一页时把"已附加：…"那行重建出来
            RefreshAttachmentText();
        };
    }

    /// <summary>XAML 里 {x:Bind L('key')} 的入口（与其它页面同一套）。</summary>
    public string L(string key) => Loc.T(key);

    // ★★ 「个人中心」按钮已移除（2026-10 按用户要求）：那一行现在直接显示**账号的名字**，
    //    不再提供"离开反馈去别处"的入口（见 FeedbackPage.xaml 里账号那一段的说明）。
    //    原来它做的事是 App.Main?.CloseFeedback() + ShowProfile()，随按钮一起去掉。

    // ============================================================
    //  两层之间切换
    // ============================================================

    /// <summary>
    /// 点某张类型卡片 → 进填写层（表单就是用户给的那张截图的样子）。
    /// ★ 正文那一行的问句按类型换（词条键就是 fb.f.body.&lt;类型&gt;）。
    /// ★ 每次进来把上一次的**文字输入**清干净（**附件留着**：那是用户特意去挑来的，
    ///   当着他的面清掉太粗暴）。
    /// </summary>
    private void Type_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string type }) _type = type;

        try
        {
            BodyLabel.Text = Loc.T("fb.f.body." + _type);

            SummaryBox.Text = "";
            DetailBox.Text = "";
            CategoryBox.SelectedIndex = -1;
            CategoryBox.Text = "";
            TranslationCheck.IsChecked = false;
            ContactYesRadio.IsChecked = false;
            ContactNoRadio.IsChecked = false;
            EmailBox.Text = "";
            EmailBox.IsEnabled = false;

            ResultInfo.IsOpen = false;

            HomeLayer.Visibility = Visibility.Collapsed;
            ComposeLayer.Visibility = Visibility.Visible;
            ComposeTopBar.Visibility = Visibility.Visible;

            // ★ 进填写层：整层淡入 + 自下方轻轻升起（原生动画，每次进都跑）
            AnimateLayerIn(ComposeLayer, ComposeSlide);

            RefreshAttachmentText();
            UpdateSubmitState();

            SummaryBox.Focus(FocusState.Programmatic);
        }
        catch
        {
            // 打不开填写层就留在首页（点一下还能再试）
        }
    }

    /// <summary>
    /// 「取消」（固定在反馈窗口上方）：放弃这次填写，回**反馈首页**。
    /// </summary>
    private void CancelCompose_Click(object sender, RoutedEventArgs e) => GoHome();

    /// <summary>
    /// 从填写层回到**反馈首页**（同一页只换一层，和进来那一下对称 —— 见 <see cref="Type_Click"/>）。
    ///
    /// ★ 特意**不清空已经填的内容**：用户可能只是回首页看一眼、点另一个类型卡片再进来；
    ///   真正清空是在"进来时"做的（见 Type_Click），所以这里什么都不用动。
    /// </summary>
    private void GoHome()
    {
        try
        {
            ComposeLayer.Visibility = Visibility.Collapsed;
            ComposeTopBar.Visibility = Visibility.Collapsed;
            HomeLayer.Visibility = Visibility.Visible;

            // ★ 回首页：同一种手感、同一个方向（与进填写层对称，来回切不会忽左忽右）
            AnimateLayerIn(HomeLayer, HomeSlide);
        }
        catch
        {
            // 切不回去也不影响已经发出去的反馈
        }
    }

    /// <summary>
    /// 换层动画（2026-10 按用户要求"页面切换要有纯原生动画"）：
    /// 让刚露出来的那一层**淡入 + 自下方轻轻升起**。
    ///
    /// ★★ 全是原生 WinUI 动画：Storyboard + DoubleAnimation + 系统自带的 CubicEase，
    ///   没有第三方动画库、没有逐帧自绘。
    /// ★ 为什么用**显式播放**、不用 XAML 里那套隐式过渡（EntranceThemeTransition）：
    ///   隐式过渡只在"元素第一次出现"时自己放一遍，来回切几次就没动静了；
    ///   显式播放是每次换层都跑（按要求：切换始终有动画）。
    /// ★ 动画放不出来也不影响换层本身（按钮照常工作，只是"硬切"）。
    /// </summary>
    private static void AnimateLayerIn(FrameworkElement layer, TranslateTransform slide)
    {
        try
        {
            layer.Opacity = 0;
            slide.Y = 34;

            var storyboard = new Storyboard();

            var fade = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
            };
            Storyboard.SetTarget(fade, layer);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var rise = new DoubleAnimation
            {
                From = 34,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(300)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(rise, slide);
            Storyboard.SetTargetProperty(rise, "Y");

            storyboard.Children.Add(fade);
            storyboard.Children.Add(rise);
            storyboard.Begin();
        }
        catch
        {
            // ★ 关键兜底：动画没放出来时把这一层摆回看得见的样子 ——
            //   否则上面那句"先设成透明的"会让换过去的那一层是一片空白。
            try
            {
                layer.Opacity = 1;
                slide.Y = 0;
            }
            catch
            {
                // 连这个都失败也只能"硬切"，绝不能因此让反馈页用不了
            }
        }
    }

    // ============================================================
    //  表单：校验 / 联动
    // ============================================================

    /// <summary>
    /// 表单里任何一处变化都走这里（文本框、下拉、单选都是同一个方法）。
    /// ★ 事件签名能共用一个方法：XAML 生成的委托是 (object, 具体事件参数)，
    ///   而这里收 (object, RoutedEventArgs) —— 参数逆变，C# 允许。
    /// </summary>
    private void Form_Changed(object sender, RoutedEventArgs e) => UpdateSubmitState();

    /// <summary>
    /// 「能否联系我」联动电子邮件框：选"是"才让填（与截图里那个框一致）。
    /// ★ 从"是"改成"否"时**不清空**已填的邮箱：万一用户点错了再点回来，字还在。
    /// </summary>
    private void Contact_Changed(object sender, RoutedEventArgs e)
    {
        try { EmailBox.IsEnabled = ContactYesRadio.IsChecked == true; }
        catch
        {
            // 联动失败不影响提交（提交时读的是单选的实际状态）
        }

        UpdateSubmitState();
    }

    /// <summary>
    /// 带 * 的必填项都齐了才让点「提交」：
    /// 总结非空 + 正文至少 2 个字 + 选了类别 + 选了"能否联系"。
    /// ★ "是否共享日志"那一栏 2026-10 已删掉，所以它不再是必填项（见 FeedbackPage.xaml）。
    /// </summary>
    private void UpdateSubmitState()
    {
        try
        {
            var summaryOk = SummaryBox.Text.Trim().Length > 0;
            var bodyOk = DetailBox.Text.Trim().Length >= 2;
            var categoryOk = CategoryBox.SelectedIndex >= 0
                             || !string.IsNullOrWhiteSpace(CategoryBox.Text);
            var contactOk = ContactYesRadio.IsChecked == true || ContactNoRadio.IsChecked == true;

            SubmitButton.IsEnabled = summaryOk && bodyOk && categoryOk && contactOk;
        }
        catch
        {
            // 算不出来就先让按钮灰着（宁可不提交）
        }
    }

    // ★★ 「捕获屏幕截图」整段已删除（2026-10 按用户要求：反馈里只保留「附加文件」）。
    //    原来的做法是"3 秒后把软件窗口渲染成 PNG 附上"（RenderTargetBitmap），
    //    随它一起删掉的还有 Services/ScreenShot.cs。

    // ★★ 「记录步骤」整段已删除（2026-10 按用户要求：反馈里只保留「附加文件」）。
    //    原来它是一张照微软反馈中心做的对话框（诊断数据下拉 + "包括每个步骤的屏幕截图"），
    //    记下用户在软件里的每一次点击、停下来还能检查；
    //    随它一起删掉的还有 Services/StepRecorder.cs（以及它每步拍照用的 ScreenShot）。


    // ============================================================
    //  附加文件
    // ============================================================

    /// <summary>
    /// 「附加文件」：原生文件选择器挑几个文件（截图、日志、压缩包…），
    /// 提交时把**文件内容**按 base64 一并送给服务器（见 Submit_Click）。
    /// ★ 选择器必须先绑定窗口句柄，否则非打包应用会直接抛异常；
    ///   这里绑的是**主窗口**的句柄（见 _hostHandle）。
    /// </summary>
    private async void Attach_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hostHandle);
            picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".gif");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".txt");
            picker.FileTypeFilter.Add(".log");
            picker.FileTypeFilter.Add(".zip");

            var files = await picker.PickMultipleFilesAsync();
            if (files is null) return;

            foreach (var file in files)
            {
                if (Attachments.Count >= 5) break;      // 最多 5 个，与服务端一致
                Attachments.Add(file);
            }

            RefreshAttachmentText();
        }
        catch
        {
            // 选不了文件（没有默认位置 / 被系统拦下）不该影响别的
        }
    }

    /// <summary>刷新"已附加：…"那一行（没附件时是空的，不占一行空白）。</summary>
    private void RefreshAttachmentText()
    {
        try
        {
            if (Attachments.Count == 0)
            {
                AttachText.Text = "";
                return;
            }

            var names = new List<string>();
            foreach (var file in Attachments) names.Add(file.Name);

            AttachText.Text = Loc.T("fb.f.attached") + string.Join("；", names);
        }
        catch
        {
            // 显示不出来不影响提交
        }
    }

    // ============================================================
    //  提交
    // ============================================================

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SubmitButton.IsEnabled = false;

            // 附件：读成 base64（太大 / 读不到的跳过，并在界面上说明跳过几个）
            //   服务端一条反馈最多收 5 个，这里同样封顶（多余的算跳过）。
            // ★ 2026-10 起只剩一类附件了（用户自己挑的文件）——「记录步骤」里每步那张截图
            //   随该功能一起删掉，而「捕获屏幕截图」也没有了。
            var files = new JsonArray();
            var skipped = 0;
            var total = 0;

            foreach (var file in Attachments)
            {
                if (total >= 5)
                {
                    skipped++;
                    continue;
                }

                try
                {
                    var info = await file.GetBasicPropertiesAsync();
                    if (info.Size > (ulong)MaxFileBytes)
                    {
                        skipped++;
                        continue;
                    }

                    var bytes = await System.IO.File.ReadAllBytesAsync(file.Path);

                    files.Add(new JsonObject
                    {
                        ["name"] = file.Name,
                        ["dataBase64"] = Convert.ToBase64String(bytes),
                    });

                    total++;
                }
                catch
                {
                    skipped++;
                }
            }

            var body = new JsonObject
            {
                // ★ 类型决定落到服务器上哪个目录（服务端 FEEDBACK_TYPE_FOLDERS）
                ["type"] = _type,
                ["summary"] = SummaryBox.Text.Trim(),
                ["detail"] = DetailBox.Text.Trim(),
                ["category"] = CategoryBox.Text.Trim(),
                ["translationIssue"] = TranslationCheck.IsChecked == true,
                ["canContact"] = ContactYesRadio.IsChecked == true,
                ["contact"] = EmailBox.Text.Trim(),
                ["files"] = files,
                ["version"] = AppVersion.Text,
                ["os"] = Environment.OSVersion.VersionString,
                ["device"] = _state.DeviceName,
            };

            var result = await _state.Auth.SubmitFeedbackAsync(body);

            if (result.Ok)
            {
                ShowInfo(InfoBarSeverity.Success, Loc.T("feedback.done"));

                // 发完就清空（避免手一抖又点一次提交，发出两条一模一样的）
                SummaryBox.Text = "";
                DetailBox.Text = "";
                TranslationCheck.IsChecked = false;

                Attachments.Clear();
                RefreshAttachmentText();

                if (skipped > 0) ShowInfo(InfoBarSeverity.Informational, Loc.T("feedback.skipped", skipped));
            }
            else
            {
                ShowInfo(result.Offline ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                         result.Message.Length > 0 ? result.Message : Loc.T("feedback.failed"));
            }
        }
        catch
        {
            // 反馈本身出问题也不该影响软件的使用
            ShowInfo(InfoBarSeverity.Error, Loc.T("feedback.failed"));
        }
        finally
        {
            UpdateSubmitState();
        }
    }

    // ============================================================
    //  链接
    // ============================================================

    /// <summary>
    /// 网站「支持中心」页的地址 —— 首页那句「转到 HSQuant 支持」开的就是它。
    ///
    /// ★★ 2026-10 按用户要求：原来点这个链接只打开**网站首页**（AuthApi.BaseUrl），
    ///   现在直接进**支持中心**页。
    /// ★ 地址用的是**全站统一那套编码**：<c>/public/pages/&lt;base64(文件名)&gt;</c>，
    ///   这里 c3VwcG9ydC5odG1s = base64("support.html")（规则同服务端 app/__init__.py
    ///   的 _url_of：base64url、去掉末尾的 '='；"support.html" 正好 12 字节，
    ///   编出来就是 16 个字符，不用补）。
    ///   验证：<c>python -c "import base64;print(base64.urlsafe_b64encode(b'support.html').decode().rstrip('='))"</c>
    /// ★ 服务端那个 _url_of 是 Python 函数，客户端引用不到，所以这里写死这一串；
    ///   将来页面改名，改这一处即可。
    /// ★ 用 const 拼 BaseUrl：两边都是编译期常量，拼出来也还是常量。
    /// </summary>
    private const string SupportUrl = AuthApi.BaseUrl + "/public/pages/c3VwcG9ydC5odG1s";

    /// <summary>「隐私声明」：打开 HSQuant 网站（地址取 AuthApi.BaseUrl，仍是站点首页）。</summary>
    private async void Privacy_Click(object sender, RoutedEventArgs e) => await OpenSiteAsync(AuthApi.BaseUrl);

    /// <summary>
    /// 「转到 HSQuant 支持」：打开网站的**支持中心**页（见 <see cref="SupportUrl"/>）。
    /// ★ 内测计划那一栏 2026-10 已删掉，所以原来那个"两栏共用"的 Link_Click 也随之取消 ——
    ///   现在这一页只剩两个链接：这个（支持中心）与上面那个（隐私声明）。
    /// </summary>
    private async void Support_Click(object sender, RoutedEventArgs e) => await OpenSiteAsync(SupportUrl);

    /// <summary>
    /// 用系统默认浏览器打开一个网址。
    ///
    /// ★ 参数化（2026-10 按用户要求"支持中心与站点首页走同一段逻辑、只是地址不同"）：
    ///   原来它写死 <see cref="AuthApi.BaseUrl"/>，加个参数就不用为每个链接抄一份。
    /// ★ 只放行 http / https：万一哪天地址被配成 file: / ms-appx: 这种，不许当网页打开。
    /// ★★ 两道兜底（2026-10 按用户要求"点了要真能打开"）：
    ///   ① 先用系统 API（<c>Launcher.LaunchUriAsync</c>），它返回 true 就算完；
    ///   ② 它返回 false（某些机器上会这样，表现就是**点了没反应**）时，
    ///      再用"交给系统按默认浏览器打开"的老办法补一次。
    ///   两道都失败就静默 —— 点不开一个网页，绝不能把异常抛到反馈界面上。
    /// </summary>
    private static async Task OpenSiteAsync(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;

            if (await Windows.System.Launcher.LaunchUriAsync(uri)) return;

            // 兜底：让 shell 用默认浏览器打开这一串地址
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch
        {
            // 没有默认浏览器等情况：点不开也不该抛到界面
        }
    }

    /// <summary>把结果显示在那条原生 InfoBar 上。</summary>
    private void ShowInfo(InfoBarSeverity severity, string message)
    {
        ResultInfo.Severity = severity;
        ResultInfo.Message = message;
        ResultInfo.IsOpen = true;
    }
}
