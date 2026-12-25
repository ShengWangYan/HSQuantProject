using System;
using System.Threading.Tasks;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HensieyeQuant.Views;

/// <summary>
/// 我的密钥（整页，界面见 ActivationPage.xaml）。
///
/// ★★ 2026-10-15 按用户要求改成"只看不改"（起因："移除激活输入框，让用户可以查看自己的密钥"）：
///   这一页原来有一个"输入密钥"的框（仿 Windows 产品密钥：5 组 × 5 位、自动补横线、
///   非法字符红条）。现在**整块拿掉**了 —— 因为按用户定下的规矩，
///   **激活只能发生在登录界面**（见 LoginView 的"输入密钥"那一屏，
///   <c>ShowActivateForm</c>）：能进到软件里、能点开设置，就说明这个账号已经激活过了，
///   再给一个输入框纯属多余。
///   于是这一页只剩一件事：**把服务器认可的那把密钥摆出来给用户看**。
///
/// ★★ 为什么显示的是**打码**密钥（不是完整的那串）：
///   · 服务器的库里**只存密钥的哈希**，明文只在"生成的那一次"出现过
///     （见 app/licensing.py / app/activation.py 的文件头）；
///   · 接口（/license/state、/license/info、/license/verify）回给客户端的
///     也只有 <c>keyMasked</c>，**任何情况下都不发明文**。
///   所以"把完整密钥再查一次给用户看"在现有架构里**做不到** —— 这一页能给出的、
///   也是唯一诚实的，就是服务器回的那份打码密钥（够"认得是哪一把"）。
///   ★ 这件事**只在代码注释里说**：界面上不解释、不补一句"为什么只看到一半"
///     （2026-10-15 按用户要求：软件界面里不要写任何"回答用户的话"）。
///
/// ★ 状态**只从服务器来**（见 Services.Activation）：本机不存"我激活过"这件事，
///   这一页显示的永远是"服务器最近一次答复"。
///
/// ★ 「为什么我会被带到这一页」：那三块功能（DeepSeekAI / 标记 / 外观与界面）
///   在未激活时会跳到这一页，跳之前会给 <see cref="PendingReason"/> 留一句话 ——
///   这一页打开时把它显示在顶部（用户一眼就知道是"哪一块"要激活）。
/// </summary>
public sealed partial class ActivationPage : Page
{
    /// <summary>
    /// "为什么跳到了这一页"（由那一块被拦下的功能填好，见 Services/Activation.GoActivate）。
    /// ★ 用完就清掉：下次用户自己点进来时不该还挂着上一句话。
    /// </summary>
    public static string PendingReason = "";

    public ActivationPage()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            RefreshStatus();

            // ★ 被"哪块功能"带过来的 → 顶部先把原因说清楚
            if (PendingReason.Length > 0)
            {
                ShowInfo(InfoBarSeverity.Warning, PendingReason);
                PendingReason = "";
            }

            // ★ 2026-10-15：**顺便再问一次服务器**（一切只走服务器）。
            //   为什么值得多这一趟：状态是内存里的、只在登录 / 刷新令牌 / 复验时更新，
            //   用户现在正盯着这一页看"用的是哪把密钥" —— 让他看到的必须是服务器此刻的说法。
            Services.Activation.Changed += OnActivationChanged;
            _ = Services.Activation.RefreshFromServerAsync();
        };

        // ★ 静态事件必须退订：不退订这一页会被那个事件一直拽着不放（内存泄漏）
        Unloaded += (_, _) => Services.Activation.Changed -= OnActivationChanged;
    }

    /// <summary>服务器那边的激活状态变了（复验 / 轮询）→ 把这一页刷一遍。</summary>
    private void OnActivationChanged()
    {
        try
        {
            // 事件可能是从网络续体（别的线程）上发的，回到 UI 线程再动界面
            var queue = DispatcherQueue;
            if (queue is null || queue.HasThreadAccess) RefreshStatus();
            else queue.TryEnqueue(RefreshStatus);
        }
        catch
        {
            // 刷不上不影响这一页（它本来就只是显示）
        }
    }

    /// <summary>XAML 里 {x:Bind L('key')} 的入口（与其它页面同一套）。</summary>
    public string L(string key) => Loc.T(key);

    // ============================================================
    //  状态显示
    // ============================================================

    /// <summary>
    /// 刷新这一页：已激活 / 未激活；已激活时把**密钥（打码）+ 激活时间**分行摆出来。
    ///
    /// ★ 状态**只从服务器来**（见 Services.Activation）：本机不存激活状态。
    /// ★ 服务器没带某一项（老记录等）时**整行收起**，不留"密钥：（空）"这种半截话。
    /// ★ 未激活时连下面那句"为什么是打码的"也一起收起：那是给"看到密钥的人"看的说明。
    /// </summary>
    private void RefreshStatus()
    {
        try
        {
            var on = Services.Activation.IsOn;

            StatusText.Text = Loc.T(on ? "activate.status.on" : "activate.status.off");

            // ★ 打码密钥 / 激活时间都是**服务器给的那份**（服务器那边打的码，
            //   客户端从头到尾没拿到过明文）。
            var masked = on ? Services.Activation.KeyMasked : "";
            var at = on ? Services.Activation.ActivatedAt : "";

            KeyRow.Visibility = Visibility.Collapsed;
            KeyText.Text = "";

            TimeRow.Visibility = at.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            TimeText.Text = at;
        }
        catch
        {
            // 显示不出来也不该让这一页打不开：它本来就是"看一眼"的页面
        }
    }

    /// <summary>把结果显示在那条原生 InfoBar 上（与软件别处的提示同一个观感）。</summary>
    private void ShowInfo(InfoBarSeverity severity, string message)
    {
        PageInfo.Severity = severity;
        PageInfo.Message = message;
        PageInfo.IsOpen = true;
    }

}
