using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace HensieyeQuant.Models;

/// <summary>
/// 班级量化表（/api/class-shared 的 payload）。
///
/// ★ 架构要点：整张表以"不透明 JSON"形式持有（Root 原样保留），
///   只在渲染时做投影（Columns / Students）。
///   这样做的原因是——网页端未来新增任何字段，原生端写回时都不会丢，
///   从而杜绝"桌面端保存一次就把网页端数据吃掉一半"这类事故。
/// </summary>
public sealed class QuantSheet
{
    public string       ClassName        { get; set; } = "";
    public JsonObject?  Root             { get; private set; }
    public List<JsonObject> Columns      { get; private set; } = new();
    public List<JsonObject> Students     { get; private set; } = new();
    public int          StudentIdCounter { get; private set; }

    /// <summary>固定列（与网页端 FIXED_COLS 一致）</summary>
    public static readonly (string Key, string Label, bool Numeric)[] FixedColumns =
    {
        ("no",    "学号", false),
        ("name",  "姓名", false),
        ("dorm",  "宿舍", false),
        ("daily", "日常", true),
    };

    public static QuantSheet From(string className, JsonObject? raw)
    {
        var sheet = new QuantSheet { ClassName = className, Root = raw };
        if (raw is null) return sheet;

        sheet.StudentIdCounter = AsInt(raw["studentIdCounter"]);

        if (raw["customCols"] is JsonArray cols)
        {
            foreach (var node in cols)
            {
                if (node is JsonObject col) sheet.Columns.Add(col);
            }
        }

        if (raw["students"] is JsonArray rows)
        {
            foreach (var node in rows)
            {
                if (node is JsonObject row) sheet.Students.Add(row);
            }
        }

        // ★ 兜底：保证 id 计数器不小于现有学生的最大 id。
        //   老数据可能没有 studentIdCounter 字段（AsInt 读出来是 0），
        //   若直接沿用，下一次 AddStudent() 会从 1 重新发号，与已有学生 id 重复。
        //   而 marks.cells 的键是 "<学生id>|<列key>"，id 一重复，旧标记就会
        //   显示在新学生身上（现象：导入新名单后，以前的标记随机跑到某个人格子上）。
        foreach (var student in sheet.Students)
        {
            var id = AsInt(student["id"]);
            if (id > sheet.StudentIdCounter) sheet.StudentIdCounter = id;
        }

        return sheet;
    }

    public string ColumnLabel(JsonObject col) =>
        AsString(col["label"]) is { Length: > 0 } l ? l : AsString(col["key"]);

    /// <summary>
    /// 把任意 JSON 节点转成字符串。
    ///
    /// ★ 这里有个极易踩的坑：JsonNode.Parse() 产生的是 **JsonElement 包装**的 JsonValue，
    ///   对这种节点调用 TryGetValue&lt;string&gt;() / TryGetValue&lt;bool&gt;() 一律返回 false，
    ///   结果就是所有字段都被读成空串、所有 bool 都被读成 false，
    ///   整个应用会"看起来正常但数据全是空"。
    ///   所以必须先按 JsonElement 取，再退回按基础类型取。
    /// </summary>
    public static string AsString(JsonNode? node)
    {
        if (node is null) return "";

        if (node is JsonValue value)
        {
            if (value.TryGetValue<JsonElement>(out var element))
            {
                return element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString() ?? "",
                    JsonValueKind.Number => element.GetRawText(),
                    JsonValueKind.True   => "true",
                    JsonValueKind.False  => "false",
                    JsonValueKind.Null   => "",
                    _                    => element.GetRawText(),
                };
            }
            if (value.TryGetValue<string>(out var s)) return s ?? "";
            if (value.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (value.TryGetValue<double>(out var d))
            {
                return d == Math.Floor(d) && Math.Abs(d) < 1e15
                    ? ((long)d).ToString(CultureInfo.InvariantCulture)
                    : d.ToString("0.##", CultureInfo.InvariantCulture);
            }
        }

        return node.ToJsonString();
    }

    public static bool AsBool(JsonNode? node)
    {
        var s = AsString(node);
        return s == "true" || s == "True" || s == "1";
    }

    public static long AsLong(JsonNode? node)
    {
        var s = AsString(node);
        if (s.Length == 0) return 0;
        if (long.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var l)) return l;
        if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return (long)d;
        return 0;
    }

    public static int AsInt(JsonNode? node) => (int)AsLong(node);

    /// <summary>读取一行里的某个字段（缺字段返回空串，绝不抛异常）</summary>
    public static string Cell(JsonObject? row, string key) =>
        row is null ? "" : AsString(row[key]);

    /// <summary>读取数值字段，非数字按 0 处理（与网页端 toNumber 的容错一致）</summary>
    public static double CellNumber(JsonObject? row, string key)
    {
        var s = Cell(row, key);
        if (string.IsNullOrWhiteSpace(s)) return 0;
        return double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    // ============================================================
    //  可变操作（增删行 / 增删改列 / 排序）
    //
    //  ★ System.Text.Json.Nodes 里一个节点只能有一个父节点，所以
    //    Columns / Students 列表是唯一的事实来源，真正写进 Root 时统一 DeepClone。
    //    AddXxx 返回的就是列表里存活的那个引用。
    // ============================================================
    public void SetStudentIdCounter(int value) => StudentIdCounter = value;

    /// <summary>
    /// 清空全班学生：删掉所有学生行、把 id 计数器归零，
    /// 并清掉所有**按学生 id 存放**的格子标记（颜色 / 贴纸 / 手绘）。
    ///
    /// ★ 为什么必须一起清标记：
    ///   marks.cells 的键是 "学生id|列key"。计数器归零后，下一次
    ///   AddStudent() 又从 1 开始发 id，新学生就会与旧标记里的 id 撞上，
    ///   表现为"导入新名单后，以前的标记随机跑到某个新学生身上"。
    ///   表头标记（header）按列 key 存、与具体学生无关，保留不动。
    /// </summary>
    public void ClearStudents()
    {
        Students.Clear();
        StudentIdCounter = 0;

        var marks = MarksRoot(false);
        if (marks is null) return;

        // 颜色：marks.cells
        if (marks["cells"] is JsonObject colorCells) colorCells.Clear();

        // 贴纸 / 手绘：marks.stickers.cells、marks.ink.cells
        foreach (var groupName in new[] { "stickers", "ink" })
        {
            if (marks[groupName] is JsonObject group && group["cells"] is JsonObject cells)
                cells.Clear();
        }
    }

    private static string RandomSuffix()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        var chars = new char[5];
        for (var i = 0; i < chars.Length; i++) chars[i] = alphabet[Random.Shared.Next(alphabet.Length)];
        return new string(chars);
    }

    /// <summary>新增一个学生行。网页端 addStudent() 的等价实现。</summary>
    public JsonObject AddStudent()
    {
        StudentIdCounter++;
        var student = new JsonObject
        {
            ["id"] = StudentIdCounter,
            ["no"] = "",
            ["name"] = "",
            ["dorm"] = "",
            ["daily"] = 0,
            ["reason"] = "",        // 缘由（含加减分缘由）
            ["comment"] = "",       // 表现评价（老师自己写）
            ["rating"] = ClassQuant.DefaultRating,   // 评价等级
            ["red"] = false,        // 手动整行标红
            [ClassQuant.KeyTotal] = 0,
            [ClassQuant.KeyRank] = 0,
        };

        // 自定义列按类型给初值：文本列空串，计分列数字 0（与网页端一致）
        foreach (var col in Columns)
        {
            var key = ClassQuant.ColumnKey(col);
            if (key.Length == 0) continue;
            if (ClassQuant.IsTextColumn(col)) student[key] = "";
            else student[key] = 0;
        }

        Students.Add(student);
        return student;
    }

    public void RemoveStudent(JsonObject student) => Students.Remove(student);

    /// <summary>新增自定义列。键名格式与网页端一致：custom_&lt;时间戳&gt;_&lt;随机串&gt;</summary>
    public JsonObject AddCustomColumn(string label, bool textMode)
    {
        var key = "custom_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" + RandomSuffix();
        var col = new JsonObject
        {
            ["key"] = key,
            ["label"] = label,
            ["type"] = ClassQuant.CustomType,
            ["className"] = "col-custom",
            ["textMode"] = textMode,
        };
        Columns.Add(col);

        foreach (var student in Students)
        {
            if (textMode) student[key] = "";
            else student[key] = 0;
        }
        return col;
    }

    /// <summary>重命名自定义列。标签以 '*' 开头即视为文本列，会同步 textMode。</summary>
    public void RenameCustomColumn(string key, string newLabel)
    {
        foreach (var col in Columns)
        {
            if (ClassQuant.ColumnKey(col) != key) continue;
            col["label"] = newLabel;
            col["textMode"] = newLabel.StartsWith("*", StringComparison.Ordinal);
            return;
        }
    }

    /// <summary>删除自定义列，同时清掉所有学生行上的该字段</summary>
    public void RemoveCustomColumn(string key)
    {
        for (var i = 0; i < Columns.Count; i++)
        {
            if (ClassQuant.ColumnKey(Columns[i]) != key) continue;
            Columns.RemoveAt(i);
            break;
        }
        ClassQuant.RemoveColumnFromStudents(Students, key);
    }

    /// <summary>复刻网页端 loadColOrder()：按保存的 key 顺序重排自定义列，缺失的补到末尾</summary>
    public void ApplyColumnOrder(IEnumerable<string>? savedKeys)
    {
        if (savedKeys is null) return;
        var saved = savedKeys.ToList();
        if (saved.Count == 0) return;

        var byKey = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var col in Columns)
        {
            var key = ClassQuant.ColumnKey(col);
            if (key.Length > 0) byKey[key] = col;
        }

        var ordered = new List<JsonObject>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in saved)
        {
            if (byKey.TryGetValue(key, out var col) && used.Add(key)) ordered.Add(col);
        }
        // 补齐保存记录里没有的列（新增的列追加到末尾）
        foreach (var col in Columns)
        {
            var key = ClassQuant.ColumnKey(col);
            if (!used.Contains(key)) { used.Add(key); ordered.Add(col); }
        }

        Columns.Clear();
        Columns.AddRange(ordered);
    }

    /// <summary>复刻网页端 loadRowOrder()：按保存的 id 顺序重排学生，未记录的补到末尾</summary>
    public void ApplyRowOrder(IEnumerable<long>? savedIds)
    {
        if (savedIds is null) return;
        var ids = savedIds.ToList();
        if (ids.Count == 0) return;

        var byId = new Dictionary<long, JsonObject>();
        foreach (var student in Students)
        {
            byId[AsLong(student["id"])] = student;
        }

        var ordered = new List<JsonObject>();
        var used = new HashSet<long>();
        foreach (var id in ids)
        {
            if (byId.TryGetValue(id, out var student) && used.Add(id)) ordered.Add(student);
        }
        // 剩下没排到的按原顺序追加到末尾
        foreach (var student in Students)
        {
            var id = AsLong(student["id"]);
            if (!used.Contains(id)) ordered.Add(student);
        }

        Students.Clear();
        Students.AddRange(ordered);
    }

    public List<string> ColumnKeys() =>
        Columns.Select(ClassQuant.ColumnKey).Where(k => k.Length > 0).ToList();

    /// <summary>
    /// 学生行的副本数组。
    /// 提交给 /api/class-cells 用 —— 任课老师/班级查视只该提交这个，
    /// 考核项（常量）由服务端说了算。
    /// </summary>
    public JsonArray StudentsArray()
    {
        var arr = new JsonArray();
        foreach (var student in Students) arr.Add(student.DeepClone());
        return arr;
    }

    public List<long> StudentIds() => Students.Select(s => AsLong(s["id"])).ToList();

    // ============================================================
    //  标记（老师端逐格上色）
    // ------------------------------------------------------------
    //  存在 sheet 顶层的 "marks" 里，形状：
    //      marks.header.<列key>              = "#RRGGBB"   表头那一格（学号 / 姓名 / …）
    //      marks.cells."<学生id>|<列key>"    = "#RRGGBB"   表体里的某一格
    //
    //  ★ 为什么放顶层、而不是塞进每个学生对象里：
    //    表头那一行不属于任何学生，顶层是唯一能同时放下"表头颜色"与"格子颜色"的地方。
    //  ★ 为什么这样存不会丢：Root 就是服务端发来的那一份原始对象，
    //    保存时 ToPayload() 直接把它交回去（见下方），
    //    服务端也是整份 JSON 原样存取（app/api.py 与 app/xlsx.py 的隐藏 meta 表）。
    // ============================================================

    private JsonObject? MarksRoot(bool create)
    {
        if (Root is null)
        {
            if (!create) return null;
            Root = new JsonObject();
        }

        if (Root["marks"] is JsonObject marks) return marks;
        if (!create) return null;

        marks = new JsonObject();
        Root["marks"] = marks;
        return marks;
    }

    private static JsonObject? MarksBucket(JsonObject root, string name, bool create)
    {
        if (root[name] is JsonObject bucket) return bucket;
        if (!create) return null;

        bucket = new JsonObject();
        root[name] = bucket;
        return bucket;
    }

    /// <summary>表头某一列的颜色；没设过返回空串。</summary>
    public string GetHeaderMark(string colKey)
    {
        var marks = MarksRoot(false);
        return marks is null ? "" : AsString(MarksBucket(marks, "header", false)?[colKey]);
    }

    /// <summary>给表头某一列上色；color 为空表示清除该标记。</summary>
    public void SetHeaderMark(string colKey, string color)
    {
        var marks = MarksRoot(true);
        if (marks is null) return;

        var bucket = MarksBucket(marks, "header", true);
        if (bucket is null) return;

        if (string.IsNullOrEmpty(color)) bucket.Remove(colKey);
        else bucket[colKey] = color;
    }

    /// <summary>表体某一格（学生 + 列）的颜色；没设过返回空串。</summary>
    public string GetCellMark(long studentId, string colKey)
    {
        var marks = MarksRoot(false);
        if (marks is null) return "";

        var bucket = MarksBucket(marks, "cells", false);
        return bucket is null ? "" : AsString(bucket[CellMarkKey(studentId, colKey)]);
    }

    /// <summary>给表体某一格上色；color 为空表示清除该标记。</summary>
    public void SetCellMark(long studentId, string colKey, string color)
    {
        var marks = MarksRoot(true);
        if (marks is null) return;

        var bucket = MarksBucket(marks, "cells", true);
        if (bucket is null) return;

        var key = CellMarkKey(studentId, colKey);
        if (string.IsNullOrEmpty(color)) bucket.Remove(key);
        else bucket[key] = color;
    }

    /// <summary>表体格子的键：学生 id + 列 key（两者都不会重复）。</summary>
    public static string CellMarkKey(long studentId, string colKey) => studentId + "|" + colKey;

    // ============================================================
    //  贴纸（2026-10-15 新增：老师往格子上贴一个小图标 —— "小红花 / 星星"那种）
    // ------------------------------------------------------------
    //  形状与颜色标记**完全平行**，只是挪到 marks 下面另一个桶：
    //      marks.stickers.header.<列key>            = "⭐"   表头那一格
    //      marks.stickers.cells."<学生id>|<列key>"  = "⭐"   表体里的某一格
    //
    //  ★ 为什么另开一个桶、而不是跟颜色共用一个：
    //    颜色和贴纸**要能同时存在** —— 一个格子可以既是粉色、又贴着一朵小红花。
    //    塞进同一个键的话，后贴的会把先前的顶掉。
    //  ★ 存的是**贴纸本身那个字符**（不是"第几号贴纸"这种 id）：
    //    自解释 —— 将来换一套贴纸，以前贴过的东西照样画得出来，不会变空格子。
    //  ★ 老数据里没有这个桶：读的时候 create=false 直接返回空串，天然兜底、零迁移。
    //  ★ 落盘 / 同步**一个字都不用改**：marks 在 Root 顶层，跟着整张表的 JSON 走。
    // ============================================================

    /// <summary>表头某一列的贴纸；没贴过返回空串。</summary>
    public string GetHeaderSticker(string colKey)
    {
        var marks = MarksRoot(false);
        var stickers = marks is null ? null : MarksBucket(marks, "stickers", false);
        return stickers is null ? "" : AsString(MarksBucket(stickers, "header", false)?[colKey]);
    }

    /// <summary>给表头某一列贴纸；sticker 为空表示揭掉。</summary>
    public void SetHeaderSticker(string colKey, string sticker)
    {
        var marks = MarksRoot(true);
        if (marks is null) return;

        var stickers = MarksBucket(marks, "stickers", true);
        var bucket = stickers is null ? null : MarksBucket(stickers, "header", true);
        if (bucket is null) return;

        if (string.IsNullOrEmpty(sticker)) bucket.Remove(colKey);
        else bucket[colKey] = sticker;
    }

    /// <summary>表体某一格（学生 + 列）的贴纸；没贴过返回空串。</summary>
    public string GetCellSticker(long studentId, string colKey)
    {
        var marks = MarksRoot(false);
        var stickers = marks is null ? null : MarksBucket(marks, "stickers", false);
        if (stickers is null) return "";

        var bucket = MarksBucket(stickers, "cells", false);
        return bucket is null ? "" : AsString(bucket[CellMarkKey(studentId, colKey)]);
    }

    /// <summary>给表体某一格贴纸；sticker 为空表示揭掉。</summary>
    public void SetCellSticker(long studentId, string colKey, string sticker)
    {
        var marks = MarksRoot(true);
        if (marks is null) return;

        var stickers = MarksBucket(marks, "stickers", true);
        var bucket = stickers is null ? null : MarksBucket(stickers, "cells", true);
        if (bucket is null) return;

        var key = CellMarkKey(studentId, colKey);
        if (string.IsNullOrEmpty(sticker)) bucket.Remove(key);
        else bucket[key] = sticker;
    }

    // ============================================================
    //  手绘（2026-10-15 新增：老师拿笔在格子里写字 / 画圈 / 涂两笔）
    // ------------------------------------------------------------
    //  形状与颜色标记、贴纸**完全平行**，挪到 marks 下面第三个桶：
    //      marks.ink.header.<列key>            = [ 一笔, 一笔, … ]  表头那一格
    //      marks.ink.cells."<学生id>|<列key>"  = [ 一笔, 一笔, … ]  表体里的某一格
    //
    //  一笔的形状：  { "c": "#RRGGBB", "w": 4, "p": [x1,y1,x2,y2,…] }
    //      · c = 笔的颜色；w = 笔的粗细；p = 笔迹上的点，**两个一组**（x、y 成对）。
    //      · ★ 坐标是 **0~1 的归一化值**（相对格子自身的宽高）——
    //        所以同一个格子在窗口大小变了、表格缩放了、换台电脑打开了，
    //        笔迹都落在**同一个相对位置**上，不会因为格子变宽变窄而跑偏。
    //
    //  ★ 为什么另开一个桶、而不是跟颜色 / 贴纸共用：
    //    一个格子可以既是粉色底、又贴着小红花、上面还写着一行字 —— 三件事互不相干。
    //  ★ 老数据里没有这个桶：读的时候 create=false 直接返回 null，天然兜底、零迁移。
    //  ★ 落盘 / 同步**一个字都不用改**：marks 在 Root 顶层，跟着整张表的 JSON 走
    //    （客户端 ToPayload → /api/v2/class/sheet → 服务端原样存取）。
    // ============================================================

    /// <summary>表头某一列的手绘笔迹；没画过返回 null。</summary>
    public JsonArray? GetHeaderInk(string colKey)
    {
        var marks = MarksRoot(false);
        var ink = marks is null ? null : MarksBucket(marks, "ink", false);
        if (ink is null) return null;

        return MarksBucket(ink, "header", false)?[colKey] as JsonArray;
    }

    /// <summary>
    /// 给表头某一列记下笔迹；strokes 为 null / 空数组 = 把这一格的画**全部擦掉**。
    /// ★ 存进去的是**副本**：调用方（绘制面板）手里那份继续改它的，互不影响。
    /// </summary>
    public void SetHeaderInk(string colKey, JsonArray? strokes)
    {
        var marks = MarksRoot(true);
        if (marks is null) return;

        var ink = MarksBucket(marks, "ink", true);
        var bucket = ink is null ? null : MarksBucket(ink, "header", true);
        if (bucket is null) return;

        if (strokes is null || strokes.Count == 0) bucket.Remove(colKey);
        else bucket[colKey] = strokes.DeepClone();
    }

    /// <summary>表体某一格（学生 + 列）的手绘笔迹；没画过返回 null。</summary>
    public JsonArray? GetCellInk(long studentId, string colKey)
    {
        var marks = MarksRoot(false);
        var ink = marks is null ? null : MarksBucket(marks, "ink", false);
        if (ink is null) return null;

        return MarksBucket(ink, "cells", false)?[CellMarkKey(studentId, colKey)] as JsonArray;
    }

    /// <summary>给表体某一格记下笔迹；strokes 为 null / 空数组 = 把这一格的画**全部擦掉**。</summary>
    public void SetCellInk(long studentId, string colKey, JsonArray? strokes)
    {
        var marks = MarksRoot(true);
        if (marks is null) return;

        var ink = MarksBucket(marks, "ink", true);
        var bucket = ink is null ? null : MarksBucket(ink, "cells", true);
        if (bucket is null) return;

        var key = CellMarkKey(studentId, colKey);
        if (strokes is null || strokes.Count == 0) bucket.Remove(key);
        else bucket[key] = strokes.DeepClone();
    }

    /// <summary>座位表布局（教师端编辑器写入；随整张表 JSON 同步，网页端可忽略）。</summary>
    public void SetSeatMapNode(JsonNode? node)
    {
        Root ??= new JsonObject();
        if (node is null) Root.Remove(SeatMapRootKey);
        else Root[SeatMapRootKey] = node.DeepClone();
    }

    public JsonNode? GetSeatMapNode() => Root?[SeatMapRootKey];

    public const string SeatMapRootKey = "seatMap";

    /// <summary>保存/导出前把当前状态写回 Root，返回可直接 POST 的 data 对象</summary>
    public JsonObject ToPayload()
    {
        var cols = new JsonArray();
        foreach (var col in Columns) cols.Add(col.DeepClone());

        var rows = new JsonArray();
        foreach (var student in Students) rows.Add(student.DeepClone());

        Root ??= new JsonObject();
        Root["className"] = ClassName;
        Root["customCols"] = cols;
        Root["students"] = rows;
        Root["studentIdCounter"] = StudentIdCounter;
        return Root;
    }
}

/// <summary>
/// 统一的 JSON 取值小工具：服务端字段缺失/类型不符时一律安全降级。
/// 全部经由 QuantSheet.AsString 走一遍字符串转换，这样 JsonElement 包装值与
/// 程序内构造的 JsonValue 都能正确读取（见 AsString 的说明）。
/// </summary>
public static class JsonHelp
{
    public static bool GetBool(JsonObject? o, string key) =>
        o is not null && QuantSheet.AsBool(o[key]);

    public static string GetString(JsonObject? o, string key) =>
        o is null ? "" : QuantSheet.AsString(o[key]);

    /// <summary>取字符串，空/缺失时用兜底值（登录响应里 access 之类要保留旧值的场景）。</summary>
    public static string GetString(JsonObject? o, string key, string fallback)
    {
        var value = GetString(o, key);
        return value.Length > 0 ? value : fallback;
    }

    public static long GetLong(JsonObject? o, string key) =>
        o is null ? 0 : QuantSheet.AsLong(o[key]);

    /// <summary>取整数，字段不存在时用兜底值（注意：字段存在且为 0 时返回 0，不会退回兜底）。</summary>
    public static long GetLong(JsonObject? o, string key, long fallback)
    {
        if (o is null || o[key] is null) return fallback;
        return QuantSheet.AsLong(o[key]);
    }

    public static JsonObject? GetObject(JsonObject? o, string key) =>
        o is not null && o[key] is JsonObject sub ? sub : null;

    public static JsonArray? GetArray(JsonObject? o, string key) =>
        o is not null && o[key] is JsonArray arr ? arr : null;
}
