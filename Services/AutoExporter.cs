using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// 表格定时自动导出。
///
/// 设计上的几个取舍：
///   · **导出目录必须由用户先设置**。没设就什么都不做，绝不偷偷塞进下载文件夹 ——
///     "自动、定时、无人看管地往磁盘写文件"这件事，落点必须由用户明确指定。
///   · 导出内容是**从本机数据文件重新读取的**，不是内存里的界面快照。这样即使
///     窗口最小化到托盘、用户根本没打开那个页面，导出的也是最新数据。
///   · 用 System.Threading.Timer 而不是 UI 定时器：导出是纯 IO，不该占着 UI 线程，
///     也不该因为界面卡住就错过时间点。
///   · 同一前缀只保留最近 N 份，否则每 30 分钟一份会无限堆积。
/// </summary>
public sealed class AutoExporter : IDisposable
{
    // ★ 这里**绝对不能**写成 `= AppState.Current`。
    //
    //   AutoExporter 是在 AppState 自己的构造函数里被 new 出来的，而
    //   `AppState.Current` 这个静态属性要等 AppState 的构造函数返回之后
    //   才会被赋值。所以构造期间读到的 Current 一直是 null，
    //   _state 就成了 null，之后任何 _state.xxx 都是一次空引用崩溃
    //   （表现为"自动导出出错：Object reference not set..."，而且
    //     因为异常发生在字段访问处、栈里全是本文件，报错位置也看不出来）。
    //
    //   正确做法：由 AppState 把 this 显式传进来。
    private readonly AppState _state;
    private readonly AppSettings _settings;

    private Timer? _timer;
    private bool _running;
    private bool _disposed;

    /// <summary>导出结束（无论成功失败）都会触发，参数：(提示文本, 是否出错)。可能来自后台线程。</summary>
    public event Action<string, bool>? Completed;

    public DateTime LastRun { get; private set; } = DateTime.MinValue;
    public string LastResult { get; private set; } = "";
    public DateTime? NextRun { get; private set; }

    public AutoExporter(AppState state, AppSettings settings)
    {
        _state = state;
        _settings = settings;
    }

    /// <summary>按当前设置（重新）启动定时器。设置变了就调一次。</summary>
    public void Restart()
    {
        if (_disposed) return;

        Stop();

        if (!_settings.AutoExportEnabled)
        {
            NextRun = null;
            return;
        }

        var minutes = Math.Clamp(_settings.AutoExportMinutes, 1, 24 * 60);
        var period = TimeSpan.FromMinutes(minutes);

        _timer = new Timer(_ => _ = RunScheduledAsync(), null, period, period);
        NextRun = DateTime.Now.Add(period);
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        NextRun = null;
    }

    private async Task RunScheduledAsync()
    {
        if (_disposed) return;
        var minutes = Math.Clamp(_settings.AutoExportMinutes, 1, 24 * 60);
        NextRun = DateTime.Now.AddMinutes(minutes);
        await ExportAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 立刻导出一次。返回给用户看的提示文本。
    /// 手动点按钮和定时触发走的是同一条路径，行为完全一致。
    /// </summary>
    public async Task<ExportOutcome> ExportAsync()
    {
        if (_running) return Report("export.busy", false);
        if (_disposed) return new ExportOutcome(false, "");

        _running = true;
        try
        {
            var folder = _settings.AutoExportFolder;
            if (string.IsNullOrWhiteSpace(folder))
            {
                return Report("export.noFolder", true);
            }
            if (!Directory.Exists(folder))
            {
                return Report("export.folderMissing", true, folder);
            }

            byte[]? data;
            string baseName;
            string skipReason;

            try
            {
                (data, baseName, skipReason) = await BuildExportAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return Report("export.readFailed", true, Describe(ex));
            }

            if (data is null || data.Length == 0)
            {
                return Report("export.skipped", false, skipReason);
            }

            string? path;
            try
            {
                path = FileSaver.SaveBytesTo(data, folder, baseName, ".xlsx");
            }
            catch (Exception ex)
            {
                return Report("export.writeFailed", true, Describe(ex));
            }

            if (path is null)
            {
                return Report("export.denied", true, folder);
            }

            try
            {
                CleanupOldFiles(folder, baseName);
            }
            catch
            {
                // 清理旧文件失败绝不能影响"已经导出成功"这个结果
            }

            LastRun = DateTime.Now;

            // ★ 先把"上次导出"记成**事实**（时间 + 文件名），再拼给用户看的那句话 ——
            //   这样以后换界面语言，"上次导出：…"也能跟着变
            //   （旧版存的是拼好的中文句子，换语言后翻不了）。
            var fileName = Path.GetFileName(path);
            _settings.LastExportAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _settings.LastExportFileName = fileName;
            try { _settings.Save(); } catch { }

            return Report("export.done", false, fileName);
        }
        catch (Exception ex)
        {
            return Report("自动导出出错：" + Describe(ex), true);
        }
        finally
        {
            _running = false;
        }
    }

    /// <summary>
    /// 把异常变成**能定位问题**的一行字。
    ///
    /// 只写 ex.Message 的话，NullReferenceException 只会说
    /// "Object reference not set to an instance of an object."——
    /// 既不能告诉用户该改什么，也没法让我判断是哪儿出的问题。
    /// 这里补上：异常类型链、最内层原因、以及第一帧非本文件的调用位置。
    /// </summary>
    private static string Describe(Exception ex)
    {
        var parts = new List<string>();
        var current = ex;
        for (var depth = 0; current is not null && depth < 4; depth++)
        {
            parts.Add(current.GetType().Name + ": " + current.Message);
            current = current.InnerException;
        }

        // TargetSite 不依赖 PDB，永远能指出是哪个方法炸的
        if (ex.TargetSite is not null)
        {
            parts.Add("方法 " + (ex.TargetSite.DeclaringType?.Name ?? "?") +
                      "." + ex.TargetSite.Name);
        }

        // 调用链：即使拿不到源码行号，方法名序列也足够定位
        try
        {
            var frames = new System.Diagnostics.StackTrace(ex, true).GetFrames() ?? [];
            var chain = new List<string>();
            foreach (var frame in frames)
            {
                if (chain.Count >= 6) break;
                var method = frame.GetMethod();
                if (method is null) continue;

                var file = frame.GetFileName();
                chain.Add((method.DeclaringType?.Name ?? "?") + "." + method.Name +
                          (file is null
                              ? ""
                              : "(" + Path.GetFileName(file) + ":" + frame.GetFileLineNumber() + ")"));
            }
            if (chain.Count > 0) parts.Add("调用链 " + string.Join(" ← ", chain));
        }
        catch
        {
            // 拿不到调用链就算了，至少上面的类型链还有用
        }

        return string.Join("  |  ", parts);
    }

    private ExportOutcome Report(string key, bool isError, params object?[] args)
    {
        // ★ 提示文本按**当前语言**拼（词条里可能是"已自动导出：{0}"这种带占位符的句子）
        var message = Loc.T(key, args);
        LastResult = message;

        try { Completed?.Invoke(message, isError); } catch { }

        return new ExportOutcome(!isError, message);
    }

    /// <summary>
    /// 一次导出的结果。
    ///
    /// ★ Ok 是**结构化**的成功标志，不再靠"提示文本里有没有'失败'两个字"来判断 ——
    ///   那种写法一旦提示语跟着界面语言变，判断就会失灵（英文环境下永远判成"没问题"）。
    /// ★ Message 已经按当前语言拼好，界面拿到就能直接显示。
    /// </summary>
    public sealed record ExportOutcome(bool Ok, string Message);

    /// <summary>读本机数据文件，组装出要导出的那张表（不是界面快照）。</summary>
    private async Task<(byte[]? Data, string BaseName, string SkipReason)> BuildExportAsync()
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
        var store = new ClassSheetStore(_state.Auth);

        // 先取偏好（里面有"当前班级"），再定下要导出哪张表
        var prefs = await store.LoadPreferencesAsync().ConfigureAwait(false);
        var className = await store.ResolveClassNameAsync(prefs).ConfigureAwait(false);

        if (className.Length == 0) return (null, "", "还没有可导出的表格");

        var loaded = await store.LoadSheetAsync(className).ConfigureAwait(false);
        var sheet = loaded.Sheet;
        if (sheet is null || sheet.Students.Count == 0)
        {
            return (null, "", "「" + className + "」还没有学生数据");
        }

        // 应用保存的列序/行序，导出的表与实际界面一致
        sheet.ApplyColumnOrder(ReadStringList(prefs?[ClassSheetStore.KeyColOrder]));
        sheet.ApplyRowOrder(ReadLongList(prefs?[ClassSheetStore.KeyRowOrder]));

        var data = await store.ExportAsync(sheet).ConfigureAwait(false);
        return (data, "量化表_" + className + "_" + stamp, data is null ? "生成 Excel 失败" : "");
    }

    /// <summary>
    /// 清理旧文件。只删**同一前缀**、且扩展名是 .xlsx 的文件，
    /// 绝不动用户放在同一目录里的其它东西。
    /// </summary>
    private void CleanupOldFiles(string folder, string baseName)
    {
        var keep = _settings.AutoExportKeep;
        if (keep <= 0) return;

        try
        {
            // 文件名形如 "<前缀>_<时间戳>.xlsx"，前缀 = 去掉最后一段时间戳
            var prefix = PrefixOf(baseName);
            if (prefix.Length == 0) return;

            var old = new DirectoryInfo(folder)
                .GetFiles(prefix + "_*.xlsx")
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .Skip(keep)
                .ToList();

            foreach (var file in old)
            {
                try { file.Delete(); } catch { }
            }
        }
        catch
        {
            // 清理失败无所谓，绝不能因此让导出报错
        }
    }

    /// <summary>把「量化表_103 班_20260921_0930」变成「量化表_103 班」</summary>
    private static string PrefixOf(string baseName)
    {
        var parts = baseName.Split('_');
        if (parts.Length < 3) return "";

        // 末两段是 yyyyMMdd 和 HHmm
        var tail = parts[^2];
        if (tail.Length != 8 || !tail.All(char.IsAsciiDigit)) return "";

        return string.Join("_", parts.Take(parts.Length - 2));
    }

    private static List<string> ReadStringList(System.Text.Json.Nodes.JsonNode? node)
    {
        var list = new List<string>();
        if (node is not System.Text.Json.Nodes.JsonArray arr) return list;
        foreach (var item in arr)
        {
            var s = QuantSheet.AsString(item);
            if (s.Length > 0) list.Add(s);
        }
        return list;
    }

    private static List<long> ReadLongList(System.Text.Json.Nodes.JsonNode? node)
    {
        var list = new List<long>();
        if (node is not System.Text.Json.Nodes.JsonArray arr) return list;
        foreach (var item in arr) list.Add(QuantSheet.AsLong(item));
        return list;
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
