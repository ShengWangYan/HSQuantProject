using System;
using HensieyeQuant.Core;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;

namespace HensieyeQuant.Views;

/// <summary>
/// 「发现新版本」提示窗。立刻更新走 <see cref="UpdateCoordinator"/>，关掉窗口也不中断下载。
/// </summary>
public sealed partial class UpdateWindow : Window
{
    private static UpdateWindow? _current;

    private const int CardWidth = 420;
    private const int CardHeight = 248;

    private readonly UpdateService.UpdateInfo _info;
    private bool _closing;

    public string L(string key) => Loc.T(key);

    private UpdateWindow(UpdateService.UpdateInfo info, bool trayCorner)
    {
        _info = info;

        InitializeComponent();
        Title = Loc.T("update.windowTitle");

        TitleText.Text = Loc.T("update.found", info.Version);
        NotesText.Text = info.Notes.Length > 0
            ? info.Notes
            : Loc.T("update.noNotes");
        StatusText.Text = Loc.T("update.current", AppVersion.Text);

        Appearance.ApplyThemeTo(Card, AppState.Current.Settings.Theme);

        if (trayCorner)
            WindowChrome.MakeBottomRightCard(this, CardWidth, CardHeight);
        else
            WindowChrome.MakeCenteredNearMain(this, CardWidth, CardHeight);

        UpdateCoordinator.ProgressChanged += OnProgress;
        Closed += (_, _) =>
        {
            UpdateCoordinator.ProgressChanged -= OnProgress;
            if (ReferenceEquals(_current, this)) _current = null;
        };

        if (UpdateCoordinator.IsBusy &&
            UpdateCoordinator.Installing is { } installing &&
            string.Equals(installing.Version, info.Version, StringComparison.OrdinalIgnoreCase))
        {
            EnterBusyUi();
        }
    }

    /// <summary>弹更新提示：主界面可见时贴主窗；托盘态贴右下角。</summary>
    public static void Prompt(UpdateService.UpdateInfo info)
    {
        try
        {
            UpdateCoordinator.Remember(info);

            if (_current is not null &&
                string.Equals(_current._info.Version, info.Version, StringComparison.OrdinalIgnoreCase))
            {
                try { _current.AppWindow.Show(); } catch { }
                WindowChrome.ShowWithoutFocus(_current);
                return;
            }

            _current?.HideOnly();

            var trayCorner = !IsMainWindowVisible();
            var window = new UpdateWindow(info, trayCorner);
            _current = window;
            WindowChrome.ShowWithoutFocus(window);
        }
        catch
        {
        }
    }

    /// <summary>从设置「立刻更新」进入：弹出并直接开始下载。</summary>
    public static void PromptAndInstall(UpdateService.UpdateInfo info)
    {
        Prompt(info);
        _current?.BeginInstall();
    }

    public static void CloseIfOpen()
    {
        try { _current?.CloseHard(); } catch { }
    }

    private static bool IsMainWindowVisible()
    {
        try
        {
            var main = App.Main;
            return main is not null && main.AppWindow.IsVisible;
        }
        catch
        {
            return false;
        }
    }

    private void Later_Click(object sender, RoutedEventArgs e)
    {
        if (UpdateCoordinator.IsBusy)
        {
            HideOnly();
            return;
        }

        UpdateCoordinator.Defer(_info);
        CloseHard();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        if (!UpdateCoordinator.IsBusy)
            UpdateCoordinator.Defer(_info);
        HideOnly();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (UpdateCoordinator.IsBusy)
        {
            HideOnly();
            return;
        }

        UpdateCoordinator.Defer(_info);
        CloseHard();
    }

    private void Install_Click(object sender, RoutedEventArgs e) => BeginInstall();

    private void BeginInstall()
    {
        EnterBusyUi();
        _ = UpdateCoordinator.StartInstallAsync(_info, DispatcherQueue);
    }

    private void EnterBusyUi()
    {
        InstallButton.IsEnabled = false;
        LaterButton.IsEnabled = true;
        Bar.Visibility = Visibility.Visible;
        if (Bar.Value <= 0) StatusText.Text = Loc.T("update.downloading");
    }

    private void OnProgress(double value, string status)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing) return;

            Bar.Visibility = Visibility.Visible;
            if (value >= 0) Bar.Value = Math.Clamp(value, 0, 1);
            StatusText.Text = status;

            if (!UpdateCoordinator.IsBusy)
            {
                InstallButton.Content = Loc.T("update.retry");
                InstallButton.IsEnabled = true;
                LaterButton.IsEnabled = true;
            }
        });
    }

    private void HideOnly()
    {
        try { AppWindow.Hide(); } catch { }
    }

    private void CloseHard()
    {
        if (_closing) return;
        _closing = true;
        if (ReferenceEquals(_current, this)) _current = null;
        try { Close(); } catch { }
    }
}
