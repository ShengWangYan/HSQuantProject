using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace HensieyeQuant.Core;

/// <summary>
/// 一条消息 = 一次"加减分 + 缘由"，也就是服务器上的缘由记录
/// （/api/v2/reason/list 里的一条）。
///
/// ★ 字段够侧栏列表直接显示：时间 / 学生 / 加减分 / 缘由 / 谁做的，
///   不需要再回头去查表格。
/// </summary>
public sealed class MessageItem
{
    public long Id { get; init; }

    /// <summary>服务器给的完整时间，例如 2026-10-02 14:30:12。</summary>
    public string TimeText { get; init; } = "";

    /// <summary>侧栏里显示的时间：今天的只显示 14:30，更早的带上 10-02。</summary>
    public string ShortTime { get; init; } = "";

    public string Student { get; init; } = "";

    /// <summary>
    /// 学号（可能为空）。缘由记录页的「学生」那一格把它放在姓名**下面一行**，
    /// 这样窄列里也不用把"学号 姓名"挤成一条再被省略号截断（见 ReasonLogPage.xaml）。
    /// </summary>
    public string StudentNo { get; init; } = "";

    /// <summary>姓名（不含学号）。老记录可能只有学号没有姓名，这时退回学号。</summary>
    public string StudentName { get; init; } = "";

    /// <summary>没有学号的老记录：下面那行整个不占位（不留空行）。</summary>
    public Visibility StudentNoVisibility =>
        StudentNo.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public double Delta { get; init; }

    /// <summary>例如"日常 +1、纪律 -2"。</summary>
    public string DeltaText { get; init; } = "";

    public string Reason { get; init; } = "";

    /// <summary>head = 老师端，student = 学生端。</summary>
    public string Actor { get; init; } = "";

    public string ActorName { get; init; } = "";

    /// <summary>是不是老师端做的（决定要不要弹右下角通知）。</summary>
    public bool FromTeacher => Actor == "head";

    /// <summary>
    /// 这条记录是**哪个端**做的：列表里那枚小标签就是它（"老师端" / "学生端"）。
    ///
    /// ★ 服务端的 actor 字段只有两种值：head = 老师端、student = 学生端。
    /// ★ 认不出来（可能是更早的、没写 actor 的老记录）→ **返回空串**：宁可这块不显示，
    ///   也不能瞎猜一个端出来 —— 显示错了比不显示更糟（老师会以为是学生干的）。
    /// </summary>
    public string ActorSide => Actor switch
    {
        "head" => Loc.T("side.head"),
        "student" => Loc.T("side.student"),
        _ => "",
    };

    /// <summary>
    /// 认得出端才显示那枚标签（见 <see cref="ActorSide"/>）。
    /// ★ 在模型里算好 Visibility、XAML 直接绑：与 PlusVisibility 那几个同一个道理 ——
    ///   DataTemplate 里绑普通属性最稳（见上面那段的说明）。
    /// </summary>
    public Visibility ActorSideVisibility =>
        ActorSide.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>对话气泡：老师端靠右，学生端（及未知）靠左。</summary>
    public HorizontalAlignment BubbleAlign =>
        FromTeacher ? HorizontalAlignment.Right : HorizontalAlignment.Left;

    private static readonly Brush TeacherBubbleBrush =
        new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x88, 0xE5));

    private static readonly Brush TeacherTextBrush =
        new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));

    private static readonly Brush TeacherMutedBrush =
        new SolidColorBrush(Color.FromArgb(210, 255, 255, 255));

    /// <summary>老师蓝气泡 / 学生侧用卡片底。</summary>
    public Brush BubbleBackground
    {
        get
        {
            if (FromTeacher) return TeacherBubbleBrush;
            try
            {
                if (Application.Current.Resources.TryGetValue(
                        "CardBackgroundFillColorDefaultBrush", out var value) &&
                    value is Brush brush)
                {
                    return brush;
                }
            }
            catch { }
            return new SolidColorBrush(Color.FromArgb(255, 0xF3, 0xF3, 0xF3));
        }
    }

    /// <summary>老师蓝气泡上用白字，学生侧用主色字。</summary>
    public Brush BubbleForeground
    {
        get
        {
            if (FromTeacher) return TeacherTextBrush;
            try
            {
                if (Application.Current.Resources.TryGetValue(
                        "TextFillColorPrimaryBrush", out var value) &&
                    value is Brush brush)
                {
                    return brush;
                }
            }
            catch { }
            return TeacherTextBrush;
        }
    }

    /// <summary>气泡上的次要字（时间等）。</summary>
    public Brush BubbleMutedForeground =>
        FromTeacher ? TeacherMutedBrush : BubbleForeground;

    /// <summary>加减分的正负（XAML 模板靠它选语义色）。</summary>
    public bool IsPlus => Delta > 0;

    public bool IsMinus => Delta < 0;

    /// <summary>加的是 0 分（服务端允许只有缘由、没有加减分的记录）。</summary>
    public bool IsZero => !IsPlus && !IsMinus;

    /// <summary>
    /// 加减分那一格的显示：只用"加 x 分"、"减 x 分"这样的短语。
    ///
    /// ★ 服务端给的是"日常 +1、纪律 -2"这种逐项明细 —— 列表里太长，
    ///   一眼也读不出重点。这里按正负各自合计成一句（正负都有就是两段）。
    /// </summary>
    public string DeltaSummary { get; init; } = "";

    /// <summary>这条记录里有没有加分 / 有没有减分（DeltaSummary 的内容决定的）。</summary>
    public bool SummaryHasPlus { get; init; }

    public bool SummaryHasMinus { get; init; }

    // ★ 模板里"哪一条 TextBlock 显示"直接绑这三个属性，不在 XAML 里调函数：
    //   x:Bind 调静态函数（{x:Bind xxx:Fx.When(...)}）在 DataTemplate 里会踩到
    //   WinUI 的坑 —— 生成出来的连接代码会拿错元素，报
    //   "Unable to cast object of type 'WinRT.IInspectable' to type 'TextBlock'"。
    //   绑普通属性是最稳的写法。
    //   三个互斥：只有加 → 绿；只有减 → 红；两边都有（或都是 0）→ 不染色。
    public Visibility PlusVisibility =>
        SummaryHasPlus && !SummaryHasMinus ? Visibility.Visible : Visibility.Collapsed;

    public Visibility MinusVisibility =>
        SummaryHasMinus && !SummaryHasPlus ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ZeroVisibility =>
        SummaryHasPlus == SummaryHasMinus ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 把服务端的加减分明细汇成"加 x 分 / 减 x 分"（显示与自检共用同一份逻辑）。
    /// net 是净变化，只在明细认不出来时兜底。
    /// </summary>
    public static string Summarize(string deltaText, double net)
    {
        var (plus, minus, parsed) = SplitDeltaText(deltaText);
        if (!parsed)
        {
            plus = net > 0 ? net : 0;
            minus = net < 0 ? net : 0;
        }
        return BuildDeltaSummary(plus, minus);
    }

    /// <summary>
    /// 从"日常 +1、纪律 -2"里把正负各自加起来。
    /// ★ 只认带正负号的数字（服务端生成时正数一定带 +），认不出来就 parsed=false，
    ///   由调用方退回"按净变化说一句"—— 宁可粗一点，也不能显示错。
    /// </summary>
    private static (double Plus, double Minus, bool Parsed) SplitDeltaText(string text)
    {
        double plus = 0, minus = 0;
        var found = false;

        foreach (Match match in Regex.Matches(text ?? "", @"[+-]\d+(?:\.\d+)?"))
        {
            if (!double.TryParse(match.Value, NumberStyles.Float,
                                 CultureInfo.InvariantCulture, out var value))
            {
                continue;
            }

            found = true;
            if (value > 0) plus += value;
            else minus += value;
        }

        return (plus, minus, found);
    }

    private static string BuildDeltaSummary(double plus, double minus)
    {
        var parts = new List<string>();
        if (plus > 0) parts.Add("加 " + Trim(plus) + " 分");
        if (minus < 0) parts.Add("减 " + Trim(-minus) + " 分");
        return parts.Count > 0 ? string.Join("　", parts) : "0 分";
    }

    private static string Trim(double value) =>
        value == Math.Floor(value) && Math.Abs(value) < 1e15
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>服务端存下来的那个 txt 文件名（Data/excuse/&lt;昵称&gt;/ 下）。</summary>
    public string FileName { get; init; } = "";

    /// <summary>列表里显示的内容那一行。</summary>
    public string Line => Reason.Length > 0 ? Reason : "（未写缘由）";

    /// <summary>
    /// 把服务端的一条缘由记录转成这个模型（/api/v2/reason/list 的一条）。
    ///
    /// ★ 放在模型里而不是各自解析：缘由记录页与侧栏消息用的是同一份记录，
    ///   解析规则只该有一份，否则两边迟早对不上。
    /// </summary>
    public static MessageItem FromJson(JsonObject record)
    {
        var time = JsonHelp.GetString(record, "createdAt");
        var no = JsonHelp.GetString(record, "studentNo");
        var name = JsonHelp.GetString(record, "studentName");

        var delta = QuantSheet.CellNumber(record, "delta");
        var deltaText = JsonHelp.GetString(record, "deltaText");
        if (deltaText.Length == 0)
        {
            deltaText = (delta > 0 ? "+" : "") + delta.ToString("0.##");
        }

        // ★ 列表里只显示"加 x 分 / 减 x 分"：
        //   先按 deltaText 里的正负号各自合计；认不出来就退回按净变化说一句。
        var (plusSum, minusSum, parsed) = SplitDeltaText(deltaText);
        if (!parsed)
        {
            plusSum = delta > 0 ? delta : 0;
            minusSum = delta < 0 ? delta : 0;
        }

        return new MessageItem
        {
            Id = JsonHelp.GetLong(record, "id"),
            TimeText = time,
            ShortTime = Shorten(time),
            Student = ((no.Length > 0 ? no + " " : "") + name).Trim(),
            StudentNo = no,
            StudentName = name.Length > 0 ? name : no,
            Delta = delta,
            DeltaText = deltaText,
            DeltaSummary = BuildDeltaSummary(plusSum, minusSum),
            SummaryHasPlus = plusSum > 0,
            SummaryHasMinus = minusSum < 0,
            Reason = JsonHelp.GetString(record, "reason"),
            Actor = JsonHelp.GetString(record, "actor"),
            ActorName = JsonHelp.GetString(record, "actorName"),
            FileName = JsonHelp.GetString(record, "fileName"),
        };
    }

    /// <summary>"2026-10-02 14:30:12" → 今天的显示 "14:30"，更早的显示 "10-02 14:30"。</summary>
    private static string Shorten(string text)
    {
        if (text.Length < 16) return text;

        var hhmm = text.Substring(11, 5);
        return text.StartsWith(DateTime.Now.ToString("yyyy-MM-dd"), StringComparison.Ordinal)
            ? hhmm
            : text.Substring(5, 5) + " " + hhmm;
    }
}

/// <summary>
/// 消息中心：从服务器拉最新的缘由记录，供学生端侧栏列表与右下角通知使用。
///
/// ★ 定时器**不在这里** —— 由外壳（MainWindow）持有：
///   页面会被反复创建销毁，而"缩到托盘也要能弹通知"要求它一直活着。
///
/// ★ 第一次拉取只建立基线（_primed）：否则一登录就会把最近 50 条老消息
///   当成"新消息"全弹一遍。
/// </summary>
public sealed class MessageCenter
{
    /// <summary>侧栏里最多显示多少条（再多也没人翻）。</summary>
    public const int Capacity = 50;

    /// <summary>
    /// 按时间正序：**最早的在前、最新的在最后**（2026-12-04 按用户要求改成对话式，
    /// 学生端消息界面把最新一条摆在最下方）。
    /// ★ 服务端返回的是倒序（最新在前），组装时统一反转一次 —— 老师端侧栏、
    ///   学生端消息卡、悬浮条绑的都是这一份，顺序保持一致。
    /// </summary>
    public ObservableCollection<MessageItem> Items { get; } = new();

    /// <summary>有新消息进来（已经追加到 Items）。在 UI 线程上触发。</summary>
    public event EventHandler<MessageItem>? Arrived;

    private readonly AuthApi _api;

    private long _lastSeenId;
    private bool _primed;
    private bool _busy;

    public MessageCenter(AuthApi api) => _api = api;

    public async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            // 这个账号只维护一张表，所以不按班级筛；服务端已按时间倒序返回
            var result = await _api.ListReasonsAsync("", Capacity, 0).ConfigureAwait(true);
            if (!result.Ok) return;

            var list = JsonHelp.GetArray(result.Body, "records");
            if (list is null) return;

            var items = new List<MessageItem>();
            foreach (var node in list)
            {
                if (node is not JsonObject record) continue;
                var item = MessageItem.FromJson(record);
                if (item.Id > 0) items.Add(item);
            }

            var maxId = items.Count > 0 ? items.Max(i => i.Id) : _lastSeenId;

            // 没有新东西就不动界面：每 10 秒把列表重建一次会让正在看的人眼花
            if (_primed && maxId <= _lastSeenId && Items.Count > 0) return;

            var newcomers = _primed
                ? items.Where(i => i.Id > _lastSeenId).OrderBy(i => i.Id).ToList()
                : new List<MessageItem>();

            // ★ 服务端倒序（最新在前）→ 反转成"最早在前、最新在后"再加进集合，
            //   这样界面把最新一条摆在最下方（见 Items 的说明）。
            Items.Clear();
            foreach (var item in items.Take(Capacity).Reverse()) Items.Add(item);
            _lastSeenId = Math.Max(_lastSeenId, maxId);

            if (!_primed)
            {
                _primed = true;      // 第一次只建立基线，不弹通知
                return;
            }

            foreach (var item in newcomers) Arrived?.Invoke(this, item);
        }
        catch
        {
            // 网络不通就算了：下一次轮询会再试。消息不是关键路径，不打扰用户。
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>回到登录窗口时清空：换账号后不能看到上一个人的消息。</summary>
    public void Reset()
    {
        Items.Clear();
        _lastSeenId = 0;
        _primed = false;
    }

}
