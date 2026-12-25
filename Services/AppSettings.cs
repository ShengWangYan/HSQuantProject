using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// 桌面端配置（%LOCALAPPDATA%\HensieyeQuant\settings.json）。
///
/// ★ 它现在是**本机缓存**，不是唯一一份：
///   能跟着账号走的那几项（主题、托盘行为、定时导出）同时存在服务器的
///   Data/usersetting/&lt;用户名&gt;/settings.json 里，登录后由 SettingsSync 对齐 ——
///   所以老师端与学生端看到的是同一份设置。
///   本机这份照旧保留：断网时一切照常用，联网后以服务器上的为准。
///
/// ★ 跟这台电脑绑死的项仍然只存本机（故意的，见 PortableSnapshot）：
///   开机自启（写注册表）、导出目标文件夹（本机路径）、上次导出时间（本机事实）。
/// </summary>
public sealed class AppSettings
{
    /// <summary>
    /// 本机标识。用来区分"这台电脑"，不参与上云。
    /// </summary>
    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = "";

    /// <summary>本机改动落盘后触发（SettingsSync 据此把设置推到服务器）。</summary>
    public event EventHandler? Saved;

    /// <summary>正在套用服务器上的设置（此时不触发 Saved，也不该再推回去）。</summary>
    private bool _applyingRemote;

    [JsonPropertyName("theme")]
    public string Theme { get; set; } = "system";

    /// <summary>
    /// 上次登录成功用的账号 / 邮箱，用来在登录页预填。
    /// ★ 只记**账号名**，不记口令；而且只存在本机 ——
    ///   它没进 PortableSnapshot() 白名单，所以不会被同步到服务器。
    /// ★ 空串 = 从没成功登录过，登录页就留空。
    /// </summary>
    [JsonPropertyName("rememberedLogin")]
    public string RememberedLogin { get; set; } = "";

    /// <summary>
    /// 行与行之间是否用七彩渐变的细线。
    /// 关掉之后换成一条普通细线，表格本身不变。
    /// </summary>
    [JsonPropertyName("rainbowRowLines")]
    public bool RainbowRowLines { get; set; } = true;


    /// <summary>
    /// 强调色预设：blue / green / purple / orange / red / teal。
    /// ★ 只改控件的强调色（按钮、开关、选中态），**不动表格配色** ——
    ///   表格用的是自己那套中性画刷（HyTable*），不带一点强调色。
    /// </summary>
    [JsonPropertyName("accentPreset")]
    public string AccentPreset { get; set; } = "blue";

    /// <summary>
    /// 界面字号缩放：small / standard / large / huge。
    /// ★ 只放大界面文字（标题、说明、列表），**表格字号不受影响** ——
    ///   表格的字号由表格自己的代码设定（MakeText / 缩放滑块），不走这些样式。
    ///   用途：投影或小屏上要把界面看清楚。
    /// </summary>
    [JsonPropertyName("uiFontScale")]
    public string UiFontScale { get; set; } = "standard";

    /// <summary>
    /// 界面语言 / 地区：zh-CN / en-US / ja-JP / ko-KR。
    /// ★ 目前只作为首选语言记下来并影响日期、数字的本地化格式；
    ///   界面文案本身还是中文 —— 等有译文资源后再接上（不会假装已经翻译好了）。
    /// </summary>
    [JsonPropertyName("language")]
    public string Language { get; set; } = "zh-CN";

    /// <summary>
    /// 上次选的身份：head（班主任端）/ student（学生端）；空串 = 还没选过。
    ///
    /// ★ 为什么记下来：以前每次打开软件都要在两张大卡片里再选一次，
    ///   天天用的人每天都要多点两下。现在选一次就记住了，以后直接进那端。
    /// ★ 想换：设置页里有「切换身份」，点一下回到那两张卡片。
    /// ★ 存字符串而不是枚举，和本文件里其它"枚举语义"的设置（主题 / 强调色 / 字号档）
    ///   保持一致 —— 配置文件直接看得懂。
    /// ★ 刻意**不上云**（不在 PortableSnapshot 的白名单里）：
    ///   这是"这台电脑"上的使用习惯，教室机与办公室机各记各的更合理。
    /// </summary>
    [JsonPropertyName("panel")]
    public string Panel { get; set; } = "";

    /// <summary>
    /// 新手引导（Astra）看过没有。只看一次：第一次进班主任端弹「三步开始」，
    /// 之后就不再打扰。属于"这台机器上看过没"的本机事实，不进 PortableSnapshot。
    /// </summary>
    [JsonPropertyName("onboarded")]
    public bool Onboarded { get; set; }


    // ============================================================
    //  ★★ 这里原来有四个"激活"字段（licenseKey / licensePlan /
    //     licenseActivatedAt / licenseActivated），2026-10-15 **全部删掉**了。
    //
    //  为什么删（按用户要求"激活状态一切都在服务器上、一切只走服务器"）：
    //    把"已激活"写在 settings.json 里，等于**客户端自己说了算** ——
    //    任何人打开那个文件把 false 改成 true，锁就没了（连反编译都不用）。
    //
    //  现在激活状态只活在内存里，而且只有服务器的答复能写它：
    //    见 Services/Activation（IsOn / ApplyServerState / Reset）与
    //    AuthApi 的登录、刷新令牌、以及每 90 秒一次的轮询。
    //
    //  ★ 老配置文件里的那几个字段不用管：System.Text.Json 读到不认识的字段直接忽略，
    //    下次保存就自然没了。也就是说升级之后**不需要**手动清配置文件。
    // ============================================================


    /// <summary>
    /// 解析出本机标识：没设置过就用 Windows 本机名。
    /// 只保留字母数字与 _-@.，避免奇怪字符影响服务端上的文件名。
    /// </summary>
    public string ResolveDeviceName()
    {
        var name = (DeviceName ?? "").Trim();
        if (name.Length == 0)
        {
            string raw;
            try { raw = Environment.MachineName; } catch { raw = ""; }

            var sb = new System.Text.StringBuilder();
            foreach (var ch in raw)
            {
                if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '@' || ch == '.')
                    sb.Append(ch);
            }
            name = sb.Length > 0 ? sb.ToString() : "desktop";
            DeviceName = name;
        }
        return name;
    }

    // ============================================================
    //  表格定时自动导出
    // ============================================================
    /// <summary>是否开启定时自动导出</summary>
    [JsonPropertyName("autoExportEnabled")]
    public bool AutoExportEnabled { get; set; }

    /// <summary>每隔多少分钟导出一次（1 ~ 1440）</summary>
    [JsonPropertyName("autoExportMinutes")]
    public int AutoExportMinutes { get; set; } = 30;

    /// <summary>
    /// 导出目录。
    ///
    /// ★ 现在**固定**是软件自己的 HSQsheets 文件夹（见 ExportFolder），
    ///   不再由用户设置 —— 设置页里那一项"导出位置"已经移除。
    /// ★ setter 留着只是为了老的配置文件还能被反序列化进来，值会被忽略
    ///   （不做这个兼容的话，旧配置读取时会直接报错）。
    /// </summary>
    [JsonPropertyName("autoExportFolder")]
    public string AutoExportFolder
    {
        get => ExportFolder.Path;
        set { /* 忽略：位置固定为 %USERPROFILE%\HSQsheets，见 ExportFolder */ }
    }

    /// <summary>同一前缀最多保留多少份历史文件；0 = 不清理，永久累积</summary>
    [JsonPropertyName("autoExportKeep")]
    public int AutoExportKeep { get; set; } = 30;

    /// <summary>
    /// 每天定时自动生成班级周报。
    /// ★ 关着也不会影响功能：打开表格页时，只要当天还没有周报，就会顺手生成一份。
    ///   这个开关管的是"到点了就主动生成"，适合希望每天固定时间点出结果的老师。
    /// </summary>
    [JsonPropertyName("autoReportEnabled")]
    public bool AutoReportEnabled { get; set; }

    /// <summary>每天几点生成周报（HH:mm）。默认 11:50 —— 上午课务告一段落的时候。</summary>
    [JsonPropertyName("autoReportTime")]
    public string AutoReportTime { get; set; } = "11:50";

    /// <summary>退出程序时再导出一次</summary>
    [JsonPropertyName("autoExportOnExit")]
    public bool AutoExportOnExit { get; set; } = true;

    // ============================================================
    //  托盘 / 开机自启
    // ============================================================
    /// <summary>点关闭按钮时最小化到托盘而不是退出</summary>
    [JsonPropertyName("closeToTray")]
    public bool CloseToTray { get; set; } = true;

    /// <summary>最小化时隐藏到托盘</summary>
    [JsonPropertyName("minimizeToTray")]
    public bool MinimizeToTray { get; set; }

    /// <summary>随 Windows 启动（2026-12-05 按用户要求：默认勾选）</summary>
    [JsonPropertyName("startWithWindows")]
    public bool StartWithWindows { get; set; } = true;

    // ============================================================
    //  学生端首页的「桌面悬浮窗」开关
    // ------------------------------------------------------------
    //  打开后，桌面**下方（任务栏之上、屏幕正中）**会常驻一条窄栏
    //  （消息 / 班级数据各一条），点一下**向上展开**、再点收起
    //  （见 Views/HubDockWindow 与 HubDock）。
    //  ★ 这是"这台机器上要不要常驻一条栏"，属于**本机**设置：
    //    它没进 PortableSnapshot() 白名单，不会同步到服务器 ——
    //    教室机开着、办公机不一定想开，按机器各记各的才对。
    // ============================================================

    /// <summary>任务栏上方常驻「消息」栏。</summary>
    [JsonPropertyName("hubDockMessages")]
    public bool HubDockMessages { get; set; }

    /// <summary>任务栏上方常驻「班级数据」栏。</summary>
    [JsonPropertyName("hubDockData")]
    public bool HubDockData { get; set; }

    /// <summary>
    /// 任务栏上方常驻「记分」栏（班长在一体机上快速加减分，见 Services/ScoreWriter）。
    ///
    /// ★★ 默认**开**：这一条是本机默认就要有的入口（首页那个开关排在下一轮做，
    ///   见 StudentHubPage 的三个开关）—— 不想要的人点栏上的「×」就关，
    ///   Set() 会把 false 写回本机设置，下次不再冒出来。
    /// ★ 与另两条一样属于**本机**设置：不进 PortableSnapshot() 白名单，不跨机器同步。
    /// </summary>
    [JsonPropertyName("hubDockScore")]
    public bool HubDockScore { get; set; } = true;

    /// <summary>
    /// 开机启动时静默运行：不弹主界面，只留系统托盘图标，点托盘才打开。
    /// 默认开 —— 开机自启的意义就是"在后台待命"，一开机弹窗反而打扰。
    /// </summary>
    [JsonPropertyName("startInBackground")]
    public bool StartInBackground { get; set; } = true;

    /// <summary>开机启动前先等多少秒（0 = 不延迟）。默认 15 秒，避开开机最拥挤的那一阵。</summary>
    [JsonPropertyName("startupDelaySeconds")]
    public int StartupDelaySeconds { get; set; } = 15;

    /// <summary>
    /// 最近一次自动导出的时间与结果（**旧版遗留字段**）。
    ///
    /// ★ 这里存的是拼好的整句中文（"2026-10-04 17:05:07  已自动导出：xxx.xlsx"），
    ///   所以它没法跟着界面语言变。新版本改用下面两个字段存"事实"，
    ///   这个字段只留给老数据做一次性兼容显示（见 SettingsPage.LastExportText）。
    /// </summary>
    [JsonPropertyName("lastAutoExport")]
    public string LastAutoExport { get; set; } = "";

    /// <summary>
    /// 最近一次**成功**导出的时间（unix 秒；0 = 还没导出过）。
    /// ★ 存时间戳而不是拼好的句子：这样"上次导出：…"这句能按当前语言重新拼出来。
    /// </summary>
    [JsonPropertyName("lastExportAt")]
    public long LastExportAt { get; set; }

    /// <summary>最近一次成功导出的文件名（只用于展示）。</summary>
    [JsonPropertyName("lastExportFileName")]
    public string LastExportFileName { get; set; } = "";

    [JsonIgnore]
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppPaths.FolderName, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded is not null) return loaded;
            }
        }
        catch
        {
            // 配置损坏就退回默认值，绝不能让程序起不来
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 落盘失败不影响使用，下次再存
        }

        // ★ 本机落盘成不成功都要通知外面一声：设置得跟着账号走，
        //   服务器上那份才是老师端与学生端共享的那一份（见 SettingsSync）。
        //   正在套用服务器设置时不触发 —— 免得刚拉下来又原样推回去。
        if (!_applyingRemote) Saved?.Invoke(this, EventArgs.Empty);
    }

    // ============================================================
    //  跟账号走的设置（服务器 Data/usersetting/<用户名>/settings.json）
    // ============================================================
    /// <summary>
    /// 能跟着账号走的那几项，键名与服务器白名单一一对应（hy_api.SETTING_KEYS）。
    ///
    /// ★ 故意不含这三项 —— 它们描述的是"这台电脑"，不是"这个账号"：
    ///     startWithWindows  开机自启是写本机注册表
    ///     autoExportFolder  导出的目标文件夹是本机路径
    ///     lastAutoExport    上次导出时间是本机事实
    ///   如果一并同步，教室里那台电脑会拿到办公室里那个路径，导出会直接失败。
    /// </summary>
    public JsonObject PortableSnapshot() => new()
    {
        ["theme"] = Theme,
        ["closeToTray"] = CloseToTray,
        ["minimizeToTray"] = MinimizeToTray,
        ["autoExportEnabled"] = AutoExportEnabled,
        ["autoExportMinutes"] = AutoExportMinutes,
        ["autoExportKeep"] = AutoExportKeep,
        ["autoExportOnExit"] = AutoExportOnExit,
        ["rainbowRowLines"] = RainbowRowLines,
        ["accentPreset"] = AccentPreset,
        ["uiFontScale"] = UiFontScale,
        ["language"] = Language,
    };

    /// <summary>
    /// 把服务器上的设置套用进本机（登录 / 换账号时调用）。
    /// 只覆盖服务器上确实存过的键，其余保留本机值。
    /// ★ 整个过程不触发 Saved：这是从服务器拉下来，不是本机改动。
    /// </summary>
    public bool ApplyRemote(JsonObject settings)
    {
        if (settings is null) return false;

        var changed = false;
        _applyingRemote = true;
        try
        {
            if (settings.ContainsKey("theme"))
            {
                var theme = JsonHelp.GetString(settings, "theme");
                if (theme is "light" or "dark" or "system") { Theme = theme; changed = true; }
            }
            if (settings.ContainsKey("closeToTray"))
            { CloseToTray = JsonHelp.GetBool(settings, "closeToTray"); changed = true; }
            if (settings.ContainsKey("minimizeToTray"))
            { MinimizeToTray = JsonHelp.GetBool(settings, "minimizeToTray"); changed = true; }
            if (settings.ContainsKey("autoExportEnabled"))
            { AutoExportEnabled = JsonHelp.GetBool(settings, "autoExportEnabled"); changed = true; }
            if (settings.ContainsKey("autoExportMinutes"))
            { AutoExportMinutes = (int)JsonHelp.GetLong(settings, "autoExportMinutes"); changed = true; }
            if (settings.ContainsKey("autoExportKeep"))
            { AutoExportKeep = (int)JsonHelp.GetLong(settings, "autoExportKeep"); changed = true; }
            if (settings.ContainsKey("autoExportOnExit"))
            { AutoExportOnExit = JsonHelp.GetBool(settings, "autoExportOnExit"); changed = true; }
            if (settings.ContainsKey("rainbowRowLines"))
            { RainbowRowLines = JsonHelp.GetBool(settings, "rainbowRowLines"); changed = true; }
            if (settings.ContainsKey("accentPreset"))
            { AccentPreset = JsonHelp.GetString(settings, "accentPreset"); changed = true; }
            if (settings.ContainsKey("uiFontScale"))
            { UiFontScale = JsonHelp.GetString(settings, "uiFontScale"); changed = true; }
            if (settings.ContainsKey("language"))
            { Language = JsonHelp.GetString(settings, "language"); changed = true; }

            // 落盘要在 finally 之前：这时 _applyingRemote 还是 true，
            // 所以 Save() 不会触发 Saved，也就不会把刚拉下来的设置又推回服务器（避免来回打转）。
            if (changed) Save();
        }
        finally
        {
            _applyingRemote = false;
        }

        return changed;
    }
}
