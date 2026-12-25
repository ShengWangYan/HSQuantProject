using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// 班级量化表的数据层。
///
/// ★ 服务器上的那一份是唯一事实来源，落点与服务端一致：
///     Data/classes/&lt;账号&gt;/&lt;班级&gt;.json    表数据（真身）
///     Data/classes/&lt;账号&gt;/&lt;班级&gt;.xlsx    表格文件（服务端每次保存原地重写）
///     Data/classes/&lt;账号&gt;/prefs.json        列序 / 行序 / 当前班级
///
/// ★ 本机只留一份缓存（%LOCALAPPDATA%\HensieyeQuant\data\accounts\&lt;账号&gt;\），
///   它解决三件事：
///     ① 保存前先写本机 —— 断网、崩溃都不会丢用户刚敲进去的数
///     ② 断网时照常能打开看、能改，联网后自动写回服务器
///     ③ 升级上来的老表：服务端还没有这张表时把它**上传一次**
///
/// ★ 冲突不静默覆盖：服务端把两边版本都留着，界面把本机未落地的改动
///   叠到服务端最新版上再存（见 ClassQuantPage.MergeConflictAsync）。
///   直接覆盖等于替用户丢掉一半数据，这个取舍不能替别人做。
/// </summary>
public sealed class ClassSheetStore
{
    public const string KeyColOrder = "col_order";
    public const string KeyRowOrder = "row_order";
    public const string KeyCurrentClass = "current_class";

    /// <summary>
    /// 整张表的列顺序（含固定列 / 自定义列 / 总分排名，按用户拖出来的顺序）。
    /// 与 KeyColOrder 的区别：col_order 只管自定义列，view_order 记录的是"眼睛看到的那一整排列"。
    /// </summary>
    public const string KeyViewOrder = "view_order";

    /// <summary>被删掉的列（含固定列与总分/排名）。数据仍在 JSON 里，随时可以恢复。</summary>
    public const string KeyHiddenCols = "hidden_cols";

    /// <summary>
    /// 列名覆盖：固定列（学号/姓名/宿舍/日常）允许改名，但**只改显示名**，
    /// 数据的键不动 —— 否则历史数据和服务器上的 Excel 会全乱。
    /// </summary>
    public const string KeyColLabels = "col_labels";

    /// <summary>服务端与本机都还没有表时使用的名字。</summary>
    public const string DefaultClassName = "我的班级";

    /// <summary>老数据里可能存着"未选择"，读到它一律当成没设置。</summary>
    public const string NotSelected = "未选择";

    private readonly AuthApi _api;

    /// <summary>内存里的偏好缓存，同时作为本机缓存写入源。</summary>
    private JsonObject? _prefs;

    public ClassSheetStore(AuthApi api) => _api = api;

    private string PrefsPath =>
        LocalData.PrefsPath(_api.Session?.Username ?? LocalData.Account);

    // ============================================================
    //  结果类型
    // ============================================================
    public sealed class LoadResult
    {
        public QuantSheet? Sheet { get; init; }
        public string Rev { get; init; } = "";

        /// <summary>网络不可用，用的是本机缓存。</summary>
        public bool Offline { get; init; }

        /// <summary>服务端明确报错（不是网络不通），例如接口不存在、服务器还没更新。</summary>
        public string Error { get; init; } = "";

        /// <summary>服务端原本没有这张表，把本机的表上传了一次。</summary>
        public bool UploadedLocal { get; init; }
    }

    public sealed class SaveResult
    {
        /// <summary>服务端已接受这一版。</summary>
        public bool Ok { get; init; }

        /// <summary>服务端上有更新的版本，客户端会拿它做自动合并。</summary>
        public bool Conflict { get; init; }

        /// <summary>网络不可用：改动已写进本机缓存，稍后会自动重试。</summary>
        public bool Deferred { get; init; }

        /// <summary>服务端明确拒绝（不是网络不通）：必须让用户看见，否则他会以为已经存好了。</summary>
        public bool Failed { get; init; }

        public string Rev { get; init; } = "";

        /// <summary>冲突时服务端那一版。</summary>
        public QuantSheet? ServerSheet { get; init; }

        public string Message { get; init; } = "";
    }

    // ============================================================
    //  偏好
    // ============================================================
    public async Task<JsonObject?> LoadPreferencesAsync(CancellationToken ct = default)
    {
        var local = LocalData.ReadObject(PrefsPath) ?? new JsonObject();

        var result = await _api.GetPrefsAsync(ct).ConfigureAwait(true);
        if (!result.Ok || result.Body is null)
        {
            // 断网 / 未登录：用本机缓存，界面照常工作
            _prefs = local;
            return _prefs;
        }

        var server = JsonHelp.GetObject(result.Body, "prefs");
        if (server is not null && server.Count > 0)
        {
            _prefs = server.DeepClone() as JsonObject ?? new JsonObject();
            LocalData.Write(PrefsPath, _prefs);
            return _prefs;
        }

        // 服务端还是空的（第一次用这套账号体系）：把本机偏好搬上去，
        // 否则用户升级后会发现列顺序、行顺序全"复原"了。
        _prefs = local;
        if (local.Count > 0)
        {
            foreach (var pair in local.ToList())
            {
                await _api.SavePrefAsync(pair.Key, pair.Value, ct).ConfigureAwait(true);
            }
        }
        return _prefs;
    }

    public async Task<bool> SavePreferenceAsync(string key, object? value, CancellationToken ct = default)
    {
        // 先更新内存与本机缓存（离线也不丢），再上报服务器
        _prefs ??= LocalData.ReadObject(PrefsPath) ?? new JsonObject();
        _prefs[key] = value switch
        {
            null => null,
            JsonNode node => node.DeepClone(),
            _ => System.Text.Json.JsonSerializer.SerializeToNode(value),
        };
        LocalData.Write(PrefsPath, _prefs);

        var result = await _api.SavePrefAsync(key, value, ct).ConfigureAwait(true);
        return result.Ok;
    }

    // ============================================================
    //  这张表叫什么
    // ============================================================
    /// <summary>
    /// 决定软件维护哪张表。优先级：
    ///   ① 偏好里的"当前班级"（升级上来的老用户就在这一步接上）
    ///   ② 服务器上已有的第一张表
    ///   ③ 本机缓存里已有的第一张表（断网时用）
    ///   ④ 全新账号 → 默认名字
    /// 结果只取决于这个账号自己的数据，所以每次启动都稳定。
    /// </summary>
    public async Task<string> ResolveClassNameAsync(JsonObject? prefs, CancellationToken ct = default)
    {
        var current = QuantSheet.AsString(prefs?[KeyCurrentClass]).Trim();
        if (current.Length > 0 && current != NotSelected) return current;

        var listed = await _api.GetAsync("/api/v2/class/list", ct).ConfigureAwait(true);
        if (listed.Ok && JsonHelp.GetArray(listed.Body, "classes") is { } classes)
        {
            foreach (var node in classes)
            {
                if (node is not JsonObject item) continue;
                var name = JsonHelp.GetString(item, "className").Trim();
                if (name.Length > 0) return name;
            }
        }

        foreach (var fileName in LocalData.ExistingClasses())
        {
            // 文件名是清洗过的（"103班"），界面上习惯写"103 班"
            var digits = new string(fileName.Where(char.IsAsciiDigit).ToArray());
            return digits.Length > 0 ? digits + " 班" : fileName;
        }

        return DefaultClassName;
    }

    // ============================================================
    //  读表
    // ============================================================
    public async Task<LoadResult> LoadSheetAsync(string className, CancellationToken ct = default)
    {
        var result = await _api.GetSheetAsync(className, ct).ConfigureAwait(true);

        if (result.Ok && result.Body is not null)
        {
            var rev = JsonHelp.GetString(result.Body, "rev");
            var data = JsonHelp.GetObject(result.Body, "data");

            if (data is not null)
            {
                var owned = data.DeepClone() as JsonObject ?? new JsonObject();
                LocalData.Write(LocalData.ClassPath(className), owned);
                return new LoadResult { Sheet = QuantSheet.From(className, owned.DeepClone() as JsonObject), Rev = rev };
            }

            // 服务端还没有这张表 → 把本机已有的表上传一次（老用户迁移）
            var local = LocalData.ReadObject(LocalData.ClassPath(className));
            if (local is not null)
            {
                var upload = await _api.SaveSheetAsync(className, local, "", ct).ConfigureAwait(true);
                if (upload.Ok)
                {
                    return new LoadResult
                    {
                        Sheet = QuantSheet.From(className, local.DeepClone() as JsonObject),
                        Rev = JsonHelp.GetString(upload.Body, "rev"),
                        UploadedLocal = true,
                    };
                }
            }

            return new LoadResult { Sheet = QuantSheet.From(className, new JsonObject()), Rev = "" };
        }

        // 没读到账号里的表：退回本机缓存，用户照常能看能改。
        // 但要分清两种原因，别把"服务端报错"说成"网络不可用"：
        //   Offline=true  → 真的连不上，提示等联网
        //   Error=…       → 服务端明确回了错误（例如接口 404：服务器还没更新），
        //                   这种必须原样告诉用户，否则他永远不知道问题出在哪
        var cached = LocalData.ReadObject(LocalData.ClassPath(className));
        return new LoadResult
        {
            Sheet = QuantSheet.From(className, cached?.DeepClone() as JsonObject ?? new JsonObject()),
            Rev = "",
            Offline = result.Offline,
            Error = result.Offline ? "" : Describe(result),
        };
    }

    /// <summary>把服务端的拒绝原因说清楚（带上状态码，便于对照服务器版本）。</summary>
    private static string Describe(ApiResult result)
    {
        var message = result.Message.Length > 0 ? result.Message : "服务端没有说明原因";
        if (result.Status == 404)
        {
            return message + "（HTTP 404）";
        }
        if (result.Status == 401)
        {
            return "登录状态已失效，请重新登录";
        }
        return message + "（HTTP " + result.Status + "）";
    }

    /// <summary>只取指纹（几字节），用于后台判断"别处有没有改过"。</summary>
    public async Task<string> FetchRevAsync(string className, CancellationToken ct = default)
    {
        var result = await _api.GetSheetRevAsync(className, ct).ConfigureAwait(true);
        if (!result.Ok) return "";
        return JsonHelp.GetString(result.Body, "rev");
    }

    // ============================================================
    //  写表
    // ============================================================
    /// <summary>
    /// 保存整张表。baseRev 传"上次读到的指纹"。
    ///
    /// 顺序是刻意的：**先写本机缓存再发请求** ——
    /// 网络卡住、进程被杀，用户刚敲的数都还在本机，不会出现"界面里改了、重启就没了"。
    /// </summary>
    public async Task<SaveResult> SaveSheetAsync(QuantSheet? sheet, string baseRev,
        CancellationToken ct = default)
    {
        if (sheet is null) return new SaveResult { Message = "没有要保存的内容" };

        var payload = sheet.ToPayload();
        LocalData.Write(LocalData.ClassPath(sheet.ClassName), payload.DeepClone() as JsonObject);

        var result = await _api.SaveSheetAsync(sheet.ClassName, payload, baseRev, ct).ConfigureAwait(true);

        if (result.Ok)
        {
            return new SaveResult { Ok = true, Rev = JsonHelp.GetString(result.Body, "rev") };
        }

        if (result.Status == 409)
        {
            var serverData = JsonHelp.GetObject(result.Body, "data");
            return new SaveResult
            {
                Conflict = true,
                Rev = JsonHelp.GetString(result.Body, "rev"),
                ServerSheet = serverData is null
                    ? null
                    : QuantSheet.From(sheet.ClassName, serverData.DeepClone() as JsonObject),
                Message = result.Message,
            };
        }

        if (result.Offline)
        {
            // 真的连不上：本机缓存已经写了，等下次自动保存重试
            return new SaveResult
            {
                Deferred = true,
                Message = result.Message.Length > 0 ? result.Message : "网络暂时不可用",
            };
        }

        // ★ 服务端明确拒绝（不是网络问题）：不能说成"网络不可用"，
        //   否则用户会以为改动"等联网就好"，其实服务器根本没收到。
        return new SaveResult { Failed = true, Message = Describe(result) };
    }

    // ============================================================
    //  导出 Excel（本机渲染，见 XlsxWriter）
    //  列顺序 = 固定列 + 自定义列 + 自动列
    // ============================================================
    /// <summary>导出格式。</summary>
    public enum ExportFormat
    {
        Xlsx,
        Xls,
        Csv,
        Docx,
    }

    /// <summary>整理好的一张"导出用表格"：列名、数据行、数值列/强调列下标、总计。</summary>
    public sealed record ExportGrid(
        string ClassName,
        List<string> Header,
        List<object?[]> Rows,
        List<int> NumberCols,
        List<int> EmphasisCols,
        double TotalSum);

    /// <summary>
    /// 把一张班级表整理成导出用的表格。
    ///
    /// ★ 四种导出格式（xlsx / xls / csv / docx）**全都走这里** ——
    ///   所以换个格式不会换数据：列顺序、数值判定、总计完全一致。
    /// ★ 没有学生时返回 null，调用方据此提示"没有数据可导出"。
    /// </summary>
    public ExportGrid? BuildGrid(QuantSheet? sheet)
    {
        if (sheet is null || sheet.Students.Count == 0) return null;

        var className = string.IsNullOrWhiteSpace(sheet.ClassName) ? DefaultClassName : sheet.ClassName;

        // ★ 列顺序与服务器上那个 Excel、以及软件里那张表完全一致：
        //     常量列（学号/姓名/宿舍/日常）→ 自定义考核项 → 总分/排名 → 缘由
        //   「缘由」按要求放在最右侧。
        var cols = new List<(string Key, string Label, string Type)>();
        foreach (var col in ClassQuant.FixedColumns)
        {
            if (col.Key == ClassQuant.KeyReason) continue;
            cols.Add(col);
        }
        foreach (var col in sheet.Columns)
        {
            cols.Add((ClassQuant.ColumnKey(col), ClassQuant.ColumnLabel(col), ClassQuant.CustomType));
        }
        cols.AddRange(ClassQuant.AutoColumns);
        foreach (var col in ClassQuant.FixedColumns)
        {
            if (col.Key != ClassQuant.KeyReason) continue;
            cols.Add(col);
        }

        var header = cols.Select(c => c.Label).ToList();

        var rows = new List<object?[]>();
        double totalSum = 0;

        foreach (var student in sheet.Students)
        {
            var line = new object?[cols.Count];
            for (var i = 0; i < cols.Count; i++)
            {
                var col = cols[i];

                if (col.Type == "auto-total")
                {
                    line[i] = QuantSheet.CellNumber(student, ClassQuant.KeyTotal);
                }
                else if (col.Type == "auto-rank")
                {
                    var raw = student[ClassQuant.KeyRank];
                    line[i] = raw is null ? "" : QuantSheet.AsLong(raw);
                }
                else if (IsNumericColumn(col.Type, col.Label))
                {
                    // 数值列导出成真正的数字，Excel 里可以直接求和/排序
                    var value = ClassQuant.ParseFloatLike(student[col.Key]);
                    if (double.IsNaN(value)) line[i] = "";
                    else line[i] = value;
                }
                else
                {
                    var raw = student[col.Key];
                    line[i] = raw is null ? "" : QuantSheet.AsString(raw);
                }
            }
            rows.Add(line);
            totalSum += QuantSheet.CellNumber(student, ClassQuant.KeyTotal);
        }

        var numberCols = new List<int>();
        var emphasisCols = new List<int>();
        for (var i = 0; i < cols.Count; i++)
        {
            var col = cols[i];
            if (col.Type == "auto-total")
            {
                numberCols.Add(i);
                emphasisCols.Add(i);
            }
            else if (col.Type == "number")
            {
                numberCols.Add(i);
            }
            else if (col.Type == ClassQuant.CustomType && !IsTextLabel(col.Label))
            {
                numberCols.Add(i);
            }
        }

        return new ExportGrid(className, header, rows, numberCols, emphasisCols, totalSum);
    }

    /// <summary>按指定格式导出。返回 null 表示没有可导出的数据。</summary>
    public Task<byte[]?> ExportAsAsync(QuantSheet? sheet, ExportFormat format, CancellationToken ct = default)
    {
        var grid = BuildGrid(sheet);
        if (grid is null) return Task.FromResult<byte[]?>(null);

        var title = "量化表　" + grid.ClassName;
        var meta = "班级：" + grid.ClassName + "　｜　学生数：" + grid.Rows.Count
                 + "　｜　总分合计：" + FormatNumber(grid.TotalSum)
                 + "　｜　导出时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

        byte[] bytes = format switch
        {
            ExportFormat.Xls => TableExporters.Xls("量化表", title, meta, grid.Header, grid.Rows),
            ExportFormat.Csv => TableExporters.Csv(grid.Header, grid.Rows),
            ExportFormat.Docx => TableExporters.Docx(title, meta, grid.Header, grid.Rows),
            _ => XlsxWriter.Build(
                    sheetName: "量化表",
                    title: title,
                    meta: meta,
                    header: grid.Header,
                    rows: grid.Rows,
                    numberCols: grid.NumberCols,
                    emphasisCols: grid.EmphasisCols),
        };

        return Task.FromResult<byte[]?>(bytes);
    }

    /// <summary>按 xlsx 导出（定时自动导出等老调用方用的入口）。</summary>
    public Task<byte[]?> ExportAsync(QuantSheet? sheet, CancellationToken ct = default)
        => ExportAsAsync(sheet, ExportFormat.Xlsx, ct);

    private static bool IsTextLabel(string? label) =>
        (label ?? "").StartsWith("*", StringComparison.Ordinal);

    private static bool IsNumericColumn(string type, string label)
    {
        if (type == "number") return true;
        if (type == ClassQuant.CustomType) return !IsTextLabel(label);
        return false;
    }

    private static string FormatNumber(double value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);
}
