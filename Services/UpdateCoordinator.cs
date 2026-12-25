using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;

namespace HensieyeQuant.Services;

/// <summary>
/// 更新流程总控：发现新版本、稍后提醒、后台下载，与提示窗是否打开无关。
///
/// ★ 下载 / 解压可以在用户继续使用软件时进行；真正换文件仍须退出当前进程
///   （见 <see cref="UpdateApplier"/>），那一步由本类在准备就绪后触发。
/// </summary>
public static class UpdateCoordinator
{
    private static readonly object Gate = new();
    private static UpdateService.UpdateInfo? _pending;
    private static UpdateService.UpdateInfo? _installing;
    private static CancellationTokenSource? _cts;
    private static Task? _job;
    private static bool _promptSuppressed;

    /// <summary>设置页「发现新版本」等 UI 刷新。</summary>
    public static event Action? Changed;

    /// <summary>下载进度 0~1；解压阶段为 -1。</summary>
    public static event Action<double, string>? ProgressChanged;

    /// <summary>下载解压成功并已启动更新器后，由 App 挂上：关更新窗 + 正常退出。</summary>
    public static Action? RequestExitForUpdate { get; set; }

    /// <summary>
    /// 设置页「发现新版本」入口用的信息。
    /// ★ 仅在用户点过「稍后更新 / 关掉提示」之后才返回，避免窗还开着时旁边再挂一条。
    /// </summary>
    public static UpdateService.UpdateInfo? Pending
    {
        get
        {
            lock (Gate)
            {
                return _promptSuppressed ? _pending : null;
            }
        }
    }

    /// <summary>内部记住的可用更新（下载用，不论是否稍后）。</summary>
    public static UpdateService.UpdateInfo? Available
    {
        get { lock (Gate) return _pending; }
    }

    /// <summary>是否正在下载 / 解压。</summary>
    public static bool IsBusy
    {
        get { lock (Gate) return _job is { IsCompleted: false }; }
    }

    /// <summary>当前正在装的版本（忙时有值）。</summary>
    public static UpdateService.UpdateInfo? Installing
    {
        get { lock (Gate) return _installing; }
    }

    /// <summary>启动时读回「稍后」留下的提醒；版本已不新则清掉。</summary>
    public static void Load()
    {
        try
        {
            var path = StorePath;
            if (!File.Exists(path)) return;

            var json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var version = root.TryGetProperty("version", out var v) ? v.GetString() : null;
            var url = root.TryGetProperty("url", out var u) ? u.GetString() : null;
            var notes = root.TryGetProperty("notes", out var n) ? (n.GetString() ?? "") : "";

            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(url))
            {
                ClearPending();
                return;
            }

            if (!AppVersion.IsNewer(version))
            {
                ClearPending();
                return;
            }

            lock (Gate)
            {
                _pending = new UpdateService.UpdateInfo(version.Trim(), url.Trim(), notes);
                _promptSuppressed = true;
            }

            RaiseChanged();
        }
        catch
        {
            try { ClearPending(); } catch { }
        }
    }

    /// <summary>记下发现的新版本（自动检查 / 手点检查都会走到）。</summary>
    public static void Remember(UpdateService.UpdateInfo info)
    {
        if (info is null || string.IsNullOrWhiteSpace(info.Version)) return;
        if (!AppVersion.IsNewer(info.Version)) return;

        lock (Gate)
        {
            _pending = info;
        }

        Persist();
        RaiseChanged();
    }

    /// <summary>用户点「稍后更新」：保留设置入口，本次运行不再自动弹窗。</summary>
    public static void Defer(UpdateService.UpdateInfo info)
    {
        Remember(info);
        lock (Gate) { _promptSuppressed = true; }
    }

    /// <summary>这一版是否还要自动弹提示窗（稍后之后为 false）。</summary>
    public static bool ShouldAutoPrompt(UpdateService.UpdateInfo info)
    {
        lock (Gate)
        {
            if (_promptSuppressed &&
                _pending is not null &&
                string.Equals(_pending.Version, info.Version, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static void ClearPending()
    {
        lock (Gate)
        {
            _pending = null;
            _promptSuppressed = false;
        }

        try
        {
            var path = StorePath;
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }

        RaiseChanged();
    }

    /// <summary>
    /// 开始下载并解压；可重复调用同一版本（已在忙则直接返回进行中的任务）。
    /// 成功后启动更新器并正常退出主程序。
    /// </summary>
    public static Task StartInstallAsync(UpdateService.UpdateInfo info, DispatcherQueue? ui = null)
    {
        if (info is null) return Task.CompletedTask;

        lock (Gate)
        {
            if (_job is { IsCompleted: false })
            {
                if (_installing is not null &&
                    string.Equals(_installing.Version, info.Version, StringComparison.OrdinalIgnoreCase))
                {
                    return _job;
                }

                // 正在装别的版本：先取消再开新的
                try { _cts?.Cancel(); } catch { }
            }

            _installing = info;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _job = RunInstallAsync(info, token, ui);
            return _job;
        }
    }

    private static async Task RunInstallAsync(
        UpdateService.UpdateInfo info, CancellationToken token, DispatcherQueue? ui)
    {
        Remember(info);

        void Report(double value, string status)
        {
            try { ProgressChanged?.Invoke(value, status); } catch { }
        }

        try
        {
            Report(0, Loc.T("update.downloading"));

            var progress = new Progress<double>(value =>
            {
                Report(value, Loc.T("update.downloadingPercent", (value * 100).ToString("0")));
            });

            await UpdateService.DownloadAsync(info, progress, token).ConfigureAwait(false);

            Report(-1, Loc.T("update.extracting"));
            await UpdateService.PrepareAsync(token).ConfigureAwait(false);

            Report(1, Loc.T("update.ready"));

            if (!UpdateApplier.StartApply(out var error))
            {
                Report(0, Loc.T("update.prepareFailed", error));
                return;
            }

            ClearPending();

            void Exit()
            {
                try { RequestExitForUpdate?.Invoke(); } catch { }
            }

            if (ui is not null && ui.TryEnqueue(Exit)) return;
            Exit();
        }
        catch (OperationCanceledException)
        {
            Report(0, Loc.T("update.current", AppVersion.Text));
        }
        catch (Exception ex)
        {
            Report(0, Loc.T("update.failed", ex.Message));
        }
        finally
        {
            lock (Gate)
            {
                if (ReferenceEquals(_installing, info))
                {
                    _installing = null;
                    _cts = null;
                    _job = null;
                }
            }

            RaiseChanged();
        }
    }

    private static string StorePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppPaths.FolderName, "pending-update.json");

    private static void Persist()
    {
        try
        {
            UpdateService.UpdateInfo? info;
            lock (Gate) info = _pending;
            if (info is null) return;

            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            var json = JsonSerializer.Serialize(new
            {
                version = info.Version,
                url = info.Url,
                notes = info.Notes,
            });
            File.WriteAllText(StorePath, json);
        }
        catch
        {
        }
    }

    private static void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
