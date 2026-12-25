using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// 一次接口调用的结果。桌面端所有网络调用都走这个形状，
/// 界面只需要看 Ok / Message / Relogin / NeedVerify 四件事。
/// </summary>
public sealed class ApiResult
{
    public bool Ok { get; init; }
    public int Status { get; init; }
    public string Message { get; init; } = "";
    public JsonObject? Body { get; init; }

    /// <summary>服务端明确要求重新登录（令牌失效 / 被踢下线）。</summary>
    public bool Relogin { get; init; }

    /// <summary>邮箱还没验证，需要跳去输验证码。</summary>
    public bool NeedVerify { get; init; }

    /// <summary>网络不通（不是服务端拒绝）。界面可以提示"稍后重试"。</summary>
    public bool Offline { get; init; }

    public static ApiResult Fail(string message, bool offline = false) =>
        new() { Ok = false, Message = message, Offline = offline };
}

/// <summary>
/// 账户与数据接口客户端（/api/v2/*）。
///
/// ★ 令牌怎么流转：access 只活 30 分钟，refresh 活 30 天且**每次刷新都换新的**。
///   本类负责三件事，界面上完全看不到：
///     1) 请求前发现 access 过期 → 先刷新
///     2) 服务端回 401 → 刷新一次再重试（且只重试一次，避免死循环）
///     3) 刷新也失败 → 清掉本地会话并通知界面回登录页
///
/// ★ 刷新是"单飞"的：多个页面同时 401 时只发一次刷新请求，
///   否则 refresh 轮换会互相作废（服务端会判定令牌被重复使用而吊销全部会话）。
///
/// ★ 令牌只放在 Authorization 请求头里，绝不放 URL ——
///   URL 会进访问日志、Referer、崩溃报告，等于把钥匙抄在门牌上。
/// </summary>
public sealed class AuthApi
{
    /// <summary>
    /// 开源演示版不连接任何线上服务器。接口由 <see cref="LocalDemoBackend"/> 在本机处理。
    /// 正式运营版的地址不在这份源码里。
    /// </summary>
    public const string BaseUrl = "";

    private static readonly HttpClient Http = CreateClient();

    private static readonly SemaphoreSlim RefreshGate = new(1, 1);

    /// <summary>当前会话（内存中的那一份）。为空表示未登录。</summary>
    public SessionStore.Session? Session { get; private set; }

    /// <summary>会话发生变化（登录/刷新/退出）。托盘与顶栏靠它更新显示。</summary>
    public event EventHandler? SessionChanged;

    /// <summary>会话被服务端判定失效（被踢下线、改密、令牌过期）。界面据此回登录页。</summary>
    public event EventHandler<string>? SignedOut;

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            // ★ 服务端对 JSON 开了 gzip（班级表动辄几十上百 KB）。
            //   不开这个开关，拿到的是压缩二进制，反序列化会直接炸。
            AutomaticDecompression = DecompressionMethods.All,
        };

        var client = new HttpClient(handler)
        {
            // ★ 90 秒而不是 25 秒：绝大多数接口都是百毫秒级，唯独
            //   「AI 生成班级周报」要让服务端去调大模型，慢的时候十几二十秒很常见。
            //   按 25 秒卡，高峰期就会白白超时（表现为"DeepSeek 暂不可用"，
            //   其实模型那边一切正常）。
            Timeout = TimeSpan.FromSeconds(90),
        };
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("HensieyeQuant/1.0 (Windows)");
        return client;
    }

    public AuthApi()
    {
        Session = SessionStore.Load();

        // 本机缓存按账号隔离：启动时就把当前账号告诉 LocalData，
        // 免得在"还没读到会话"的窗口期读写到别人的缓存目录
        LocalData.Account = Session?.Username ?? "";
    }

    // ============================================================
    //  会话存取
    // ============================================================
    public bool IsSignedIn => Session is not null;

    private void SetSession(SessionStore.Session? session)
    {
        var previous = Session;
        Session = session;

        // ★ 退出登录 → 激活状态当场清掉（2026-10-15，见 Services/Activation 的说明）。
        //   不清的话，从"退出"到"下一次登录答复到达"这段空档里，
        //   界面上还会留着上一个人的"已激活"样子。
        //   ★ 换账号（登录时 session 非空）不在这里清：那条路会紧接着用
        //     登录答复里的 activation 重写一遍（见 ApplySessionBody），
        //     这里清了反而会把刚到手的正确状态抹掉。
        if (session is null)
        {
            Activation.Reset();
        }
        else if (previous is null)
        {
            // ★★ 只在「从未登录 → 已登录」时复验一次（2026-12-03）：
            //    以前每次 SetSession（含刷新令牌）都 OnSignedIn，会连打两次 /license/verify，
            //    日志里成对出现「授权复验未通过」。刷新令牌的响应里已有 activation，
            //    Boot / 登录成功那一次复验足够；轮询会继续盯着。
            Activation.OnSignedIn();
        }

        // ★ 换账号必须同时换本机缓存的目录：
        //   否则新账号离线时会看到上一个人的表，第一次保存还会把它上传到自己名下。
        LocalData.Account = session?.Username ?? "";

        // ★ 存盘失败必须留痕：内存里是新令牌、磁盘上还是旧的 ——
        //   下次启动就会拿着旧令牌去刷新，而服务端只认最新那一份，
        //   表现是"明明刚登录过，重开却要求重新登录"。这种线索事后极难复现，
        //   所以哪怕只是往磁盘写失败，也要在启动日志里留一行。
        if (!SessionStore.Save(session))
        {
            Services.StartupLog.Write("会话存盘失败（本次仍可用，下次启动可能要求重新登录）"
                                      + " 原令牌 " + Fingerprint(previous?.Refresh)
                                      + " 新令牌 " + Fingerprint(session?.Refresh));
        }

        SessionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 「通知服务端作废这条会话」这一截的**硬超时**（见 <see cref="SignOutAsync"/>）。
    /// ★ 5 秒：这只是记账动作，本地凭据在下面第一行就清掉了 —— 对端收不到，
    ///   那条会话也只是等它自然过期，没有任何功能要靠它。
    /// </summary>
    private static readonly TimeSpan SignOutTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 退出登录：先**本地**退登（清凭据 + 通知界面刷新），再尽力通知服务端。
    ///
    /// ★★ 2026-10-15 修（起因：用户报"点「换个账户登录」要等很久"）：
    ///   1) 这一截网络请求**不再共用共享 HttpClient 那 90 秒超时**
    ///      （那个数是给「AI 生成班级周报」留的，见 CreateClient 的说明）——
    ///      注销走 5 秒，超时也只是记一行、照常退出。
    ///   2) 调用方可以"先切界面、后 await 它"：本方法在**第一个 await 之前**
    ///      就已经把本地凭据清干净、并把 SessionChanged 发出去了 ——
    ///      也就是说返回的这个 Task 里只剩"给服务端打招呼"那一截，
    ///      界面没有任何理由等它（见三个调用点的写法）。
    /// </summary>
    public async Task SignOutAsync(bool allDevices = false, CancellationToken ct = default)
    {
        var session = Session;

        // ★ 同步部分到此为止都在第一个 await 之前：调用方拿到的任务里只剩网络那一截
        SetSession(null);

        if (session is null) return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SignOutTimeout);

        try
        {
            if (allDevices)
            {
                await SendAsync(HttpMethod.Post, "/api/v2/auth/logout-all", null,
                    session.Access, timeout.Token).ConfigureAwait(false);
            }
            else
            {
                var body = new JsonObject { ["refresh"] = session.Refresh };
                await SendAsync(HttpMethod.Post, "/api/v2/auth/logout", body,
                    session.Access, timeout.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // 断网 / 超时也照样退出：本地凭据已经清掉了，服务端那条会话会自然过期
        }
    }

    private void HandleSignedOut(string message)
    {
        // ★ 这一行是"为什么被踢回登录页"的唯一线索：记下原因，以及当时手里那份令牌。
        //   服务端 sessions.token_hash 存的就是 refresh 的 sha256，指纹能对上号
        //   （见 Fingerprint 的说明）—— 以后再出现"登录保持太短"，直接看这行即可。
        Services.StartupLog.Write("会话被清除（回登录页）：" + message
                                  + " 令牌 " + Fingerprint(Session?.Refresh));

        SetSession(null);
        SignedOut?.Invoke(this, message);
    }

    /// <summary>
    /// 令牌指纹：sha256 的**前 8 位**。
    /// ★ 只用于日志里对上"是哪一份令牌"：服务端 sessions.token_hash 存的就是
    ///   refresh 的完整 sha256，所以这一小段能对上号；但拿到它推不出令牌本身。
    /// ★★ 任何时候都不要把令牌原文写进日志（日志会被打包发给服务器）。
    /// </summary>
    private static string Fingerprint(string? token)
    {
        try
        {
            if (string.IsNullOrEmpty(token)) return "(无)";

            var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token));
            return Convert.ToHexString(hash)[..8].ToLowerInvariant();
        }
        catch
        {
            return "(算不出)";
        }
    }

    /// <summary>把 unix 秒转成本机可读时间，只用于日志。</summary>
    private static string ExpiryText(long unixSeconds)
    {
        try
        {
            return unixSeconds <= 0
                ? "未知"
                : DateTimeOffset.FromUnixTimeSeconds(unixSeconds)
                    .ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
        catch
        {
            return "未知";
        }
    }

    // ============================================================
    //  底层请求
    // ============================================================
    private static async Task<ApiResult> SendAsync(HttpMethod method, string path,
        JsonObject? body, string? access, CancellationToken ct)
    {
        try
        {
            if (LocalDemoBackend.Enabled)
            {
                return LocalDemoBackend.Handle(method, path, body, access);
            }

            using var request = new HttpRequestMessage(method, BaseUrl + path);

            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }
            if (!string.IsNullOrEmpty(access))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            }
            request.Headers.TryAddWithoutValidation("X-Device-Id", AsciiHeaderValue(SessionStore.DeviceId));
            request.Headers.TryAddWithoutValidation("X-Device-Name", AsciiHeaderValue(SessionStore.DeviceName));

            // ★★ 硬件指纹（2026-10-15 新增，见 Services/HardwareId）：
            //    跟着**每个**请求走，服务器那边靠它做"硬件绑定"的卡口
            //    （见 app/api.py 的 _hardware 与 _require_activated）——
            //    只有登录 / 激活那两处带上是不够的：真正花钱的接口也得能对上。
            //    ★ 纯 ASCII 的 32 位十六进制，不必过 AsciiHeaderValue。
            try { request.Headers.TryAddWithoutValidation("X-Hardware-Id", HardwareId.Value); }
            catch { }

            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            JsonObject? json = null;
            try
            {
                json = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text) as JsonObject;
            }
            catch
            {
                // 服务端理论上永远回 JSON；真回了别的东西（比如网关的 HTML 报错页），
                // 就当解析失败，下面统一按状态码处理。
            }

            var status = (int)response.StatusCode;
            var ok = status >= 200 && status < 300 && BodyOk(json);
            var message = JsonHelp.GetString(json, "message");

            // ★★ 2026-11-27：账号类接口失败时留一条日志。
            //    用户报"忘记口令发验证码 → 验证邮箱暂时不可用，请稍后重试"，
            //    界面上只有服务端那一句原话，日志里连状态码都没有 ——
            //    事后分不清是"发信失败 / 限流冷却 / 网关报错"哪一种。
            //    ★ 只记 /api/v2/auth/**：登录、注册、找回口令这几个低频接口。
            //      班级表保存、活动轮询那些失败太频繁，全记会把日志淹掉。
            //    ★ 只记路径、状态码、服务端 message —— **不记请求体**（里面有口令）。
            if (!ok && path.StartsWith("/api/v2/auth/", StringComparison.Ordinal))
            {
                StartupLog.Write("账号接口失败 " + path + " → " + status
                                 + (message.Length > 0 ? "：" + message : ""));
            }

            return new ApiResult
            {
                Ok = ok,
                Status = status,
                Message = message,
                Body = json,
                Relogin = JsonHelp.GetBool(json, "relogin"),
                NeedVerify = JsonHelp.GetBool(json, "needVerify"),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return ApiResult.Fail("连接超时，请检查网络后重试", offline: true);
        }
        catch (Exception ex)
        {
            return ApiResult.Fail("无法连接服务器：" + ex.Message, offline: true);
        }
    }

    /// <summary>
    /// 把任意字符串转成合法的 HTTP 头值。
    ///
    /// ★ HTTP 头只能是 ASCII：Windows 本机名可能是中文（"王老师的电脑"），
    ///   直接塞进 X-Device-Name 会让 HttpClient 抛
    ///   "Request headers must contain only ASCII characters." ——
    ///   整个请求发不出去，界面就报"无法连接服务器"。
    /// 可见 ASCII 原样保留；其余字符（中文、空格、控制符）按 UTF-8 逐字节
    /// 百分号编码（如"王" → %E7%8E%8B），服务端用 urllib.parse.unquote 还原。
    /// </summary>
    private static string AsciiHeaderValue(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            if (b >= 0x21 && b <= 0x7E) sb.Append((char)b);   // 可见 ASCII：原样
            else sb.Append('%').Append(b.ToString("X2"));      // 其余：%XX
        }
        return sb.ToString();
    }

    /// <summary>服务端约定：成功的响应体里 ok=true。字段缺失时按成功处理。</summary>
    private static bool BodyOk(JsonObject? json) =>
        json is null || !json.ContainsKey("ok") || JsonHelp.GetBool(json, "ok");

    /// <summary>公开接口（注册、登录、找回口令）。</summary>
    public Task<ApiResult> PostPublicAsync(string path, JsonObject body, CancellationToken ct = default)
        => SendAsync(HttpMethod.Post, path, body, null, ct);

    /// <summary>
    /// 公开的 GET（**还没登录**时用）。
    /// ★ 为什么需要它：扫码登录的整条链路都发生在登录之前 ——
    ///   领二维码、问结果，这两步都带不上令牌（见 <see cref="QrCreateAsync"/> / <see cref="QrPollAsync"/>）。
    /// </summary>
    public Task<ApiResult> GetPublicAsync(string path, CancellationToken ct = default)
        => SendAsync(HttpMethod.Get, path, null, null, ct);

    // ============================================================
    //  扫码登录（2026-10 新增）
    // ------------------------------------------------------------
    //  用户在**网页**上先登录 → 点网页顶部的「扫码」→ 扫软件登录页里这个码 →
    //  在网页上点确认 → 软件自己去问结果，拿到会话体就算登录成功。
    //  ★ 桌面端全程不碰口令；轮询要带上签发时给的密钥（服务端只存它的哈希），
    //    所以"别人瞄一眼二维码"换不到会话。
    // ============================================================

    /// <summary>领一张扫码票据（不需要登录 —— 这正是它存在的意义）。</summary>
    public Task<ApiResult> QrCreateAsync(CancellationToken ct = default)
        => PostPublicAsync("/api/v2/auth/qr/create", new JsonObject(), ct);

    /// <summary>问一次结果：等待中 / 已扫 / 被拒 / 过期 / 批准（批准时回来的就是登录响应体）。</summary>
    public Task<ApiResult> QrPollAsync(string qrId, string secret, CancellationToken ct = default)
        => GetPublicAsync("/api/v2/auth/qr/poll?qrId=" + Uri.EscapeDataString(qrId)
                          + "&secret=" + Uri.EscapeDataString(secret), ct);

    /// <summary>
    /// 把一份"登录响应体"接成当前会话 —— 扫码登录成功时用它。
    /// ★ 与口令登录走的是**同一个** <see cref="ApplySessionBody"/>：
    ///   令牌、用户、许可证的落盘方式一模一样，所以后续一切（续期、设备列表、退出登录）都不用区别对待。
    /// </summary>
    internal bool TryApplyLoginBody(JsonObject? body)
    {
        if (body is null) return false;

        try
        {
            ApplySessionBody(body);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 需要登录的接口。
    ///
    /// 顺带把会话状态维护好：过期先刷新；401 再刷新重试一次；
    /// 刷新不成 → 清会话 + 通知界面回登录页。
    /// </summary>
    public async Task<ApiResult> SendAuthorizedAsync(HttpMethod method, string path,
        JsonObject? body = null, CancellationToken ct = default)
    {
        var session = Session;
        if (session is null) return new ApiResult { Ok = false, Status = 401, Relogin = true, Message = "尚未登录" };

        // ★ 判定"登录失效"之前，先确认这次请求用的还是**当前**这一段会话。
        //   退出登录 / 重新登录 / 令牌轮换都会换掉 Session 对象：
        //   旧请求带回来的 401 属于上一段会话的迟到回应，拿它去登出，
        //   会把刚刚登录成功的新会话一并清掉 —— 表现就是
        //   "刚登进去马上又被弹回登录页，怎么都进不去下一个界面"。
        bool StillCurrent() => ReferenceEquals(Session, session);

        if (!session.AccessValid)
        {
            var outcome = await RefreshAsync(ct).ConfigureAwait(false);

            if (outcome == RefreshOutcome.Expired)
            {
                if (StillCurrent()) HandleSignedOut("登录状态已过期，请重新登录");
                return new ApiResult { Ok = false, Status = 401, Relogin = true, Message = "登录状态已过期，请重新登录" };
            }

            if (outcome == RefreshOutcome.Transient)
            {
                // ★ 刷不动只是"这一会儿不行"，会话并没有被判死。
                //   返回一个离线结果让上层照常按"稍后重试"处理 —— **不登出**。
                //   （以前这里会直接把人踢回登录页，是"过一会儿就掉线"的主要来源。）
                return ApiResult.Fail("暂时连不上服务器，稍后会自动重试", offline: true);
            }
        }

        session = Session ?? session;    // 上面那次刷新可能已经换过令牌

        var result = await SendAsync(method, path, body, Session?.Access, ct).ConfigureAwait(false);

        if (result.Status == 401)
        {
            var retry = await RefreshAsync(ct).ConfigureAwait(false);

            if (retry == RefreshOutcome.Expired)
            {
                if (StillCurrent())
                {
                    HandleSignedOut(result.Message.Length > 0 ? result.Message : "登录状态已失效，请重新登录");
                }
                return new ApiResult { Ok = false, Status = 401, Relogin = true, Message = "登录状态已失效，请重新登录" };
            }

            if (retry == RefreshOutcome.Transient)
            {
                // 同样：没刷成不等于会话失效，不登出，交给上层重试
                return ApiResult.Fail("暂时连不上服务器，稍后会自动重试", offline: true);
            }

            session = Session ?? session;
            result = await SendAsync(method, path, body, Session?.Access, ct).ConfigureAwait(false);
        }

        if (!result.Ok && result.Relogin && StillCurrent())
        {
            HandleSignedOut(result.Message.Length > 0 ? result.Message : "登录状态已失效，请重新登录");
        }

        return result;
    }

    public Task<ApiResult> GetAsync(string path, CancellationToken ct = default)
        => SendAuthorizedAsync(HttpMethod.Get, path, null, ct);

    public Task<ApiResult> PostAsync(string path, JsonObject body, CancellationToken ct = default)
        => SendAuthorizedAsync(HttpMethod.Post, path, body, ct);

    /// <summary>
    /// 用**密钥**激活**当前登录的这个账号**（见 app/api.py 的 /license/activate）。
    ///
    /// ★ 为什么必须登录之后才能激活：激活记录是记在账号名下的
    ///   （服务器上 storage/Activition/&lt;账号&gt;.txt），没有账号就没有地方记。
    /// ★ 密钥的校验**全在服务器上**（源码里只存哈希，见 app/activation.py），
    ///   客户端既不知道有哪几把、也无从自己判断对错。
    /// ★ 成功时响应里带着激活状态（activation）与服务器签发的许可（license），
    ///   调用方把它交给 <see cref="Activation.ApplyServerState"/> 记到内存里。
    /// ★ 服务端会限流（同一个账号一小时 12 次）：不挡一下就能敞开了猜。
    /// </summary>
    public Task<ApiResult> ActivateAsync(string key, CancellationToken ct = default)
        => PostAsync("/api/v2/license/activate", new JsonObject
        {
            ["key"] = key,

            // ★ 硬件指纹（2026-10-15）：激活时把这份授权**绑到这台电脑**上。
            //   服务器把它写进许可证的 payload（hw），客户端以后离线也能自己核对
            //   （见 Services/LicenseCache）。
            ["hardware"] = HardwareId.Value,
        }, ct);

    /// <summary>
    /// **定期复验**（见 app/api.py 的 /license/verify）。
    ///
    /// ★ 三个作用：① 服务器上的吊销能传到我们这儿；② 换一份新的许可证回来（滚动）；
    ///   ③ 硬件对不上时当场发现（返回 activated=false + reason=hardware）。
    /// ★ 客户端频率：每次启动 + 每 6 小时（见 Services/Activation 的轮询）。
    /// </summary>
    public Task<ApiResult> VerifyLicenseAsync(CancellationToken ct = default)
        => PostAsync("/api/v2/license/verify", new JsonObject
        {
            ["hardware"] = HardwareId.Value,
        }, ct);

    /// <summary>
    /// **自助解绑**（见 app/api.py 的 /license/unbind）：换电脑时用。
    /// ★ 服务端限流：24 小时最多 3 次 —— 解绑太随意就等于没有硬件绑定。
    /// </summary>
    public Task<ApiResult> UnbindLicenseAsync(CancellationToken ct = default)
        => PostAsync("/api/v2/license/unbind", new JsonObject(), ct);

    // ============================================================
    //  刷新（单飞）
    // ============================================================

    /// <summary>刷新令牌的三种结果。</summary>
    private enum RefreshOutcome
    {
        /// <summary>刷到了新令牌，继续用。</summary>
        Success,

        /// <summary>服务端明确说这段会话没了（401 / relogin）—— 只能重新登录。</summary>
        Expired,

        /// <summary>
        /// 这一轮没刷成，但**不代表会话失效**：断网、超时、5xx、被限流…
        /// ★ 这种情况绝不能把人踢回登录页 —— 保留会话，下次再试就好。
        /// </summary>
        Transient,
    }

    private async Task<RefreshOutcome> RefreshAsync(CancellationToken ct)
    {
        var session = Session;

        // 本地压根没有 refresh 令牌：这不是网络问题，是真没得救了
        if (session is null || session.Refresh.Length == 0)
        {
            Services.StartupLog.Write("会话刷新：本机没有 refresh 令牌"
                                      + "（会话文件丢了 / 被清过 / 换过 Windows 账户），只能重新登录");
            return RefreshOutcome.Expired;
        }

        // ★ 已经在刷的就等它刷完，不要并发发第二次：
        //   服务端每轮刷新都会把旧 refresh 作废，并发刷新必然互相打死。
        await RefreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 别人刚刷过且已经有效 → 直接用
            var current = Session;
            if (current is not null && current.AccessValid
                && !ReferenceEquals(current, session) && current.Refresh != session.Refresh)
            {
                return RefreshOutcome.Success;
            }

            var body = new JsonObject { ["refresh"] = session.Refresh };
            var result = await SendAsync(HttpMethod.Post, "/api/v2/auth/refresh", body, null, ct)
                .ConfigureAwait(false);

            if (result.Ok && result.Body is not null)
            {
                ApplySessionBody(result.Body, session);

                // ★ 换了令牌就记一行：以后排查"登录保持太短"时，能看出刷新这条线
                //   是不是一直在正常跑（每约 30 分钟一行，量很小）。
                Services.StartupLog.Write("会话刷新成功：新令牌 " + Fingerprint(Session?.Refresh)
                                          + "，本机 access 到期 " + ExpiryText(Session?.AccessExpiresAt ?? 0));

                return RefreshOutcome.Success;
            }

            // ★★ 这里以前是"只要不是 Ok 就当会话失效"（`return false`），
            //    于是**一次网络抖动**（断网、超时、5xx、被限流）就会把人踢回登录页，
            //    表现正是"过一会儿又提示登录失效"，而令牌其实还好好的。
            //    现在按"到底是谁的问题"分开处理：

            // ① 断网 / 超时 / 连不上：纯粹是网络，会话本身没事
            if (result.Offline)
            {
                Services.StartupLog.Write("会话刷新：连不上服务器（按暂时处理，不登出）"
                                          + " 令牌 " + Fingerprint(session.Refresh));
                return RefreshOutcome.Transient;
            }

            // ② 服务端明确说"这段会话没了"
            if (result.Status == 401 || result.Relogin)
            {
                Services.StartupLog.Write("会话刷新被服务端拒绝：HTTP " + result.Status
                                          + "，服务端说：" + result.Message
                                          + " 令牌 " + Fingerprint(session.Refresh));
                return RefreshOutcome.Expired;
            }

            // ③ 其余（5xx、429 限流、网关报错页、响应体看不懂）：都是**暂时**的，
            //    拿它当"登录失效"的理由太重了。
            Services.StartupLog.Write("会话刷新暂时失败：HTTP " + result.Status
                                      + "，服务端说：" + result.Message
                                      + "（按暂时处理，不登出） 令牌 " + Fingerprint(session.Refresh));
            return RefreshOutcome.Transient;
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    // ============================================================
    //  把服务端返回的会话体接进本地
    // ============================================================
    private SessionStore.Session ApplySessionBody(JsonObject body, SessionStore.Session? previous = null)
    {
        var session = previous?.Clone() ?? new SessionStore.Session();

        var access = JsonHelp.GetString(body, "access");
        var refresh = JsonHelp.GetString(body, "refresh");
        if (access.Length > 0) session.Access = access;
        if (refresh.Length > 0) session.Refresh = refresh;

        var ttl = JsonHelp.GetLong(body, "accessExpiresIn", 1800);
        session.AccessExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ttl;

        if (JsonHelp.GetObject(body, "user") is { } user)
        {
            session.Username = JsonHelp.GetString(user, "username", session.Username);
            session.DisplayName = JsonHelp.GetString(user, "displayName", session.DisplayName);
            session.Email = JsonHelp.GetString(user, "email", session.Email);
            session.Role = JsonHelp.GetString(user, "role", session.Role);
            session.RoleName = JsonHelp.GetString(user, "roleName", session.RoleName);
        }

        if (JsonHelp.GetObject(body, "license") is { } license)
        {
            session.License = license.DeepClone() as JsonObject;
        }

        // ★ 激活状态（2026-10-15）：服务器说这个账号激活了没。
        //   **一切只走服务器** —— 本机不存这个状态（以前会写进 settings.json，
        //   等于客户端自己说了算），现在只记在内存里，而且只有服务器的答复能改它
        //   （见 Services/Activation 的类注释）。
        //   ★ 登录、刷新令牌、/auth/me 三处都会带回来，所以"在另一台电脑上激活过"
        //     这台机器登录之后也会自动认账。
        Activation.ApplyServerState(JsonHelp.GetObject(body, "activation"));

        SetSession(session);
        return session;
    }

    // ============================================================
    //  具体接口
    // ============================================================
    public Task<ApiResult> RegisterAsync(string username, string email, string password,
        string role = "head", CancellationToken ct = default)
        => PostPublicAsync("/api/v2/auth/register", new JsonObject
        {
            ["username"] = username,
            ["email"] = email,
            ["password"] = password,
            ["role"] = role,
            ["deviceId"] = SessionStore.DeviceId,
            ["deviceName"] = SessionStore.DeviceName,
            ["platform"] = "windows",
        }, ct);

    public async Task<ApiResult> VerifyEmailAsync(string identifier, string code,
        CancellationToken ct = default)
    {
        var result = await PostPublicAsync("/api/v2/auth/verify-email", new JsonObject
        {
            ["identifier"] = identifier,
            ["code"] = code,
            ["deviceId"] = SessionStore.DeviceId,
            ["deviceName"] = SessionStore.DeviceName,
            ["platform"] = "windows",
        }, ct).ConfigureAwait(false);

        if (result.Ok && result.Body is not null) ApplySessionBody(result.Body);
        return result;
    }

    public async Task<ApiResult> LoginAsync(string identifier, string password,
        CancellationToken ct = default)
    {
        var result = await PostPublicAsync("/api/v2/auth/login", new JsonObject
        {
            ["identifier"] = identifier,
            ["password"] = password,
            ["deviceId"] = SessionStore.DeviceId,
            ["deviceName"] = SessionStore.DeviceName,
            ["platform"] = "windows",
        }, ct).ConfigureAwait(false);

        if (result.Ok && result.Body is not null) ApplySessionBody(result.Body);
        return result;
    }

    public Task<ApiResult> ResendCodeAsync(string identifier, string kind = "verify",
        CancellationToken ct = default)
        => PostPublicAsync("/api/v2/auth/resend-code", new JsonObject
        {
            ["identifier"] = identifier,
            ["kind"] = kind,
        }, ct);

    public Task<ApiResult> ForgotPasswordAsync(string identifier, CancellationToken ct = default)
        => PostPublicAsync("/api/v2/auth/password/forgot", new JsonObject
        {
            ["identifier"] = identifier,
        }, ct);

    public Task<ApiResult> ResetPasswordAsync(string identifier, string code, string newPassword,
        CancellationToken ct = default)
        => PostPublicAsync("/api/v2/auth/password/reset", new JsonObject
        {
            ["identifier"] = identifier,
            ["code"] = code,
            ["newPassword"] = newPassword,
        }, ct);

    /// <summary>登录设备列表 / 踢设备。</summary>
    public Task<ApiResult> ListDevicesAsync(CancellationToken ct = default)
        => GetAsync("/api/v2/auth/devices", ct);

    public Task<ApiResult> RevokeDeviceAsync(long sessionId, CancellationToken ct = default)
        => SendAuthorizedAsync(HttpMethod.Delete, "/api/v2/auth/devices/" + sessionId, null, ct);

    /// <summary>主动拉一次账号信息（顺带续许可证）。</summary>
    public Task<ApiResult> MeAsync(CancellationToken ct = default)
        => GetAsync("/api/v2/auth/me", ct);

    // ============================================================
    //  个人中心
    // ============================================================
    /// <summary>拉取完整资料（含头像 dataURL、登录设备）。</summary>
    public Task<ApiResult> GetProfileAsync(CancellationToken ct = default)
        => GetAsync("/api/v2/profile", ct);

    /// <summary>
    /// 更新昵称 / 头像。
    /// 传 null = 这一项不动；头像传 "" = 删除头像（所以不能拿 null 表示"清空"）。
    /// ★ 头像为 dataURL；服务端解码后落到 storage/userdata/&lt;账号&gt;/avatar.*。
    /// </summary>
    public Task<ApiResult> UpdateProfileAsync(string? nickname, string? avatar,
        CancellationToken ct = default)
    {
        var body = new JsonObject();
        if (nickname is not null) body["nickname"] = nickname;
        if (avatar is not null) body["avatar"] = avatar;
        return PostAsync("/api/v2/profile", body, ct);
    }

    public Task<ApiResult> ChangePasswordAsync(string currentPassword, string newPassword,
        CancellationToken ct = default)
        => PostAsync("/api/v2/auth/password/change", new JsonObject
        {
            ["currentPassword"] = currentPassword,
            ["newPassword"] = newPassword,
        }, ct);

    /// <summary>申请更换邮箱：验证码发到**新邮箱**。</summary>
    public Task<ApiResult> RequestEmailChangeAsync(string newEmail, CancellationToken ct = default)
        => PostAsync("/api/v2/auth/email/change", new JsonObject
        {
            ["newEmail"] = newEmail,
        }, ct);

    public Task<ApiResult> ConfirmEmailChangeAsync(string code, CancellationToken ct = default)
        => PostAsync("/api/v2/auth/email/confirm", new JsonObject
        {
            ["code"] = code,
        }, ct);

    public Task<ApiResult> DeleteAccountAsync(string password, CancellationToken ct = default)
        => PostAsync("/api/v2/auth/account/delete", new JsonObject
        {
            ["password"] = password,
            ["confirm"] = "DELETE",
        }, ct);

    /// <summary>
    /// 把服务端返回的 user 合并进本地会话。
    /// 改完昵称/邮箱要立刻在侧栏生效，不能等下次登录。
    /// </summary>
    public void MergeUser(JsonObject? body)
    {
        if (Session is null || JsonHelp.GetObject(body, "user") is not { } user) return;

        var session = Session.Clone();
        session.Username = JsonHelp.GetString(user, "username", session.Username);
        session.DisplayName = JsonHelp.GetString(user, "displayName", session.DisplayName);
        session.Email = JsonHelp.GetString(user, "email", session.Email);
        session.Role = JsonHelp.GetString(user, "role", session.Role);
        session.RoleName = JsonHelp.GetString(user, "roleName", session.RoleName);
        SetSession(session);
    }

    /// <summary>
    /// 本地凭据作废（账号已注销时用）。
    /// 服务端那边账号都没了，再调一次登出接口没有意义，所以只清本地并通知界面。
    /// </summary>
    public void ForgetSession(string message = "账号已注销") => HandleSignedOut(message);

    // ============================================================
    //  班级量化表
    // ============================================================
    /// <summary>读表。服务端还没有这张表时返回 data=null + empty=true。</summary>
    public Task<ApiResult> GetSheetAsync(string className, CancellationToken ct = default)
        => GetAsync("/api/v2/class/sheet?className=" + Uri.EscapeDataString(className ?? ""), ct);

    /// <summary>
    /// 保存整张表。baseRev 是"上次读到的指纹"，服务端据此判断有没有人在别处改过。
    /// data 会被 DeepClone 一份再提交（JsonNode 一个节点只能挂一个父节点）。
    /// </summary>
    public Task<ApiResult> SaveSheetAsync(string className, JsonObject data, string baseRev,
        CancellationToken ct = default)
        => PostAsync("/api/v2/class/sheet", new JsonObject
        {
            ["className"] = className ?? "",
            ["data"] = data?.DeepClone(),
            ["baseRev"] = baseRev ?? "",
            ["deviceId"] = SessionStore.DeviceId,
        }, ct);

    /// <summary>只取指纹（几字节），用来判断"别处有没有改过"。</summary>
    public Task<ApiResult> GetSheetRevAsync(string className, CancellationToken ct = default)
        => GetAsync("/api/v2/class/rev?className=" + Uri.EscapeDataString(className ?? ""), ct);

    // ============================================================
    //  偏好（列序 / 行序 / 当前班级）
    // ============================================================
    public Task<ApiResult> GetPrefsAsync(CancellationToken ct = default)
        => GetAsync("/api/v2/prefs", ct);

    public Task<ApiResult> SavePrefAsync(string key, object? value, CancellationToken ct = default)
        => PostAsync("/api/v2/prefs", new JsonObject
        {
            ["key"] = key,
            ["value"] = ToNode(value),
        }, ct);

    // ============================================================
    //  设置（跟账号走的那几项：主题 / 托盘 / 定时导出）
    // ------------------------------------------------------------
    //  ★ 服务端只认白名单里的键（hy_api.SETTING_KEYS），
    //    开机自启、导出目录这些"本机事实"不在白名单里，传上去也会被丢弃。
    // ============================================================
    /// <summary>拉服务器上的设置。返回体里的 settings 就是那份键值对。</summary>
    public Task<ApiResult> GetSettingsAsync(CancellationToken ct = default)
        => GetAsync("/api/v2/setting/get", ct);

    /// <summary>把设置推上去（只更新传进来的这几个键，不会覆盖别的设备刚改过的项）。</summary>
    public Task<ApiResult> SaveSettingsAsync(JsonObject settings, CancellationToken ct = default)
        => PostAsync("/api/v2/setting/save", new JsonObject
        {
            ["settings"] = settings?.DeepClone(),
        }, ct);

    // ============================================================
    //  惩罚库（老师建、学生抽；2026-11-27 新增）
    // ------------------------------------------------------------
    //  ★ 服务端存在 storage/userdata/<账号>/punish/<id>.json ——
    //    每个惩罚单独一个文件，数量不设上限；同一个账号两端口径一致。
    //  ★ 客户端只发数据，路径全在服务器上拼（与 settings / chat 同一套）。
    // ============================================================
    /// <summary>拉整个惩罚库。返回体里的 items 是惩罚数组。</summary>
    public Task<ApiResult> GetPunishItemsAsync(CancellationToken ct = default)
        => GetAsync("/api/v2/punish/list", ct);

    /// <summary>新增或覆盖一条惩罚（带 id 就是覆盖）。body：{"item": {...}}。</summary>
    public Task<ApiResult> SavePunishItemAsync(JsonObject item, CancellationToken ct = default)
        => PostAsync("/api/v2/punish/save", new JsonObject
        {
            ["item"] = item?.DeepClone(),
        }, ct);

    /// <summary>删掉一条惩罚。body：{"id": "..."}。</summary>
    public Task<ApiResult> DeletePunishItemAsync(string id, CancellationToken ct = default)
        => PostAsync("/api/v2/punish/delete", new JsonObject
        {
            ["id"] = id ?? "",
        }, ct);

    // ============================================================
    //  缘由记录（一次"加减分 + 缘由"）
    // ------------------------------------------------------------
    //  ★ 服务端会同时落两份：账户库里一行 + Data/excuse/<昵称>/
    //    下一条 txt（文件名是 时间_姓名_学号）。老师端与学生端读的是同一份。
    // ============================================================
    /// <summary>记一条缘由。body：className / studentId / studentNo / studentName /
    /// reason / actor(head|student) / changes[{key,label,delta}]。</summary>
    public Task<ApiResult> LogReasonAsync(JsonObject body, CancellationToken ct = default)
        => PostAsync("/api/v2/reason/log", body, ct);

    // ============================================================
    //  软件内反馈
    // ------------------------------------------------------------
    //  ★ 服务端把它存到 storage/feedback/softfeedback/ 下，
    //    文件名是 FBOS + 当天日期（同一天的多条追加在同一个文件里）。
    //  ★ body：detail（必填）/ contact（可选）/ version / os / device。
    //    后面三个由客户端自动带上 —— 报问题的人不会顺手写"我用的哪版、什么系统"，
    //    而排查时最先要看的恰恰是它们。
    // ============================================================
    public Task<ApiResult> SubmitFeedbackAsync(JsonObject body, CancellationToken ct = default)
        => PostAsync("/api/v2/feedback/soft", body, ct);

    /// <summary>读缘由记录（新的在前）。beforeId 传 0 表示从头开始。</summary>
    public Task<ApiResult> ListReasonsAsync(string className, int limit = 200, long beforeId = 0,
        CancellationToken ct = default)
        => GetAsync("/api/v2/reason/list?className=" + Uri.EscapeDataString(className ?? "")
                   + "&limit=" + limit + "&beforeId=" + beforeId, ct);

    // ============================================================
    //  每日总结
    // ============================================================
    /// <summary>生成今天的总结（当前总分 + 当天净变化，正分在左负分在右）。</summary>
    public Task<ApiResult> DailySummaryAsync(string className, CancellationToken ct = default)
        => GetAsync("/api/v2/daily/summary?className=" + Uri.EscapeDataString(className ?? ""), ct);

    /// <summary>把任意 .NET 值转成 JSON 节点（List&lt;string&gt; / List&lt;long&gt; 等都能处理）。</summary>
    private static JsonNode? ToNode(object? value)
    {
        if (value is null) return null;
        if (value is JsonNode node) return node.DeepClone();
        try
        {
            return JsonSerializer.SerializeToNode(value);
        }
        catch
        {
            return JsonValue.Create(value.ToString());
        }
    }
}
