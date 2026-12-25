using System.Collections.Generic;
using HensieyeQuant.Services;

namespace HensieyeQuant.Core;

/// <summary>
/// 全应用唯一的可变状态。
///
/// ★ 桌面端的账号与班级表都在服务器上（每个账号一份自己的表），
///   本机只保留两样东西：
///     · DPAPI 加密过的登录令牌（见 SessionStore）
///     · 断网时用的数据缓存（见 LocalData，联网后以服务器为准）
///   没有服务器就登录不了；登录过之后断网仍可查看与编辑，
///   改动会在恢复连接时提交。
/// </summary>
/// <summary>
/// 登录后进入哪个面板。
///
/// ★ 两个面板共用同一个账号、同一张表、同一份服务器数据（一表两用），
///   区别只在"界面上露出多少功能"：
///     · 班主任面板：完整功能（增删学生与考核项、写缘由评价、导出 Excel…）
///     · 学生面板：只有表格与加减分，侧栏只有设置
///   所以它不是一个权限系统 —— 谁能做什么，仍然由服务器上的账号决定。
/// </summary>
public enum PanelMode
{
    /// <summary>班主任管理面板（完整功能）</summary>
    Head,

    /// <summary>学生管理面板（只有表格与加减分）</summary>
    Student,
}

public sealed class AppState
{
    public static AppState Current { get; } = new();

    public AppSettings Settings { get; private set; }

    /// <summary>
    /// 账户客户端：登录 / 注册 / 令牌刷新，以及所有需要登录的接口调用。
    /// 令牌由它保管（内存里一份、DPAPI 加密后磁盘上一份）。
    /// </summary>
    public AuthApi Auth { get; private set; }

    /// <summary>是否已登录。未登录时除了账号窗口，任何页面都不该打开。</summary>
    public bool IsSignedIn => Auth.IsSignedIn;

    /// <summary>
    /// 当前身份（null = 还没选，登录后先出两张卡片）。
    ///
    /// ★ 会记住：选过一次就写进本机设置（settings.json 的 panel），
    ///   以后打开软件直接进那端，不再每次都问一遍。
    /// ★ 想换身份：设置页里的「切换身份」（见 MainWindow.SwitchPanel）。
    /// </summary>
    public PanelMode? Panel { get; set; }

    /// <summary>身份 → 存进配置文件的那几个字；null（没选过）= 空串。</summary>
    public static string TextOf(PanelMode? mode) => mode switch
    {
        PanelMode.Head => "head",
        PanelMode.Student => "student",
        _ => "",
    };

    /// <summary>配置文件里的字 → 身份；认不出来（空串 / 被人改坏）= "没选过"。</summary>
    public static PanelMode? PanelFromText(string? text) => (text ?? "").Trim().ToLowerInvariant() switch
    {
        "head" => PanelMode.Head,
        "student" => PanelMode.Student,
        _ => null,
    };

    /// <summary>当前登录账号（未登录为空）。</summary>
    public SessionStore.Session? User => Auth.Session;

    /// <summary>表格定时自动导出。设置页与托盘菜单共用同一个实例。</summary>
    public AutoExporter Exporter { get; private set; }

    /// <summary>
    /// 消息中心：学生端侧栏的「消息」列表 + 缩到托盘时的右下角通知。
    /// 轮询用的定时器在外壳（MainWindow）手里，这里只负责数据。
    /// </summary>
    public MessageCenter Messages { get; private set; }

    /// <summary>
    /// 每日总结：11:20 的"今日总结"播报 + Data/userdaily/ 存档。
    /// </summary>
    public DailyStore Daily { get; private set; }

    /// <summary>
    /// 实时加减分流水：每次加分/减分立刻记一条（谁、何时、哪个考核项、加减多少），
    /// 上传到服务器 storage/record/&lt;账号&gt;.txt —— 一个账号一个文件、只追加。
    /// ★ 断网时先落在本机队列里，联网后自动补传（见 ScoreRecorder）。
    /// </summary>
    public ScoreRecorder ScoreLog { get; private set; }

    /// <summary>
    /// 学生端操作通知的**上报器**（学生端用）：学生在表格上做的每一次操作
    /// 都记一条，传给服务器 storage/activity/&lt;账号&gt;.txt，好让老师端马上知道。
    /// ★ 只在学生面板里记（老师自己操作不需要通知自己）。
    /// ★ 断网时先落在本机队列，联网后自动补传（见 ActivityRecorder）。
    /// ★ 和上面那条加减分流水是两条线：那边是长期档案，这边只是"提示"，各写各的。
    /// </summary>
    public ActivityRecorder Activity { get; private set; }

    /// <summary>
    /// 学生端操作通知的**轮询器**（老师端用）：几秒一次问服务器
    /// "学生那边刚做了什么"，拿到就抛事件给界面（长条 / 弹窗 / 右下角通知）。
    /// ★ 只在老师面板真的去问（见 ActivityWatch）。
    /// </summary>
    public ActivityWatch ActivityWatch { get; private set; }

    /// <summary>
    /// 设置的"服务器那一份"：登录后把服务器上的设置拉下来覆盖本机，
    /// 本机一改动就去抖推上去（见 Core/SettingsSync）——
    /// 所以老师端与学生端看到的是同一份主题与托盘设置。
    /// </summary>
    public SettingsSync SettingsSync { get; private set; }

    /// <summary>今天已经播报过"今日总结"（避免 11:20 之后反复弹）。</summary>
    public string DailyAnnouncedDate { get; set; } = "";

    /// <summary>
    /// 班级周报面板里的**对话记录**（自动生成的那份周报也是其中一条消息）。
    ///
    /// ★ 为什么放在全局状态、而不是页面字段：页面在导航时会被丢掉重建
    ///   （Frame 不缓存页面），放页面里"切到设置再回来"聊天就没了 ——
    ///   那就不像一个正常的聊天窗口了。
    /// ★ 内存里这份是"当前这一段对话"；与此同时它会**落到本机**
    ///   （%LOCALAPPDATA%\HensieyeQuant\data\accounts\&lt;账号&gt;\chats\&lt;班级&gt;.json，
    ///   见 Services/ChatHistory）：关掉软件再打开，上次聊的还在，
    ///   点「对话历史」还能翻更早的那几段。
    ///   ★ 只在本机、不上传：闲聊属于本机使用痕迹，班级表与周报存档才是教学数据。
    /// </summary>
    public List<ReportChatMessage> ReportChat { get; } = new();

    /// <summary>上面这份对话属于哪个班级 —— 换班就整段清掉（见 ClassQuantPage）。</summary>
    public string ReportChatClass { get; set; } = "";

    /// <summary>
    /// 当前这段对话的标识与开始时间。
    /// ★ 为什么放在全局状态：页面在导航时会被丢掉重建，放页面字段的话
    ///   每次切页回来都会"另起一段对话"，对话历史里就会碎成一堆。
    /// </summary>
    public string ReportChatId { get; set; } = "";

    public long ReportChatAt { get; set; }

    /// <summary>
    /// 当前这段对话里那份周报是**哪一天**的（口径与服务器文件名一致：20261012）。
    /// ★ 用途只有一个：打开面板时判断"今天那份是不是已经在对话里了"。
    ///   在的话就不必再去服务器拉一遍，更不该重新生成（AI 额度要花钱）。
    /// </summary>
    public string ReportChatDay { get; set; } = "";

    /// <summary>
    /// 当前这段对话是用户**自己点「开启新对话」开的**。
    /// ★ 它一开始是空的（面板上只有一句欢迎语，那句话不入档、也不算对话内容），
    ///   但没有它，"稍后自动去拉今天那份周报"就会把这张白纸换掉 —— 那不是用户要的。
    ///   生成一份新周报、或从「对话历史」换一段过来时，这个标记会清掉。
    /// </summary>
    public bool ReportChatManual { get; set; }

    /// <summary>
    /// 本机标识：用本机名作为数据归属名（偏好文件的文件名），
    /// 只保留字母数字与 _-@.，避免奇怪字符影响文件名。
    /// </summary>
    public string DeviceName { get; }

    private AppState()
    {
        Settings = AppSettings.Load();

        // ★ 2026-12-05：开机自启默认勾选。SettingsPage 以注册表为准显示勾选，
        //   所以新装机器要按默认设置把 HKCU Run 项补上（老用户关掉过的不会被改：
        //   他们 settings.json 里 startWithWindows 是 false）。
        try
        {
            if (Settings.StartWithWindows && !AutoStart.IsEnabled())
            {
                AutoStart.Apply(true, Settings.StartInBackground, Settings.StartupDelaySeconds);
                StartupLog.Write("开机自启：按默认设置已登记到 HKCU\\Run");
            }
        }
        catch (Exception ex)
        {
            StartupLog.Write("开机自启默认登记失败（不致命）：" + ex.Message);
        }

        DeviceName = Settings.ResolveDeviceName();

        // ★ 上次选的身份记在本机设置里（settings.json 的 panel）。
        //   有记忆就直接进那端，没有才出两张卡片 —— 见 MainWindow 的构造。
        Panel = PanelFromText(Settings.Panel);

        // 账户客户端要在 Exporter 之前建好：自动导出需要知道"当前是谁"，
        // 才知道该去服务器取哪一份表。
        Auth = new AuthApi();

        // 消息中心要在 Auth 之后建：它靠 Auth 调 /api/v2/reason/list
        Messages = new MessageCenter(Auth);

        // 设置同步同样依赖 Auth（/api/v2/setting/get 与 /setting/save 都要令牌）
        SettingsSync = new SettingsSync(Auth, Settings);

        // 每日总结：拉今天的正/负分名单（「每日整理」页与总结播报窗都用它）
        Daily = new DailyStore(Auth);

        // 加减分流水：构造即开始"每 30 秒看一次有没有没传上去的记录"，
        // 所以它必须先建好，第一笔加减分才不会积压。
        ScoreLog = new ScoreRecorder(Auth);

        // ★ 定时器起不来的后果只是"流水晚点传"，绝不能让它把整个全局状态的初始化带崩
        //   （这里一崩，后面每次访问 AppState.Current 都会抛，界面就再也起不来了）。
        try { ScoreLog.Start(); }
        catch (Exception ex) { Services.StartupLog.WriteException("加减分流水定时器启动失败（不影响使用）", ex); }

        // 学生端操作通知：两个方向各一个 —— 学生端上报、老师端轮询。
        // ★ 轮询这边只创建、不启动：要等登录之后（鉴权头有了）才问得出东西，
        //   启动点放在 MainWindow 的 StartMessageWatch 旁边。
        Activity = new ActivityRecorder(Auth);
        try { Activity.Start(); }
        catch (Exception ex) { Services.StartupLog.WriteException("操作通知轮询启动失败（不影响使用）", ex); }

        ActivityWatch = new ActivityWatch(Auth);

        // ★ 必须显式传 this：此刻 AppState.Current 还没被赋值（要等构造函数返回），
        //   AutoExporter 若自己去读 AppState.Current 会拿到 null。
        Exporter = new AutoExporter(this, Settings);
    }
}

/// <summary>周报面板里的一条对话消息（自动生成的那份周报也是其中一条）。</summary>
public sealed class ReportChatMessage
{
    /// <summary>true = 老师说的（右侧气泡）；false = DeepSeek 说的（左侧气泡）。</summary>
    public bool FromUser { get; set; }

    /// <summary>消息正文。</summary>
    public string Text { get; set; } = "";

    /// <summary>
    /// 是不是一篇"周报正文"。
    /// ★ 周报要按【】分段、段后还要插总分表格；普通聊天回复不用。
    ///   两者渲染方式不同，所以要分开标记。
    /// </summary>
    public bool IsReport { get; set; }
}
