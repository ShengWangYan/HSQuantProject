using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HensieyeQuant.Views;

/// <summary>
/// 学生端那张**只读**的「班级数据」表：取数据 + 画表格。
///
/// ★ 为什么抽成一份共用的：
///   同一张表要出现在两个地方 —— 首页右侧那块（<see cref="StudentHubPage"/>），
///   以及悬浮栏展开后那块（<see cref="HubDockWindow"/>，贴在任务栏上方）。
///   取数据、算总分名次、列宽、边框画法全部只写一份，两处永远一致。
///
/// ★ 数据只从**服务器**取（见 ClassSheetStore）：断网时返回 false，
///   由界面显示"暂时读不到" —— 不拿本机缓存充数（服务器是唯一数据源）。
///
/// ★ 表里显示的列 = 学号 / 姓名 / 宿舍 / 日常 + 各自定义列 + 总分 / 排名。
///   不含「缘由」（长段文字，消息中心里逐条写着）与「评价 / 标红」（那是判断，不是数据）。
///
/// ★ 总分与排名在取到数据后**自己重算一遍**：这一屏要显示的是"最终数据"，
///   不能假定服务器上存的总分就是最新的（别处刚改过分，那一行可能还没重算）。
/// </summary>
internal static class HubDataTable
{
    /// <summary>
    /// 最近读到的班级表。★ 它**转发给 <see cref="SheetSession.Sheet"/>**：
    ///   现在"当前这张表"由 SheetSession 唯一持有（一处持有、多处引用），
    ///   这里不再自己存一份 —— 否则又变成"各持一份、互相覆盖"（见 SheetSession 的说明）。
    /// </summary>
    public static QuantSheet? Sheet => SheetSession.Sheet;

    /// <summary>这份数据属于哪个班（换班时界面据此判断要不要重画）。</summary>
    public static string ClassName => SheetSession.ClassName;

    /// <summary>
    /// 数据换了（重新读到一份 / 页面里刚加了一分）→ 已经画出来的地方各自重画一遍。
    /// ★ 同样是**转发**：换版由 SheetSession 广播，订阅的人一个不少。
    /// </summary>
    public static event Action? Changed
    {
        add => SheetSession.Changed += value;
        remove => SheetSession.Changed -= value;
    }

    /// <summary>表格正文字号 / 表头字号（按 1920 设计屏，见 UiScale）。</summary>
    private const double FontDesign = 12.5;
    private const double HeadFontDesign = 11.5;

    /// <summary>每列的宽度（按 1920 设计屏；表里没有的列走 <see cref="WidthDefaultDesign"/>）。</summary>
    private static readonly Dictionary<string, double> Widths = new()
    {
        ["no"] = 76,
        ["name"] = 84,
        ["dorm"] = 60,
        [ClassQuant.KeyDaily] = 76,
        [ClassQuant.KeyTotal] = 68,
        [ClassQuant.KeyRank] = 56,
    };

    private const double WidthDefaultDesign = 80;

    /// <summary>压缩到极限时，一列也不许窄于这个宽度（再窄字就全成省略号了）。</summary>
    private const double MinWidthDesign = 34;

    /// <summary>
    /// 这张表按"一列一列的基准宽度"排下来**总共要多宽**（逻辑像素）。
    ///
    /// ★ 为什么要它：悬浮栏（<see cref="HubDockWindow"/>）现在**不再固定宽度 + 横向滚动条**，
    ///   而是"窗口宽度 = 表格自然宽度" —— 它得先知道这张表想要多宽，才好把窗口定成多大。
    /// ★ 表格还没数据时返回 0，调用方按"按原样"处理。
    /// </summary>
    public static double NaturalWidth()
    {
        try
        {
            var sheet = Sheet;
            if (sheet is null) return 0;

            var total = 0.0;
            foreach (var column in DataColumns(sheet)) total += BaseWidth(column.Key);
            return total;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>这张表一共几行（1 行表头 + 每个学生一行）。日志与"能不能装下"的判断用它。</summary>
    public static int RowCount => (Sheet?.Students.Count ?? 0) + 1;

    /// <summary>这张表一共几列（见类注释里的列清单）。日志用。</summary>
    public static int ColumnCount => Sheet is null ? 0 : DataColumns(Sheet).Count;

    /// <summary>某一列的基准宽度（按列 Key 取，取不到走默认）。</summary>
    private static double BaseWidth(string key) =>
        UiScale.D(Widths.TryGetValue(key, out var design) ? design : WidthDefaultDesign);

    /// <summary>只读表格的线色 / 表头底色：与主表格同一套主题键（见 ClassQuantPage 的画法）。</summary>
    private static readonly SolidColorBrush Line = ThemeBrush("HyTableLine", 0x80);

    private static readonly SolidColorBrush HeaderBg = ThemeBrush("HyTableHeaderBg", 0x1F);

    /// <summary>
    /// 从服务器读一次表。返回 true = 读到了（可能还没有学生），false = 没读到（断网 / 报错）。
    /// ★ 读到之后交给 <see cref="SheetSession"/> 换版并广播，各处自己重画。
    /// ★ 实现整个搬去了 <see cref="SheetSession.ReloadAsync"/> ——
    ///   读这一侧现在是**一处持有**（首页那块、悬浮栏那块、量化表页读的是同一份）。
    /// </summary>
    public static Task<bool> ReloadAsync(AuthApi? api) => SheetSession.ReloadAsync(api);

    /// <summary>
    /// 悬浮窗「班级数据」：一位学生一条长条卡，字段完整换行、不省略；高度随内容撑开。
    /// ★ 首页右侧仍用 <see cref="Render"/> 表格。
    /// </summary>
    public static UIElement? BuildStudentCards()
    {
        try
        {
            var sheet = Sheet;
            if (sheet is null || sheet.Students.Count == 0) return null;

            var columns = DataColumns(sheet);
            var cards = new StackPanel { Spacing = UiScale.D(6) };
            foreach (var student in StudentsByRank(sheet))
                cards.Children.Add(StudentStripCard(student, columns));

            return cards;
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("绘制班级数据卡片失败", ex);
            return null;
        }
    }

    /// <summary>按名次排（无名次的看总分），与记分悬浮窗同一套顺序。</summary>
    private static List<JsonObject> StudentsByRank(QuantSheet sheet)
    {
        var students = sheet.Students;
        var order = new int[students.Count];
        for (var i = 0; i < order.Length; i++) order[i] = i;

        Array.Sort(order, (a, b) =>
        {
            var ra = RankSortKey(students[a]);
            var rb = RankSortKey(students[b]);
            var cmp = ra.CompareTo(rb);
            if (cmp != 0) return cmp;

            var ta = QuantSheet.CellNumber(students[b], ClassQuant.KeyTotal)
                .CompareTo(QuantSheet.CellNumber(students[a], ClassQuant.KeyTotal));
            return ta != 0 ? ta : a.CompareTo(b);
        });

        var list = new List<JsonObject>(students.Count);
        foreach (var i in order) list.Add(students[i]);
        return list;
    }

    private static double RankSortKey(JsonObject student)
    {
        var rank = QuantSheet.CellNumber(student, ClassQuant.KeyRank);
        return rank > 0 ? rank : double.MaxValue;
    }

    /// <summary>
    /// 长条卡：抬头（名次姓名 + 总分）+ 学号宿舍 + 每一考核项各占一块，全部换行显示、不省略。
    /// </summary>
    private static Border StudentStripCard(
        JsonObject student, IReadOnlyList<(string Key, string Label)> columns)
    {
        var name = CellText(student, "name");
        var no = CellText(student, "no");
        var dorm = CellText(student, "dorm");
        var total = CellText(student, ClassQuant.KeyTotal);
        var rank = CellText(student, ClassQuant.KeyRank);

        var body = new StackPanel { Spacing = UiScale.D(4) };

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = rank is "-" or "" ? name : "#" + rank + "  " + name;
        var headName = new TextBlock
        {
            Text = title,
            FontSize = UiScale.D(13),
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None,
        };
        Grid.SetColumn(headName, 0);
        head.Children.Add(headName);

        var headTotal = new TextBlock
        {
            Text = total,
            FontSize = UiScale.D(13),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(UiScale.D(8), 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.None,
        };
        Grid.SetColumn(headTotal, 1);
        head.Children.Add(headTotal);
        body.Children.Add(head);

        var metaParts = new System.Text.StringBuilder();
        if (no.Length > 0) metaParts.Append(no);
        if (dorm.Length > 0)
        {
            if (metaParts.Length > 0) metaParts.Append(" · ");
            metaParts.Append(dorm);
        }

        if (metaParts.Length > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = metaParts.ToString(),
                FontSize = UiScale.D(12),
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.None,
            });
        }

        // 每一项单独一行「标签  值」，窄条里也能整段看见，不被裁切
        foreach (var (key, label) in columns)
        {
            if (key is "no" or "name" or "dorm") continue;
            if (key == ClassQuant.KeyTotal || key == ClassQuant.KeyRank) continue;

            body.Children.Add(new TextBlock
            {
                Text = label + "  " + CellText(student, key),
                FontSize = UiScale.D(12.5),
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.None,
            });
        }

        return new Border
        {
            Padding = new Thickness(UiScale.D(10), UiScale.D(8), UiScale.D(10), UiScale.D(8)),
            CornerRadius = new CornerRadius(UiScale.D(6)),
            Background = ThemeBrush("CardBackgroundFillColorDefaultBrush", 0x14),
            BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush", 0x40),
            BorderThickness = new Thickness(UiScale.D(1)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = body,
        };
    }

    /// <summary>
    /// 把当前这份表画进一个空 Grid（表头 + 每个学生一行）。
    ///
    /// ★ 列宽按**可用宽度**算（见 <see cref="FitWidths"/>）：目标是把所有列
    ///   一屏摆下、不留横向滚动条 —— 用户要的是"全部数据在一起、显示完整"。
    /// ★ 一个输入控件都没有：全是 Border + TextBlock（"只可查看"）。
    /// </summary>
    /// <param name="availableWidth">
    /// 这块表能用的宽度（逻辑像素）。传 0 表示还不知道（第一次布局前）——
    /// 那就先按基准宽度画，等控件量出真实宽度后调用方会再画一次。
    /// </param>
    public static void Render(Grid host, double availableWidth)
    {
        try
        {
            host.Children.Clear();
            host.ColumnDefinitions.Clear();
            host.RowDefinitions.Clear();

            var sheet = Sheet;
            if (sheet is null || sheet.Students.Count == 0) return;

            var columns = DataColumns(sheet);

            var bases = new double[columns.Count];
            for (var i = 0; i < columns.Count; i++)
            {
                bases[i] = BaseWidth(columns[i].Key);
            }

            var widths = FitWidths(bases, availableWidth);

            foreach (var width in widths)
            {
                host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
            }

            // ★ 记一行日志：一体机上"表格显示不全 / 右边空一条"时，
            //   看这一行就知道是几列、可用多宽、实际排了多宽。
            try
            {
                var total = 0.0;
                foreach (var width in widths) total += width;

                StartupLog.Write(string.Format(
                    "[sheet] 只读表：{0} 列，可用宽 {1:0}，实排 {2:0}{3}",
                    columns.Count, availableWidth, total,
                    availableWidth <= 0
                        ? "（还没量出宽度）"
                        : (total <= availableWidth + 1 ? "（一屏摆下）" : "（需横向滚动）")));
            }
            catch
            {
                // 记不下来无妨
            }

            var rowIndex = 0;

            AddRow(host, LabelRow(columns), header: true, rowIndex++);

            foreach (var student in sheet.Students)
            {
                AddRow(host, ValueRow(student, columns), header: false, rowIndex++);
            }
        }
        catch (Exception ex)
        {
            // 画不出来就是这块空着 —— 不影响页面其它部分
            StartupLog.WriteException("绘制班级数据表失败", ex);
        }
    }

    /// <summary>
    /// **只改列宽**，一个格子都不重建 —— 窗口宽度变化时走这里。
    ///
    /// ★★ 为什么要单独有这么一条路（2026-10-15 修"拖动窗口卡顿"）：
    ///   这一页原来的做法是"<c>SizeChanged</c> 一来就整表重画"（见 StudentHubPage），
    ///   而重画 = 把表头 + 全班每人一行**全部删掉再重新造一遍**：
    ///   一个 50 人的班就是 1 + 50 行、每行十几格，一次要 new 出几百个
    ///   Border / TextBlock，还要重新挂列定义。拖动窗口时这件事**每一帧都发生** ——
    ///   于是"拖一下卡一下"，造出来的垃圾再喂给 GC，整机都跟着顿。
    ///
    ///   实际上这张表的宽度**完全由它自己的列定义决定**（格子自己不写宽度），
    ///   所以"窗口变宽了要把列摊开"这件事，只需要把列定义改掉：
    ///   元素、文字、事件**全部复用**，一次布局就完事，代价小两个数量级。
    ///
    /// ★ 返回 true = 改完了（列对得上）；false = 当前画着的表和"现在的列"对不上
    ///   （刚换过班、列数变了），请调用方**整表重建**。
    /// </summary>
    public static bool RefitInPlace(Grid host, double availableWidth)
    {
        try
        {
            var sheet = Sheet;
            if (sheet is null || sheet.Students.Count == 0) return false;
            if (availableWidth <= 0) return true;      // 还没量出宽度：什么都不用做，等下一次

            var columns = DataColumns(sheet);
            if (columns.Count == 0) return false;

            // 列数对不上 = 这张表和现在的列不是同一套，改宽度只会画歪
            if (host.ColumnDefinitions.Count != columns.Count) return false;

            var bases = new double[columns.Count];
            for (var i = 0; i < columns.Count; i++) bases[i] = BaseWidth(columns[i].Key);

            var widths = FitWidths(bases, availableWidth);

            for (var i = 0; i < widths.Length; i++)
            {
                // ★ 只在真的变了时才赋值：不判断的话每帧都要触发一遍整表布局
                if (Math.Abs(host.ColumnDefinitions[i].Width.Value - widths[i]) > 0.5)
                {
                    host.ColumnDefinitions[i].Width = new GridLength(widths[i]);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            // 改不动就用最后那条路：整表重建（慢，但保证画对）
            StartupLog.WriteException("重算班级数据表的列宽失败（改为整表重画）", ex);
            return false;
        }
    }

    /// <summary>
    /// 把基准列宽调整成"正好铺满可用宽度"的一组宽度。
    ///
    /// ★ 宽度富裕 → 按比例摊开：表格铺满整块，右边不留一条空白。
    /// ★ 宽度不够 → 按比例一起压（不是把最后一列挤没）：目标仍然是"所有列都在一屏里"。
    ///   · 压到 <see cref="MinWidthDesign"/> 的列会被抬回下限（否则那一列只剩省略号）；
    ///   · 抬回来多占的地方，从"还宽裕的列"里按比例再扣回来。
    ///   · 极端情况（列特别多）实在放不下时，才会出现横向滚动条 —— 但至少每一列都还看得清。
    /// </summary>
    private static double[] FitWidths(double[] bases, double availableWidth)
    {
        var widths = (double[])bases.Clone();

        var total = 0.0;
        foreach (var width in widths) total += width;

        if (availableWidth <= 0 || total <= 0 || widths.Length == 0) return widths;

        // ① 富裕：按比例摊开，正好占满
        if (total < availableWidth)
        {
            var scale = availableWidth / total;
            for (var i = 0; i < widths.Length; i++) widths[i] *= scale;
            return widths;
        }

        // ② 不够：按比例压缩，再处理"低于下限"的列
        var min = UiScale.D(MinWidthDesign);
        var shrink = availableWidth / total;

        for (var i = 0; i < widths.Length; i++)
        {
            widths[i] = Math.Max(min, widths[i] * shrink);
        }

        var current = 0.0;
        foreach (var width in widths) current += width;

        var over = current - availableWidth;
        if (over <= 0) return widths;

        // 还有多少"可扣的余量"（每列超出下限的部分）
        var slack = 0.0;
        foreach (var width in widths) slack += Math.Max(0, width - min);

        if (slack <= 0) return widths;      // 全在下限了：横向滚动条是最后的办法

        for (var i = 0; i < widths.Length; i++)
        {
            var spare = Math.Max(0, widths[i] - min);
            widths[i] -= over * (spare / slack);
        }

        return widths;
    }

    /// <summary>这张表显示哪些列（见类注释）。</summary>
    private static List<(string Key, string Label)> DataColumns(QuantSheet sheet)
    {
        var list = new List<(string, string)>();

        foreach (var (key, label, type) in ClassQuant.FixedColumns)
        {
            if (type is "reason") continue;
            list.Add((key, label));
        }

        foreach (var col in sheet.Columns)
        {
            var key = ClassQuant.ColumnKey(col);
            if (key.Length == 0) continue;
            list.Add((key, ClassQuant.ColumnLabel(col)));
        }

        foreach (var (key, label, _) in ClassQuant.AutoColumns)
        {
            list.Add((key, label));
        }

        return list;
    }

    private static string[] LabelRow(IReadOnlyList<(string Key, string Label)> columns)
    {
        var values = new string[columns.Count];
        for (var i = 0; i < columns.Count; i++) values[i] = columns[i].Label;
        return values;
    }

    private static string[] ValueRow(JsonObject student, IReadOnlyList<(string Key, string Label)> columns)
    {
        var values = new string[columns.Count];
        for (var i = 0; i < columns.Count; i++) values[i] = CellText(student, columns[i].Key);
        return values;
    }

    /// <summary>一格的值。★ 总分与排名是算出来的列，按数字格式化；其余照表里的文字原样显示。</summary>
    private static string CellText(JsonObject student, string key)
    {
        if (key == ClassQuant.KeyTotal) return FormatScore(QuantSheet.CellNumber(student, key));

        if (key == ClassQuant.KeyRank)
        {
            var rank = QuantSheet.AsLong(student[key]);
            return rank > 0 ? rank.ToString(CultureInfo.InvariantCulture) : "-";
        }

        return QuantSheet.Cell(student, key);
    }

    /// <summary>分数显示：整数不带小数点（12 而不是 12.0），小数最多两位。</summary>
    private static string FormatScore(double value) =>
        value == Math.Floor(value) && Math.Abs(value) < 1e15
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>
    /// 加一行格子。边框规则与主表格**一模一样**：
    /// 最左那一列画左边线、表头画上边线，其余格子画右边线与下边线 ——
    /// 合起来就是一张完整的网格，不会出现双线。
    /// </summary>
    private static void AddRow(Grid host, string[] values, bool header, int rowIndex)
    {
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < values.Length; i++)
        {
            var cell = new Border
            {
                BorderThickness = new Thickness(i == 0 ? 1 : 0, header ? 1 : 0, 1, 1),
                BorderBrush = Line,
                Background = header ? HeaderBg : null,
                // ★ 内边距刻意收得很紧（4,1）：这一屏要"把全班的数据摆在一起"，
                //   格子四周每一像素都是"能多显示一行的本钱"。
                Padding = new Thickness(UiScale.D(4), UiScale.D(header ? 3 : 1), UiScale.D(4), UiScale.D(header ? 3 : 1)),
                Child = new TextBlock
                {
                    Text = values[i],
                    FontSize = UiScale.D(header ? HeadFontDesign : FontDesign),
                    FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                },
            };

            Grid.SetRow(cell, rowIndex);
            Grid.SetColumn(cell, i);
            host.Children.Add(cell);
        }
    }

    /// <summary>
    /// 按主题键取一支画刷，取不到就用中性灰兜底（透明度用来区分线 / 底色两种用途）。
    /// ★ 与 ClassQuantPage.ThemeBrush 是同一套做法：颜色全部来自主题资源，零写死颜色。
    /// ★ 桌面悬浮栏（HubDockWindow）也用它 —— 那张栏里的颜色同样不许写死。
    /// </summary>
    internal static SolidColorBrush ThemeBrush(string key, byte alpha)
    {
        try
        {
            if (Application.Current.Resources[key] is SolidColorBrush brush) return brush;
        }
        catch
        {
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Gray) { Opacity = alpha / 255.0 };
    }
}
