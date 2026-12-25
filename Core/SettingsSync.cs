using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HensieyeQuant.Models;
using HensieyeQuant.Services;

namespace HensieyeQuant.Core;

/// <summary>
/// 设置的"服务器那一份"。
///
/// 服务器上：Data/usersetting/&lt;用户名&gt;/settings.json
///     · 用户名 = 昵称（没设昵称就是账号名）—— 和 userdata / excuse / userdaily 同一套规则
///     · 老师端与学生端用的是同一个账号，所以读写的都是这一份，天然互通
///
/// 三条规则：
///   ① 登录（或换账号）后拉一次：服务器上的覆盖本机（本机仍留一份缓存，断网照常用）
///   ② 本机任何设置改动 → 攒 1.5 秒再推一次（一次改好几个开关也只推一次；
///      服务器只有 1 核，别让每拨一下开关都发一个请求）
///   ③ 退出登录前把还没推的推上去（不然"刚改完就退出"会丢）
///
/// ★ 只推"能跟着账号走"的键（AppSettings.PortableSnapshot）：
///   开机自启、导出目标文件夹、上次导出时间跟这台电脑绑死，留在本机。
/// </summary>
public sealed class SettingsSync : IDisposable
{
    private readonly AuthApi _api;
    private readonly AppSettings _settings;

    /// <summary>改动攒多久再推（够短：一眼看不到延迟；够长：连点开关只发一次请求）。</summary>
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(1500);

    private readonly SemaphoreSlim _gate = new(1, 1);

    private Timer? _timer;
    private bool _dirty;
    private bool _disposed;

    public SettingsSync(AuthApi api, AppSettings settings)
    {
        _api = api;
        _settings = settings;
        _settings.Saved += OnLocalSaved;
    }

    /// <summary>设置变更事件（App 里用它重新套用主题等）。</summary>
    public event EventHandler? Changed;

    // ============================================================
    //  拉取
    // ============================================================
    /// <summary>
    /// 登录后调用：把服务器上的设置拉到本机。
    /// ★ 拉不到（断网 / 没登录）就静默跳过 —— 本机那份照旧可用，不能让设置拖住登录。
    /// </summary>
    public async Task PullAsync()
    {
        if (!_api.IsSignedIn) return;

        try
        {
            var result = await _api.GetSettingsAsync().ConfigureAwait(true);
            if (!result.Ok || result.Body is null) return;

            var settings = result.Body["settings"] as JsonObject;
            if (settings is null || settings.Count == 0) return;   // 服务器上还没存过：以本机为准

            if (_settings.ApplyRemote(settings)) Changed?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // 网络不通之类：不影响使用
        }
    }

    // ============================================================
    //  推送
    // ============================================================
    private void OnLocalSaved(object? sender, EventArgs e)
    {
        if (_disposed) return;

        // 没登录就没有"服务器那一份"可言（本机照旧存好了）
        if (!_api.IsSignedIn) return;

        _dirty = true;

        // 重新计时：连续改动只在停下来之后推一次
        _timer ??= new Timer(_ => _ = FlushAsync(), null, Timeout.Infinite, Timeout.Infinite);
        try { _timer.Change(Debounce, Timeout.InfiniteTimeSpan); } catch { }
    }

    /// <summary>
    /// 立刻把本机设置推上去（去抖到期时自动调用；退出登录前也手动调一次）。
    /// 没有改动就什么都不做。
    /// </summary>
    public async Task FlushAsync()
    {
        if (!_dirty || _disposed || !_api.IsSignedIn) return;

        // 同一时刻只允许一次推送（去抖到期 + 退出登录可能同时触发）
        if (!await _gate.WaitAsync(0).ConfigureAwait(true)) return;
        try
        {
            _dirty = false;

            var result = await _api.SaveSettingsAsync(_settings.PortableSnapshot()).ConfigureAwait(true);
            if (!result.Ok)
            {
                // 推失败（多半是断网）：标回脏，下次改动或下次退出时再试
                _dirty = true;
            }
        }
        catch
        {
            _dirty = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _settings.Saved -= OnLocalSaved;
        try { _timer?.Dispose(); } catch { }
        _timer = null;
    }
}
