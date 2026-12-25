using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using Microsoft.UI.Dispatching;

namespace HensieyeQuant.Services;

/// <summary>提示的严重程度（由界面翻译成 InfoBar 那三档）。</summary>
internal enum NoticeKind
{
    Success,
    Warning,
    Error,
}

/// <summary>
/// 页面对"共享表"要提供的几件东西。
///
/// ★ 只有量化表页（<c>ClassQuantPage</c>）会实现它 —— 它是目前唯一知道
///   "眼睛看到的行/列顺序"和"该往哪儿弹提示"的那一个（见 <see cref="SheetSession"/>）。
/// ★ 没注册宿主（比如用户停在首页、量化表页还没建出来）时：
///   读取、加分、保存**全都照常**，只是没人接这几件"视图上的事"而已。
/// </summary>
internal interface ISheetHost
{
    /// <summary>眼睛看到的行顺序（学生 id）。保存时顺带写回偏好，等价网页端 saveRowOrder()。</summary>
    List<long> RowOrder { get; }

    /// <summary>"行顺序变了"（页面自己记着，见 ClassQuantPage.PersistOrderAsync）。</summary>
    void SetRowOrder(List<long> ids);

    /// <summary>列顺序（冲突合并之后重新套用用）。</summary>
    List<string> ColumnOrder { get; }

    /// <summary>整份表换了 → 页面重画 + 刷新汇总。</summary>
    void SheetReplaced();

    /// <summary>给用户的提示（网络不可用 / 服务端拒绝……）。</summary>
    void Notice(NoticeKind kind, string message);

    /// <summary>把行顺序等"视图偏好"写回账号（页面自己的事）。</summary>
    Task PersistOrderAsync();
}

/// <summary>
/// **当前这张班级表**的唯一持有者与唯一写入者。
///
/// ★★ 为什么要有它（2026-10 重构，用户要求"任何界面都能记分"）：
///   同一张表有好几处要用：
///     · 量化表页（<c>ClassQuantPage</c>）—— 原来只有它会写；
///     · 首页右侧那块只读数据（<c>StudentHubPage</c> → <c>HubDataTable</c>）；
///     · 桌面悬浮栏展开后的只读表（<c>HubDockWindow</c> → <c>HubDataTable</c>）；
///     · （计划中）悬浮栏里那第三条「记分」。
///   改造前各画各的、各自去服务器读一份 —— 谁都不是"最新那版"；
///   而且一旦有两处会写，两边各持一份内存副本，后存的那份会把先存的改动**整份覆盖**（丢分）。
///
/// ★ 现在的分工（**一处持有、一处写入、多处引用**）：
///   · 持有：<see cref="Sheet"/> / <see cref="ClassName"/> / <see cref="Rev"/> 都只有这一份；
///   · 写入：保存、防抖、冲突合并、待重放的加减分（pendingSteps）全在这里；
///   · 视图：谁要画这张表就订阅 <see cref="Changed"/>；量化表页额外实现 <see cref="ISheetHost"/>，
///     把"行/列顺序、重画、提示"这几件视图上的事接过去。
///   ★ 于是：**任何界面**改完分只要 <see cref="MarkDirty"/> 一下，
///     落盘这件事就是同一套逻辑（不会再出现"两个写入者互相覆盖"）。
/// </summary>
internal static class SheetSession
{
    // ============================================================
    //  当前这一份（读侧）
    // ============================================================

    /// <summary>
    /// 当前这份表（null = 还没读到过）。
    /// ★ 谁也不许把它记在字段里长期持有 —— 一律现读这里。
    /// </summary>
    /// <summary>
    /// 「防误触」锁 —— **全局**的（2026-10 按用户要求）。
    ///
    /// ★★ 为什么放在这里（而不是记分面板里）：用户要求"计分面板锁上之后，
    ///    软件里的表格也一起锁"。面板只是**一个**记分入口，表格里那些 ± 是另一个 ——
    ///    锁住在面板里，表格根本看不见它，就会出现"面板显示已锁、表格照样能加减分"。
    ///    放在"这一份表"的唯一持有者手里，所有入口读到的都是同一个开关。
    /// ★ 生效点只有一个：<see cref="ScoreWriter.Step"/>（所有记分路径的唯一入口）——
    ///   在那里拦一下谁也绕不过去；界面上的按钮灰不灰只是体验，不是防线。
    /// ★ 只在内存里、不落盘：这是"这台机器这会儿别乱动"的现场状态，
    ///   重启后重新判断即可，没必要跟着账号同步到别的机器上去。
    /// </summary>
    public static bool Locked { get; set; }

    public static QuantSheet? Sheet { get; internal set; }

    /// <summary>这份数据属于哪个班（换班时界面据此判断要不要重画）。</summary>
    public static string ClassName { get; internal set; } = ClassSheetStore.DefaultClassName;

    /// <summary>读 / 存时用的服务端指纹（冲突判定用）。</summary>
    public static string Rev { get; internal set; } = "";

    /// <summary>
    /// 表换了新的一版（重新读到 / 冲突合并后 / 换班）。
    /// ★ 所有画着这张表的地方都订阅它，各自重画一遍 —— 这样"页面里刚加的分"
    ///   在首页那块、悬浮栏那块**立刻**就是同一个数。
    /// </summary>
    public static event Action? Changed;

    /// <summary>换版次数（给需要判断"是不是同一份对象"的地方用）。</summary>
    public static int Version { get; private set; }

    // ============================================================
    //  写侧状态（原来散在 ClassQuantPage 里，现在只有这一份）
    // ============================================================

    /// <summary>这张表的读写通道（登录账号决定它存到谁名下的服务器上）。</summary>
    public static ClassSheetStore? Store { get; internal set; }

    /// <summary>有还没落盘的改动。★ 30 秒的自动保存与"切页面前的补一次保存"看它。</summary>
    public static bool Dirty { get; internal set; }

    /// <summary>
    /// 「缘由窗口」打开期间挂起保存：窗口里的改动先只留在内存里 ——
    /// 点「保存」才真的排队上传，点「取消」连内存一起还原。
    /// ★ 为什么必须挂起：保存是 400ms 防抖的，窗口里刚改一下就已经传上去了 ——
    ///   那样「取消」根本没有可撤销的余地（服务器早收到改动了）。
    /// </summary>
    public static bool DeferSave { get; private set; }

    /// <summary>上一次真正写进账号的那份内容的签名（内容没变就不重复发请求）。</summary>
    public static string LastSavedSignature { get; internal set; } = "";

    /// <summary>
    /// "还没落到服务器上"的每一次加减分（学生 id / 列 / 增减量）。
    /// ★ 为什么要记：一表两用之后，学生点「＋」的同时班主任可能也在改这张表。
    ///   提交时若撞上服务端的新版本，就把这些加减分重新叠到服务端那一版上再存一次，
    ///   双方的改动都不丢 —— 冲突时自动合并，不再弹"保留哪一份"（见 MergeConflictAsync）。
    /// </summary>
    public static List<(long StudentId, string Key, double Delta)> PendingSteps { get; } = new();

    /// <summary>
    /// 改动计数：每 MarkDirty 一次就 +1。
    /// ★ FlushAsync 靠它判断"保存期间（await 网络那段时间）有没有又改过"——
    ///   若期间来了新改动，结束时不能把 Dirty 抹成 false，否则那几下加分会被
    ///   下一次 `if (!force && !Dirty) return` 跳过，一直拖到页面卸载才补上（丢分）。
    /// </summary>
    private static long _changeStamp;

    /// <summary>打开缘由窗口前"本来就有未落盘的改动"（取消时要还原成它）。</summary>
    private static bool _dirtyBeforeDefer;

    /// <summary>离线提示只说一次，避免每次自动保存都弹。</summary>
    private static bool _offlineHintShown;

    /// <summary>服务端拒绝的提示同理：说一次就够。</summary>
    private static bool _saveErrorShown;

    private static ISheetHost? _host;
    private static DispatcherQueue? _queue;
    private static DispatcherQueueTimer? _saveTimer;
    private static DispatcherQueueTimer? _autoSaveTimer;

    // ============================================================
    //  装配：账号通道 + 定时器 + 宿主页面
    // ============================================================

    /// <summary>
    /// 接上账号通道并启动两个保存定时器（量化表页 OnLoaded 时调；重复调无害）。
    /// ★ 定时器必须由**界面线程**造（DispatcherQueueTimer 的规矩），所以队列从调用方传进来。
    /// </summary>
    public static void Attach(AuthApi? api, DispatcherQueue queue)
    {
        try
        {
            // 每次上页面时重造一个通道（与改造前 ClassQuantPage.LoadAsync 的行为一致：
            // 账号可能已经换了，通道要跟着换）
            if (api is not null) Store = new ClassSheetStore(api);
            _queue = queue ?? _queue;

            if (_queue is null) return;

            if (_saveTimer is null)
            {
                // 400ms 防抖：连着一列一列地敲数字，只在停下来之后传一次
                _saveTimer = _queue.CreateTimer();
                _saveTimer.Interval = TimeSpan.FromMilliseconds(400);
                _saveTimer.IsRepeating = false;
                _saveTimer.Tick += (_, _) => _ = FlushAsync();
            }

            if (_autoSaveTimer is null)
            {
                // 兜底：断网重连、或某次保存失败之后，靠它自己再试 —— 用户不用管
                _autoSaveTimer = _queue.CreateTimer();
                _autoSaveTimer.Interval = TimeSpan.FromSeconds(30);
                _autoSaveTimer.IsRepeating = true;
                _autoSaveTimer.Tick += (_, _) => _ = FlushAsync();
                _autoSaveTimer.Start();
            }
        }
        catch
        {
            // 装不上定时器最多是"不自动重试"，功能本身不受影响
        }
    }

    /// <summary>量化表页把自己挂进来（它负责重画与提示，见 <see cref="ISheetHost"/>）。</summary>
    public static void RegisterHost(ISheetHost? host) => _host = host;

    /// <summary>页面卸载时停掉两个保存定时器（页面切走前会先 <see cref="FlushAsync"/> 一次）。</summary>
    public static void StopTimers()
    {
        try
        {
            _saveTimer?.Stop();
            _autoSaveTimer?.Stop();
        }
        catch
        {
        }
    }

    // ============================================================
    //  换版
    // ============================================================

    /// <summary>
    /// 把传进来的这一份当成"当前版本"（读表成功后 / 冲突合并后 / 换班时调）。
    /// ★ 这是**唯一的换版入口**：换完立刻广播 <see cref="Changed"/>。
    /// </summary>
    public static void Adopt(QuantSheet? sheet, string className, string rev)
    {
        Sheet = sheet;
        Rev = rev ?? "";

        if (!string.IsNullOrWhiteSpace(className)) ClassName = className;

        Version++;
        NotifyChanged();
    }

    /// <summary>只广播"重画"（数据没换对象、只是内容改了，比如刚加了一分）。</summary>
    public static void NotifyChanged()
    {
        try { Changed?.Invoke(); } catch { /* 谁画崩了都不该影响别人 */ }
    }

    /// <summary>把当前这份清掉（切账号 / 退出登录）。</summary>
    public static void Clear()
    {
        Sheet = null;
        Rev = "";
        ClassName = ClassSheetStore.DefaultClassName;
        Dirty = false;
        DeferSave = false;
        PendingSteps.Clear();
        LastSavedSignature = "";
        Version++;
        NotifyChanged();
    }

    /// <summary>
    /// 从服务器读一次表（**只读侧**用的入口：首页那块、悬浮栏那块）。
    /// 返回 true = 读到了（可能还没有学生），false = 没读到（断网 / 报错）。
    ///
    /// ★ 断网 / 服务器报错一律当"没读到"：这几处要显示的是服务器上的实时数据，
    ///   不拿本机缓存充数（服务器是唯一数据源）。
    /// ★ 读到之后交 <see cref="Adopt"/> 广播，各处自己重画 —— 包括量化表页。
    /// </summary>
    public static async Task<bool> ReloadAsync(AuthApi? api)
    {
        try
        {
            if (api is null) return false;

            var store = new ClassSheetStore(api);
            var prefs = await store.LoadPreferencesAsync();
            var className = await store.ResolveClassNameAsync(prefs);
            var loaded = await store.LoadSheetAsync(className);

            if (loaded.Offline || loaded.Error.Length > 0) return false;

            var sheet = loaded.Sheet;
            if (sheet is not null && sheet.Students.Count > 0)
            {
                // ★ 总分与名次在这里重算一遍：这一屏要显示"最终数据"，
                //   不能假定服务器上那份的总分就是最新的（别处刚改过分，那一行可能还没重算）。
                ClassQuant.RecalculateAndSort(sheet.Students, sheet.Columns);
            }

            Adopt(sheet, className, loaded.Rev);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ============================================================
    //  写侧：标记改动 / 待重放 / 挂起
    // ============================================================

    /// <summary>记下一次还没落地的加减分（只保留最近 500 次）。</summary>
    public static void AddPendingStep(long studentId, string key, double delta)
    {
        PendingSteps.Add((studentId, key, delta));
        if (PendingSteps.Count > 500) PendingSteps.RemoveRange(0, PendingSteps.Count - 500);
    }

    /// <summary>
    /// 有改动了：安排一次防抖保存。
    /// ★ **任何界面**改完这张表都该调这里（页面、将来的悬浮栏记分条一视同仁）。
    /// </summary>
    public static void MarkDirty()
    {
        Dirty = true;
        _changeStamp++;   // 记录"又改了一次"，供 FlushAsync 判断保存期间有没有新改动

        // 缘由窗口开着的时候先按住：窗口里点「取消」要能把改动整份撤掉，
        // 那就不能让 400ms 的防抖保存抢在前面把改动传上去。
        if (DeferSave) return;

        try
        {
            _saveTimer?.Stop();
            _saveTimer?.Start();
        }
        catch
        {
        }
    }

    /// <summary>打开缘由窗口：按住保存，并记下"本来是否就有未落盘的改动"。</summary>
    public static void BeginDefer()
    {
        _dirtyBeforeDefer = Dirty;
        DeferSave = true;

        // 连已经排上队的那次保存也先按住
        try { _saveTimer?.Stop(); } catch { }
    }

    /// <summary>
    /// 关掉缘由窗口。
    /// </summary>
    /// <param name="commit">
    /// true = 点了「保存」，这一窗的改动照常排队上传；
    /// false = 点了「取消」，回到打开前的"有没有未落盘改动"，那一窗等于没发生过。
    /// </param>
    public static void EndDefer(bool commit)
    {
        DeferSave = false;

        if (commit)
        {
            MarkDirty();
            return;
        }

        Dirty = _dirtyBeforeDefer;
        if (Dirty)
        {
            // 打开前就排着队的那次保存，接着排
            try { _saveTimer?.Start(); } catch { }
        }
    }

    // ============================================================
    //  保存
    // ============================================================

    /// <summary>
    /// 把改动写回账号。**这一段原来整段住在 ClassQuantPage 里**（2026-10 搬到这里），
    /// 逻辑一字未改 —— 只是"视图上的事"改成问 <see cref="ISheetHost"/> 要。
    /// </summary>
    public static async Task FlushAsync(bool force = false)
    {
        if (Store is null || Sheet is null) return;

        // 缘由窗口开着的时候一律不落盘（30 秒的自动保存也会走到这儿）：
        // 那一窗的改动还没点「保存」，先传上去会让「取消」失去意义。
        if (DeferSave) return;

        // 行顺序也要跟着存，等价于网页端的 saveRowOrder()
        var ids = Sheet.StudentIds();

        if (_host is not null && !ids.SequenceEqual(_host.RowOrder))
        {
            _host.SetRowOrder(ids);
            Dirty = true;
        }

        if (!force && !Dirty) return;

        // 记下这次保存开始时的改动计数：await 网络期间若又改过，结束时保持 dirty
        var stamp = _changeStamp;

        // 这次没能写进账号里（网络不通）就保持 dirty，让下一次自动保存接着试
        var stillPending = false;

        try
        {
            // ★ 签名必须覆盖"会被写进数据的**全部内容**"，不能只覆盖结构。
            //
            //   以前这里是：Students.Count + "|" + Columns.Count + "|" + ids
            //   于是"把某个分数从 5 改成 8"根本不改变签名 → 保存被整个跳过。
            //   后果是这些改动只活在内存里，重开程序就没了 —— 是**数据丢失**。
            //
            //   现在直接拿"即将写入的 payload"本身做签名：任何一个数值变了签名就变。
            var payload = Sheet.ToPayload();
            var signature = payload.ToJsonString();

            if (signature != LastSavedSignature || force)
            {
                var saved = await Store.SaveSheetAsync(Sheet, Rev);

                if (saved.Ok)
                {
                    Rev = saved.Rev;
                    LastSavedSignature = signature;
                    _offlineHintShown = false;

                    // 整张表（含刚才那些加减分）已经落到服务器上了，待重放的记录可以清空
                    PendingSteps.Clear();

                    if (AppState.Current.Panel != PanelMode.Student)
                        ExperimentRetentionStats.Current.RecordCloudSaveDay();
                }
                else if (saved.Conflict)
                {
                    // ★ 统一以服务器为准，不弹"保留哪一份"：
                    //   把本机这次还没落地的改动叠到服务端最新版上再存一次，双方都不丢。
                    stillPending = !await MergeConflictAsync(saved);
                }
                else if (saved.Deferred)
                {
                    // 网络不可用：改动已经写进本机缓存（SaveSheetAsync 先写本机再发请求），
                    // 这里保持 dirty，让下一次自动保存接着试
                    stillPending = true;
                    if (!_offlineHintShown)
                    {
                        _offlineHintShown = true;
                        _saveErrorShown = false;

                        // ★ 没有宿主页面（用户停在首页 / 悬浮栏那边）时不弹：
                        //   改动已经在本机了，联网后照样会写上去，没必要凭空冒一个提示。
                        _host?.Notice(NoticeKind.Warning,
                            "网络暂时不可用，改动已保存在本机，联网后会自动写入。");
                    }
                }
                else
                {
                    // ★ 服务端明确拒绝（不是网络问题）：必须让人看见。
                    //   说成"网络不可用"会让用户以为等联网就好了，其实服务器根本没收到。
                    stillPending = true;
                    if (!_saveErrorShown)
                    {
                        _saveErrorShown = true;
                        _offlineHintShown = false;
                        _host?.Notice(NoticeKind.Error, "保存失败：" + saved.Message);
                    }
                }
            }

            if (_host is not null)
            {
                try { await _host.PersistOrderAsync(); } catch { }
            }

            // ★ 保存期间（await 网络那段时间）若又改了分（_changeStamp 变了），
            //   不能把 Dirty 抹成 false —— 否则那几下会被下一次的 dirty 判断跳过、丢分。
            Dirty = stillPending || _changeStamp != stamp;
        }
        catch
        {
            // 失败保留 dirty，等下一次自动保存重试
        }
    }

    /// <summary>
    /// 服务器上那张表比本机新（两边都在改）时的**自动合并**。
    ///
    /// ★ 不再弹"保留哪一份"：服务器是唯一事实来源，本机没落地的改动叠上去再存。
    ///
    ///   老师端 / 学生端一视同仁。能精确重放的只有"加减分"（用 <see cref="PendingSteps"/>
    ///   里记录的净变化量叠到服务端最新版上）；其它改动（写缘由、改评价、加列、
    ///   删学生…）没有可回放的最小单元，冲突时以服务器为准 ——
    ///   这正符合"统一使用服务器里的表格"。
    /// </summary>
    private static async Task<bool> MergeConflictAsync(ClassSheetStore.SaveResult conflict)
    {
        if (Sheet is null || Store is null) return false;

        var server = conflict.ServerSheet;
        if (server is null)
        {
            // 服务端没把最新版带回来：退一步，直接以它为准重读一次
            var loaded = await Store.LoadSheetAsync(ClassName);
            if (loaded.Sheet is null) return false;
            server = loaded.Sheet;
            Rev = loaded.Rev;
        }
        else
        {
            Rev = conflict.Rev;
        }

        // 把"这台电脑上还没落地"的加减分，叠到服务端最新版上
        foreach (var (studentId, key, delta) in PendingSteps)
        {
            foreach (var student in server.Students)
            {
                if (QuantSheet.AsLong(student["id"]) != studentId) continue;

                // 只改分数本身：姓名、缘由、评价、列结构等一律以服务端为准
                if (Views.ClassQuantPage.TryStepValue(student[key], delta, out var next) && next is not null)
                {
                    student[key] = next;
                }
                break;
            }
        }

        Sheet = server;
        if (_host is not null)
        {
            server.ApplyColumnOrder(_host.ColumnOrder);
            server.ApplyRowOrder(_host.RowOrder);
        }

        ClassQuant.RecalcAll(server.Students, server.Columns);

        // 清掉签名，保证下面这次保存一定会真的发出去
        LastSavedSignature = "";
        _host?.SheetReplaced();

        var merged = await Store.SaveSheetAsync(Sheet, Rev);
        if (merged.Ok)
        {
            Rev = merged.Rev;
            PendingSteps.Clear();
            LastSavedSignature = Sheet.ToPayload().ToJsonString();
            _host?.SheetReplaced();
        }
        // 合并后仍冲突 / 断网：返回 false，让调用方（FlushAsync）保持 dirty，下一次自动保存再来一轮
        return merged.Ok;
    }
}
