using System;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HensieyeQuant.Views;

/// <summary>
/// 这块面板要露出哪几段（2026-10 按用户要求：托盘上两个条目各开一块，只要自己那部分）。
///
/// ★ 三段怎么切见 ExportSettingsPanel.xaml 的说明：
///   定时（开关 + 间隔）/ 位置（文件夹 + 保留份数）/ 收尾（退出时导出 + 立即导出 + 状态）。
/// </summary>
public enum ExportPanelSection
{
    /// <summary>整块 —— 软件里的「设置」页用这个。</summary>
    All,

    /// <summary>只要"定时自动导出"那部分 —— 托盘菜单点「定时自动导出」时用。</summary>
    AutoExport,

    /// <summary>只要"导出位置"那部分 —— 托盘菜单点「导出位置」时用。</summary>
    Location,
}

/// <summary>
/// 「表格自动导出」设置面板（界面见 ExportSettingsPanel.xaml）。
///
/// ★★ 2026-10 按用户要求：**两个地方共用同一套面板**，界面与操作完全一致 ——
///   · 软件里的「设置」页（SettingsPage）；
///   · 系统托盘菜单点「定时自动导出」时，在托盘面板左侧弹出的那扇小窗
///     （Views/TrayExportWindow）。
///
/// ★★ 实时同步（这是这个类最要紧的一条）：
///   两边读写的是**同一份**设置（AppState.Current.Settings）。每次
///   <see cref="AppSettings.Save"/> 都会触发它的 <c>Saved</c> 事件，
///   这里订阅了那个事件 → 重新读一遍当前值摆回控件。
///   于是在托盘小窗里改了，软件设置页上（如果正开着）立刻跟着变；反过来也一样。
///   ★ 事件可能在别的线程上抛（服务器设置套用、后台同步等），所以必须回界面线程再改控件。
///
/// ★ 所有改动都即时落盘（Settings.Save），没有"保存"按钮 —— 与设置页同一条规矩。
/// </summary>
public sealed partial class ExportSettingsPanel : UserControl
{
    private readonly AppState _state = AppState.Current;

    /// <summary>正在把设置摆回控件时置位 —— 免得控件自己的事件反过来又去保存一遍。</summary>
    private bool _loading;

    /// <summary>当前露出的是哪几段。默认整块（设置页什么都不用做）。</summary>
    private ExportPanelSection _section = ExportPanelSection.All;

    public ExportSettingsPanel()
    {
        InitializeComponent();

        Configure(ExportPanelSection.All);

        Loaded += (_, _) =>
        {
            RefreshFromSettings();

            // ★ 订阅"设置变了"：自己改、或**另一边**（软件设置页 / 托盘小窗）改，
            //   都会走到这里重新读一遍 —— 这就是两处实时同步的全部机制。
            //   ★ 先减后加：Loaded 有可能来第二次（控件被重新挂上树），重复订阅会刷两遍。
            _state.Settings.Saved -= OnSettingsSaved;
            _state.Settings.Saved += OnSettingsSaved;
        };

        Unloaded += (_, _) => Detach();
    }

    /// <summary>XAML 里 {x:Bind L('key')} 的入口（与其它页面 / 控件同一套）。</summary>
    public string L(string key) => Loc.T(key);

    /// <summary>
    /// 决定露出哪几段（以及标题/说明写什么）。
    ///
    /// ★ 谁调：
    ///   · 设置页 —— 不用调，默认就是「整块」；
    ///   · 托盘左侧那块面板 —— 建好之后（见 TrayExportWindow 的构造）按点的是哪一条调一次。
    /// ★ 随时可调（只是在切 Visibility 与文案），构造前后都不会出错。
    /// </summary>
    public void Configure(ExportPanelSection section)
    {
        try
        {
            _section = section;

            var auto = section == ExportPanelSection.All || section == ExportPanelSection.AutoExport;
            var place = section == ExportPanelSection.All || section == ExportPanelSection.Location;

            TimingGroup.Visibility = auto ? Visibility.Visible : Visibility.Collapsed;
            FinishGroup.Visibility = auto ? Visibility.Visible : Visibility.Collapsed;
            PlaceGroup.Visibility = place ? Visibility.Visible : Visibility.Collapsed;

            // 标题/说明：整块与"定时"那块说的是同一件事（表格自动导出），只是宽窄不同；
            // "位置"那块换成只讲文件夹的说法（settings.export.locationDesc）。
            SectionTitle.Text = Loc.T(section == ExportPanelSection.Location
                ? "tray.exportLocation"
                : "settings.card.export");

            SectionDesc.Text = Loc.T(section == ExportPanelSection.Location
                ? "settings.export.locationDesc"
                : "settings.export.desc");
        }
        catch
        {
            // 摆不成最多是"露出的段不对"，不影响设置读写本身
        }
    }

    /// <summary>
    /// 摘掉"设置变了"的订阅。
    ///
    /// ★ 谁要调：宿主把这块面板丢掉的时候。
    ///   · 页面里（设置页）：Unloaded 会自动调；
    ///   · 独立小窗里（托盘那扇）：**窗口关闭不一定触发控件的 Unloaded**，
    ///     所以那扇窗的 Closed 里显式叫一次（见 TrayExportWindow）。
    /// ★ 不摘会怎样：Settings 是长期活着的对象，会一直攥着已经丢掉的面板；
    ///   每开一次小窗就多一份，设置一保存就白刷一堆死控件。
    /// ★ 重复调无害。
    /// </summary>
    public void Detach()
    {
        try { _state.Settings.Saved -= OnSettingsSaved; } catch { }
    }

    /// <summary>设置变了（任何一处保存都会来）→ 回到界面线程重新读一遍当前值。</summary>
    private void OnSettingsSaved(object? sender, EventArgs e)
    {
        try
        {
            if (DispatcherQueue.HasThreadAccess)
            {
                RefreshFromSettings();
                return;
            }

            DispatcherQueue.TryEnqueue(RefreshFromSettings);
        }
        catch
        {
            // 同步不上最多是"这一块显示的还是旧值"，下次打开会读对
        }
    }

    /// <summary>
    /// 把当前设置摆回控件。
    /// public：宿主（设置页 / 托盘小窗）也可以在需要时主动叫一次。
    /// </summary>
    public void RefreshFromSettings()
    {
        _loading = true;
        try
        {
            var s = _state.Settings;

            AutoExportSwitch.IsOn = s.AutoExportEnabled;
            IntervalBox.Value = Math.Clamp(s.AutoExportMinutes, 1, 1440);
            // 导出位置固定，不再是用户设置项（见 Services/ExportFolder）
            FolderBox.Text = ExportFolder.Path;
            KeepBox.Value = Math.Clamp(s.AutoExportKeep, 0, 500);
            ExportOnExitCheck.IsChecked = s.AutoExportOnExit;

            ExportStatusText.Text = LastExportText();
        }
        catch
        {
            // 读不出来最多是这块空着，绝不能让设置页 / 托盘小窗打不开
        }
        finally
        {
            _loading = false;
        }
    }

    // ============================================================
    //  自动导出
    // ============================================================
    private void AutoExport_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        _state.Settings.AutoExportEnabled = AutoExportSwitch.IsOn;
        _state.Settings.Save();
        _state.Exporter.Restart();

        ShowInfo(InfoBarSeverity.Informational, AutoExportSwitch.IsOn
            ? (_state.Settings.AutoExportFolder.Length > 0
                ? Loc.T("settings.export.on")
                : Loc.T("settings.export.onNoFolder"))
            : Loc.T("settings.export.off"));
    }

    private void Interval_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading) return;

        var minutes = ToInt(args.NewValue, 30, 1, 1440);
        IntervalBox.Value = minutes;   // 把纠正后的值写回，避免界面显示 NaN
        _state.Settings.AutoExportMinutes = minutes;
        _state.Settings.Save();
        _state.Exporter.Restart();
    }

    private void Keep_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading) return;

        var keep = ToInt(args.NewValue, 30, 0, 500);
        KeepBox.Value = keep;
        _state.Settings.AutoExportKeep = keep;
        _state.Settings.Save();
    }

    private void ExportOnExit_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.Settings.AutoExportOnExit = ExportOnExitCheck.IsChecked == true;
        _state.Settings.Save();
    }

    /// <summary>NumberBox 允许清空，此时 Value 是 NaN —— 必须兜住，否则会存下 NaN 变成一个坏配置。</summary>
    private static int ToInt(double value, int fallback, int min, int max)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
        return (int)Math.Clamp(Math.Round(value), min, max);
    }

    /// <summary>在资源管理器里打开导出文件夹（万一被删了，顺手建回来）。</summary>
    private void OpenExportFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = ExportFolder.Ensure();

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Warning, Loc.T("settings.export.openFailed", ex.Message));
        }
    }

    /// <summary>
    /// 把导出文件夹固定到资源管理器侧边栏（快速访问）。
    /// ★ 首次创建目录时软件已经自动做过一次；这个按钮是给"当时没固定成功"
    ///   或者"用户后来手动取消了固定"准备的，所以它会**强制**再试一次。
    /// </summary>
    private async void PinExportFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = ExportFolder.Ensure();

            // 走 Shell COM，可能慢：别卡着界面
            var ok = await Task.Run(() => ExportFolder.Pin(path));

            ShowInfo(ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                ok ? Loc.T("settings.export.pinned") : Loc.T("settings.export.pinFailed"));
        }
        catch
        {
            ShowInfo(InfoBarSeverity.Warning, Loc.T("settings.export.pinFailed"));
        }
    }

    private async void ExportNow_Click(object sender, RoutedEventArgs e)
    {
        ExportNowButton.IsEnabled = false;
        ExportStatusText.Text = Loc.T("settings.export.running");

        try
        {
            // ★ Ok 是导出器给出的**结构化**结果，不再靠"文本里有没有'失败'两个字"判断 ——
            //   提示语现在会跟着界面语言变，用文案当判断依据就不可靠了。
            var result = await _state.Exporter.ExportAsync();
            ExportStatusText.Text = result.Message;

            ShowInfo(result.Ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning, result.Message);

            // 导出成功后，状态栏换成"上次导出：时间  文件名"
            if (result.Ok) ExportStatusText.Text = LastExportText();
        }
        catch (Exception ex)
        {
            ExportStatusText.Text = Loc.T("settings.export.failed", ex.Message);
            ShowInfo(InfoBarSeverity.Error, Loc.T("settings.export.failed", ex.Message));
        }
        finally
        {
            ExportNowButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 状态栏那句"上次导出：…"。
    ///
    /// ★ 用设置里存的两个**事实**字段（时间戳 + 文件名）现拼，所以它会跟着界面语言变。
    /// ★ 旧版本只存了一整句拼好的中文（LastAutoExport）：这里兼容显示一次，
    ///   下次导出成功后就会被新格式（时间 + 文件名）取代。
    /// </summary>
    private string LastExportText()
    {
        var s = _state.Settings;

        if (s.LastExportAt > 0)
        {
            var when = FormatTime(s.LastExportAt);
            var what = s.LastExportFileName.Length > 0 ? s.LastExportFileName : "";

            return Loc.T("settings.export.last", (when + "  " + what).Trim());
        }

        if (s.LastAutoExport.Length > 0) return Loc.T("settings.export.last", s.LastAutoExport);

        return Loc.T("settings.export.never");
    }

    /// <summary>按当前语言的习惯格式化时间（unix 秒 → 本机时间）。</summary>
    private static string FormatTime(long unixSeconds)
    {
        try
        {
            var when = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();
            return when.ToString("g", System.Globalization.CultureInfo.GetCultureInfo(Loc.Current));
        }
        catch
        {
            return "";
        }
    }

    /// <summary>把结果显示在这块面板自己那条原生 InfoBar 上。</summary>
    private void ShowInfo(InfoBarSeverity severity, string message)
    {
        try
        {
            ResultInfo.Severity = severity;
            ResultInfo.Message = message;
            ResultInfo.IsOpen = true;
        }
        catch
        {
            // 提示显示不出来不影响设置本身已经生效
        }
    }
}
