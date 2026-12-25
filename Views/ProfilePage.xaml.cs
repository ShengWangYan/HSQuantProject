using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace HensieyeQuant.Views;

/// <summary>
/// 个人中心：教师端居中布局（仿 Google 账户页）+ 头像裁剪上传；
/// 学生端仍只显示居中昵称。
///
/// ★ 头像：本机不落盘缓存；每次进页从 /api/v2/profile 取 dataURL。
///   上传后服务端写入 storage/userdata/&lt;账号&gt;/avatar.*。
/// </summary>
public sealed partial class ProfilePage : Page, IReloadable
{
    private readonly AuthApi _api = AppState.Current.Auth;
    private bool _busy;
    private string _currentAvatarDataUrl = "";

    public ProfilePage()
    {
        InitializeComponent();

        // ★ 2026-12-04：左侧按钮卡片默认停在第一项"个人资料"，右边就显示它的界面。
        //   放在这里（而不是 XAML 的 SelectedIndex）是为了让切换逻辑只在一个地方跑。
        SectionList.SelectedIndex = 0;

        if (AppState.Current.Panel == PanelMode.Student)
        {
            HomeButton.Visibility = Visibility.Visible;
            FullProfile.Visibility = Visibility.Collapsed;
            StudentPanel.Visibility = Visibility.Visible;
            StudentNickname.Text = LocalDisplayName();
        }
        else
        {
            StudentPanel.Visibility = Visibility.Collapsed;
        }

        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await LoadAsync();

    private static string LocalDisplayName()
    {
        try
        {
            var user = AppState.Current.Auth.Session;
            if (user is null) return "";
            return string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName;
        }
        catch
        {
            return "";
        }
    }

    public string L(string key) => Loc.T(key);

    private void Home_Click(object sender, RoutedEventArgs e) => App.Main?.ShowStudentHome();

    /// <summary>
    /// 上方按钮长条切换下面的具体界面。
    /// ★ 2026-12-04：个人中心改成"固定一页、不滚动"，所以这里不再用 Visibility 切换，
    ///   而是把目标界面**重新加入视觉树** —— ContentHost 上挂了 EntranceThemeTransition，
    ///   加进去的那一刻由系统播放"淡入 + 上移"的原生过渡，不手写动画。
    /// </summary>
    private void SectionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // XAML 解析时这一项可能比后面几个 Section 先生成，别在这时炸
        if (ContentHost is null || ProfileSection is null
            || SecuritySection is null || DevicesSection is null)
        {
            return;
        }

        var tag = (SectionList.SelectedItem as ListBoxItem)?.Tag as string ?? "profile";

        // ★ 2026-12-04：原来的"个人资料 / 基本信息"两页已合并成"个人信息"一页，
        //   tag 只剩 profile / security / devices 三种。
        var target = tag switch
        {
            "security" => SecuritySection,
            "devices" => DevicesSection,
            _ => ProfileSection,
        };

        // 已经在显示就别白播一次动画（首屏 SelectedIndex=0 会走到这里）
        if (ContentHost.Children.Count == 1 && ReferenceEquals(ContentHost.Children[0], target))
        {
            return;
        }

        target.Visibility = Visibility.Visible;

        ContentHost.Children.Clear();
        ContentHost.Children.Add(target);   // ← 这一步触发上面的原生过渡
    }

    private void Show(InfoBarSeverity severity, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Notice.Severity = severity;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    private void SetBusy(bool busy, Button? button = null, string busyText = "处理中…")
    {
        _busy = busy;
        if (button is null) return;

        try
        {
            if (busy)
            {
                button.Tag ??= button.Content;
                button.Content = busyText;
                button.IsEnabled = false;
            }
            else
            {
                if (button.Tag is not null) button.Content = button.Tag;
                button.IsEnabled = true;
            }
        }
        catch
        {
        }
    }

    // ============================================================
    //  读取资料
    // ============================================================
    private async Task LoadAsync()
    {
        SetBusy(true);
        try
        {
            var result = await _api.GetProfileAsync();
            if (!result.Ok)
            {
                Show(InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : "读取资料失败，请稍后重试。");
                return;
            }

            var user = JsonHelp.GetObject(result.Body, "user");
            var nickname = JsonHelp.GetString(user, "displayName");
            var username = JsonHelp.GetString(user, "username");
            var email = JsonHelp.GetString(user, "email");
            var verified = user is not null && JsonHelp.GetBool(user, "emailVerified");
            var avatar = JsonHelp.GetString(user, "avatar");

            var display = nickname.Length > 0 ? nickname : username;
            DisplayNameText.Text = display;
            StudentNickname.Text = display;
            EmailText.Text = email + (verified ? " · 已验证" : " · 未验证");
            UsernameText.Text = username.Length > 0 ? "@" + username : "";
            NicknameBox.Text = nickname;
            NicknameSummary.Text = nickname.Length > 0 ? nickname : "使用账号名显示";
            EmailSummary.Text = email.Length > 0 ? email : "未设置";

            EmailHint.Text = "验证码会发到新邮箱。能收到就说明那个邮箱归你所有。";

            await ApplyAvatarAsync(avatar);
            // 进页也同步到全局，保证侧栏 / 学生端显示的是同一张
            UserAvatar.SetDisplayName(display);
            UserAvatar.SetDataUrl(avatar);

            RenderDevices(JsonHelp.GetArray(result.Body, "devices"),
                          JsonHelp.GetLong(result.Body, "currentDevice"));
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "读取出错：" + ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task ApplyAvatarAsync(string dataUrl)
    {
        _currentAvatarDataUrl = dataUrl ?? "";
        RemoveAvatarButton.Visibility = _currentAvatarDataUrl.StartsWith("data:image/", StringComparison.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;

        AvatarPicture.DisplayName = DisplayNameText.Text;

        if (!_currentAvatarDataUrl.StartsWith("data:image/", StringComparison.Ordinal))
        {
            AvatarPicture.ProfilePicture = null;
            return;
        }

        try
        {
            var bytes = DecodeDataUrl(_currentAvatarDataUrl);
            if (bytes is null || bytes.Length == 0)
            {
                AvatarPicture.ProfilePicture = null;
                return;
            }

            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);

            var image = new BitmapImage();
            await image.SetSourceAsync(stream);
            AvatarPicture.ProfilePicture = image;
        }
        catch
        {
            AvatarPicture.ProfilePicture = null;
        }
    }

    private static byte[]? DecodeDataUrl(string dataUrl)
    {
        try
        {
            var comma = dataUrl.IndexOf(',');
            if (comma < 0) return null;
            return Convert.FromBase64String(dataUrl[(comma + 1)..]);
        }
        catch
        {
            return null;
        }
    }

    // ============================================================
    //  头像
    // ============================================================
    private async void ChangeAvatar_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".webp");
            picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;

            var hwnd = Shell.MainWindowHandle;
            if (hwnd == IntPtr.Zero && App.Main is not null)
                hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.Main);
            if (hwnd != IntPtr.Zero)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var dialog = new AvatarCropDialog { XamlRoot = XamlRoot };
            await dialog.LoadFromFileAsync(file);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var dataUrl = dialog.ResultDataUrl;
            if (string.IsNullOrEmpty(dataUrl))
            {
                Show(InfoBarSeverity.Warning, "未能生成头像，请换一张图再试。");
                return;
            }

            SetBusy(true, ChangeAvatarButton, "…");
            var result = await _api.UpdateProfileAsync(null, dataUrl);
            if (!result.Ok)
            {
                Show(InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : "头像上传失败。");
                return;
            }

            _api.MergeUser(result.Body);
            var user = JsonHelp.GetObject(result.Body, "user");
            var avatar = JsonHelp.GetString(user, "avatar");
            // ★ 先写入全局头像（侧栏 / 学生首页 / 选身份屏立刻跟着变），再刷本页
            UserAvatar.SetDataUrl(string.IsNullOrEmpty(avatar) ? dataUrl : avatar);
            UserAvatar.SetDisplayName(DisplayNameText.Text);
            await ApplyAvatarAsync(string.IsNullOrEmpty(avatar) ? dataUrl! : avatar);
            Show(InfoBarSeverity.Success, "头像已更新。");
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "设置头像失败：" + ex.Message);
        }
        finally
        {
            SetBusy(false, ChangeAvatarButton);
        }
    }

    private async void RemoveAvatar_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "移除头像",
            Content = "确定去掉当前头像吗？将恢复为姓名首字。",
            PrimaryButtonText = "移除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        SetBusy(true);
        try
        {
            var result = await _api.UpdateProfileAsync(null, "");
            if (!result.Ok)
            {
                Show(InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : "移除失败。");
                return;
            }

            _api.MergeUser(result.Body);
            UserAvatar.SetDataUrl("");
            await ApplyAvatarAsync("");
            Show(InfoBarSeverity.Success, "已移除头像。");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void RenderDevices(JsonArray? devices, long currentId)
    {
        DeviceList.Children.Clear();

        if (devices is null || devices.Count == 0)
        {
            DeviceList.Children.Add(new TextBlock
            {
                Text = "暂时没有其它登录设备。",
                FontSize = 12,
                Opacity = 0.75,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            return;
        }

        foreach (var node in devices)
        {
            if (node is not JsonObject device) continue;

            var id = JsonHelp.GetLong(device, "id");
            var name = JsonHelp.GetString(device, "deviceName");
            var last = JsonHelp.GetString(device, "lastSeenAt");
            var isCurrent = id == currentId;

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 2 };
            info.Children.Add(new TextBlock
            {
                Text = (name.Length > 0 ? name : "未知设备") + (isCurrent ? "（当前）" : ""),
                FontSize = 14,
            });
            info.Children.Add(new TextBlock
            {
                Text = "最近活动：" + (last.Length > 0 ? last : "—"),
                FontSize = 12,
                Opacity = 0.75,
            });
            row.Children.Add(info);

            if (isCurrent)
            {
                var tag = new TextBlock
                {
                    Text = "正在使用",
                    FontSize = 12,
                    Opacity = 0.75,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(tag, 1);
                row.Children.Add(tag);
            }
            else
            {
                var button = new Button { Content = "退出" };
                var captured = id;
                button.Click += async (_, _) => await RevokeDeviceAsync(button, captured);
                Grid.SetColumn(button, 1);
                row.Children.Add(button);
            }

            DeviceList.Children.Add(row);
        }
    }

    private async Task RevokeDeviceAsync(Button button, long sessionId)
    {
        if (_busy) return;
        SetBusy(true, button, "…");
        try
        {
            var result = await _api.RevokeDeviceAsync(sessionId);
            if (!result.Ok)
            {
                Show(InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : "退出该设备失败。");
                return;
            }
            await LoadAsync();
            Show(InfoBarSeverity.Success, "已让那台设备退出登录。");
        }
        finally
        {
            SetBusy(false, button);
        }
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "退出登录",
            Content = "退出后需要重新输入账号和口令。已保存的数据不受影响。",
            PrimaryButtonText = "退出登录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        SetBusy(true, SignOutButton, "退出中…");
        try
        {
            try { await AppState.Current.SettingsSync.FlushAsync(); } catch { }
            await _api.SignOutAsync();
            App.ShowLogin("已退出登录。");
        }
        finally
        {
            SetBusy(false, SignOutButton);
        }
    }

    private async void SaveNickname_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var nickname = NicknameBox.Text.Trim();
        SetBusy(true, SaveNicknameButton, "保存中…");
        try
        {
            var result = await _api.UpdateProfileAsync(nickname, null);
            if (!result.Ok)
            {
                Show(InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : "保存失败。");
                return;
            }

            _api.MergeUser(result.Body);
            await LoadAsync();
            UserAvatar.SetDisplayName(DisplayNameText.Text);
            Show(InfoBarSeverity.Success, nickname.Length > 0 ? "昵称已更新。" : "昵称已清空。");
        }
        finally
        {
            SetBusy(false, SaveNicknameButton);
        }
    }

    private async void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var current = CurrentPasswordBox.Password;
        var next = NewPasswordBox.Password;
        var again = NewPasswordBox2.Password;

        if (current.Length == 0)
        {
            Show(InfoBarSeverity.Warning, "请先输入当前口令。");
            return;
        }
        if (next.Length < 10)
        {
            Show(InfoBarSeverity.Warning, "新口令至少 10 位。");
            return;
        }
        if (next != again)
        {
            Show(InfoBarSeverity.Warning, "两次输入的新口令不一致。");
            return;
        }

        SetBusy(true, ChangePasswordButton, "更新中…");
        try
        {
            var result = await _api.ChangePasswordAsync(current, next);
            CurrentPasswordBox.Password = "";
            NewPasswordBox.Password = "";
            NewPasswordBox2.Password = "";

            if (!result.Ok)
            {
                Show(InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : "更新口令失败。");
                return;
            }

            Show(InfoBarSeverity.Success,
                result.Message.Length > 0 ? result.Message : "口令已更新。");
        }
        finally
        {
            SetBusy(false, ChangePasswordButton);
        }
    }

    private async void SendEmailCode_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var target = NewEmailBox.Text.Trim();
        if (target.Length == 0)
        {
            Show(InfoBarSeverity.Warning, "请填写新邮箱。");
            return;
        }

        SetBusy(true, SendEmailCodeButton, "发送中…");
        try
        {
            var result = await _api.RequestEmailChangeAsync(target);
            if (!result.Ok)
            {
                Show(InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : "发送验证码失败。");
                return;
            }

            EmailCodeRow.Visibility = Visibility.Visible;
            EmailCodeBox.Text = "";
            Show(InfoBarSeverity.Success,
                result.Message.Length > 0 ? result.Message : "验证码已发到新邮箱。");
        }
        finally
        {
            SetBusy(false, SendEmailCodeButton);
        }
    }

    private async void ConfirmEmail_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var code = EmailCodeBox.Text.Trim().ToUpperInvariant();
        if (code.Length == 0)
        {
            Show(InfoBarSeverity.Warning, "请填写验证码。");
            return;
        }

        SetBusy(true, ConfirmEmailButton, "确认中…");
        try
        {
            var result = await _api.ConfirmEmailChangeAsync(code);
            if (!result.Ok)
            {
                Show(InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : "验证码不正确。");
                return;
            }

            _api.MergeUser(result.Body);
            EmailCodeRow.Visibility = Visibility.Collapsed;
            EmailCodeBox.Text = "";
            NewEmailBox.Text = "";
            await LoadAsync();
            Show(InfoBarSeverity.Success, "邮箱已更换。");
        }
        finally
        {
            SetBusy(false, ConfirmEmailButton);
        }
    }

    private async void DeleteAccount_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var passwordBox = new PasswordBox { PlaceholderText = "输入当前口令以确认" };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "注销后，这个账号与全部资料会被永久删除，无法恢复。",
        });
        panel.Children.Add(passwordBox);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "确定要注销账号吗？",
            Content = panel,
            PrimaryButtonText = "永久注销",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        SetBusy(true);
        try
        {
            var result = await _api.DeleteAccountAsync(passwordBox.Password);
            passwordBox.Password = "";

            if (!result.Ok)
            {
                Show(InfoBarSeverity.Error,
                    result.Message.Length > 0 ? result.Message : "注销失败，请稍后重试。");
                return;
            }

            _api.ForgetSession("账号已注销。");
        }
        finally
        {
            SetBusy(false);
        }
    }

    public Task FlushPendingAsync() => Task.CompletedTask;
}
