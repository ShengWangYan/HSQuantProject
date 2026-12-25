using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using HensieyeQuant.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Storage.Streams;

namespace HensieyeQuant.Services;

/// <summary>
/// 当前登录账号的头像（内存里一份，所有界面共用）。
///
/// ★ 改完头像后侧栏 / 学生首页 / 选身份屏一起刷新。
/// ★ 本机不落盘；所有触 UI 的 Apply* 必须在 UI 线程（见 <see cref="Notify"/>）。
/// </summary>
internal static class UserAvatar
{
    private static readonly object Gate = new();
    private static byte[]? _bytes;
    private static string _dataUrl = "";
    private static string _displayName = "";
    private static bool _fetched;

    public static event Action? Changed;

    public static bool Fetched
    {
        get { lock (Gate) return _fetched; }
    }

    public static bool HasImage
    {
        get { lock (Gate) return _bytes is { Length: > 0 }; }
    }

    public static string DisplayName
    {
        get { lock (Gate) return _displayName; }
    }

    public static string DataUrl
    {
        get { lock (Gate) return _dataUrl; }
    }

    public static void SetDisplayName(string? name)
    {
        var n = (name ?? "").Trim();
        lock (Gate)
        {
            if (_displayName == n) return;
            _displayName = n;
        }
        Notify();
    }

    public static void SetDataUrl(string? dataUrl)
    {
        var text = dataUrl ?? "";
        byte[]? bytes = null;
        if (text.StartsWith("data:image/", StringComparison.Ordinal))
            bytes = DecodeDataUrl(text);

        lock (Gate)
        {
            // 同一份就别再广播，避免切层瞬间连刷导致闪退
            if (_dataUrl == text && ((_bytes is null && bytes is null)
                || (_bytes is not null && bytes is not null && _bytes.AsSpan().SequenceEqual(bytes))))
            {
                _fetched = true;
                return;
            }

            _dataUrl = text;
            _bytes = bytes;
            _fetched = true;
        }
        Notify();
    }

    public static void Clear()
    {
        lock (Gate)
        {
            if (_dataUrl.Length == 0 && _bytes is null && _displayName.Length == 0 && !_fetched)
                return;

            _dataUrl = "";
            _bytes = null;
            _displayName = "";
            _fetched = false;
        }
        Notify();
    }

    public static async Task RefreshAsync(AuthApi? api = null)
    {
        try
        {
            api ??= AppStateAuth();
            if (api is null || !api.IsSignedIn)
            {
                Clear();
                return;
            }

            var session = api.Session;
            var localName = session is null
                ? ""
                : (string.IsNullOrWhiteSpace(session.DisplayName) ? session.Username : session.DisplayName);

            // 只改名字、不广播 —— 等头像一起到了再发一次，减少切层时的并发 UI 写
            lock (Gate) _displayName = localName;

            var result = await api.GetProfileAsync().ConfigureAwait(false);
            if (!result.Ok || result.Body is null)
            {
                // 至少把名字推出去
                Notify();
                return;
            }

            var user = JsonHelp.GetObject(result.Body, "user");
            var nickname = JsonHelp.GetString(user, "displayName");
            var username = JsonHelp.GetString(user, "username");
            var display = nickname.Length > 0 ? nickname : username;
            var avatar = JsonHelp.GetString(user, "avatar");

            lock (Gate)
            {
                _displayName = display;
                _fetched = true;
            }
            SetDataUrl(avatar);
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("刷新账号头像失败（不影响使用）", ex);
        }
    }

    public static async Task ApplyAsync(PersonPicture? picture)
    {
        if (picture is null) return;

        string name;
        byte[]? bytes;
        lock (Gate)
        {
            name = _displayName;
            bytes = _bytes;
        }

        try { picture.DisplayName = name.Length > 0 ? name : " "; }
        catch { }

        if (bytes is null || bytes.Length == 0)
        {
            try { picture.ProfilePicture = null; } catch { }
            return;
        }

        try { picture.ProfilePicture = await ToBitmapAsync(bytes); }
        catch { try { picture.ProfilePicture = null; } catch { } }
    }

    public static async Task ApplyFooterAsync(
        PersonPicture? fallback,
        Ellipse? ellipse,
        ImageBrush? brush)
    {
        string name;
        byte[]? bytes;
        lock (Gate)
        {
            name = _displayName;
            bytes = _bytes;
        }

        if (fallback is not null)
        {
            try { fallback.DisplayName = name.Length > 0 ? name : " "; } catch { }
        }

        if (bytes is null || bytes.Length == 0 || ellipse is null || brush is null)
        {
            try { if (fallback is not null) fallback.ProfilePicture = null; } catch { }
            try { if (fallback is not null) fallback.Visibility = Visibility.Visible; } catch { }
            try { if (ellipse is not null) ellipse.Visibility = Visibility.Collapsed; } catch { }
            try { if (brush is not null) brush.ImageSource = null; } catch { }
            return;
        }

        try
        {
            var bmp = await ToBitmapAsync(bytes);
            brush.ImageSource = bmp;
            ellipse.Visibility = Visibility.Visible;
            if (fallback is not null) fallback.Visibility = Visibility.Collapsed;
        }
        catch
        {
            try { if (fallback is not null) fallback.Visibility = Visibility.Visible; } catch { }
            try { ellipse.Visibility = Visibility.Collapsed; } catch { }
        }
    }

    private static async Task<BitmapImage> ToBitmapAsync(byte[] bytes)
    {
        var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        // ★ 不 Dispose stream：BitmapImage 可能仍引用它；交给 GC
        return image;
    }

    private static AuthApi? AppStateAuth()
    {
        try { return Core.AppState.Current.Auth; }
        catch { return null; }
    }

    /// <summary>
    /// 广播变更。★ 尽量回到主窗口 UI 线程再 Invoke，避免后台线程改 XAML 闪退。
    /// </summary>
    private static void Notify()
    {
        try
        {
            var queue = App.Main?.DispatcherQueue;
            if (queue is null)
            {
                try { Changed?.Invoke(); } catch { }
                return;
            }

            if (queue.HasThreadAccess)
            {
                try { Changed?.Invoke(); } catch { }
                return;
            }

            queue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                try { Changed?.Invoke(); } catch { }
            });
        }
        catch
        {
            // 广播失败绝不能拖垮调用方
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
}
