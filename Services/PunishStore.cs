using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace HensieyeQuant.Services;

/// <summary>
/// 一条惩罚（老师端建、学生端抽）。
/// ★ 与服务器上的 JSON 一一对应（见 app/punishlib.py）：
///     id / title / text / image(dataURL) / createdAt / updatedAt
/// ★ 图片不单独存文件：整条就是一个 JSON，服务器上"一个惩罚一个文件"，
///   备份、搬运、删除都只碰一个东西。
/// </summary>
public sealed class PunishItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public string Image { get; set; } = "";
    public long CreatedAt { get; set; }

    /// <summary>卡背标语（学生端卡片背面那行大字，老师可自定义）。</summary>
    public string Slogan { get; set; } = "";

    /// <summary>卡片计时：抽到后倒计时多少秒（0 = 不计时，上限 3600）。</summary>
    public int TimerSeconds { get; set; }

    /// <summary>倒计时徽标在卡面上的位置（比例 0~1，老师在白板里拖着摆）。</summary>
    public double TimerX { get; set; } = 0.68;
    public double TimerY { get; set; } = 0.04;

    public bool HasTimer => TimerSeconds > 0;

    /// <summary>卡片墙 / 编辑框里显示的"3:00"。</summary>
    public string TimerBadge => HasTimer ? FormatSeconds(TimerSeconds) : "";

    /// <summary>白板布局：图片左上角 + 宽度（都是占白板宽高的比例 0~1）。</summary>
    public double ImageX { get; set; } = 0.24;
    public double ImageY { get; set; } = 0.10;
    public double ImageW { get; set; } = 0.52;

    /// <summary>白板布局：文字左上角（同样按比例存，换卡片尺寸不会跑位）。</summary>
    public double TextX { get; set; } = 0.08;
    public double TextY { get; set; } = 0.70;

    public string BackSlogan => string.IsNullOrWhiteSpace(Slogan)
        ? Loc.T("punish.backDefault")
        : Slogan;

    /// <summary>秒 → "mm:ss"（计时器与学生端倒计时共用一份格式）。</summary>
    public static string FormatSeconds(int seconds)
    {
        var value = Math.Max(0, seconds);
        var minutes = value / 60;
        var rest = value % 60;
        return minutes.ToString("00") + ":" + rest.ToString("00");
    }

    /// <summary>卡片上那行大字：没写标题就取正文第一行。</summary>
    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Title)) return Title;
            var text = (Text ?? "").Replace("\r", "").Split('\n')[0].Trim();
            if (text.Length > 24) text = text[..24] + "…";
            return text.Length > 0 ? text : Loc.T("punish.untitled");
        }
    }

    public bool HasImage => !string.IsNullOrWhiteSpace(Image);
    public bool HasText => !string.IsNullOrWhiteSpace(Text);
    public string TextPreview => HasText ? Text : "";

    /// <summary>卡片上那张图露不露（没图就整块收起，不留空白）。</summary>
    public Microsoft.UI.Xaml.Visibility ImageVisibility =>
        HasImage ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>卡片上两个小按钮的悬停提示（DataTemplate 里不能调 Page 的 L，所以放这里）。</summary>
    public string EditTip => Loc.T("punishLib.edit");
    public string DeleteTip => Loc.T("punishLib.delete");

    /// <summary>把 dataURL 落成缓存文件再交给 Image 控件（BitmapImage 只认 URI / 流）。</summary>
    public ImageSource? Picture => PunishStore.PictureFor(this);

    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["title"] = Title,
        ["text"] = Text,
        ["image"] = Image,
        ["slogan"] = Slogan,
        ["timerSeconds"] = TimerSeconds,
        ["timerX"] = TimerX,
        ["timerY"] = TimerY,
        ["imageX"] = ImageX,
        ["imageY"] = ImageY,
        ["imageW"] = ImageW,
        ["textX"] = TextX,
        ["textY"] = TextY,
        ["createdAt"] = CreatedAt,
    };
}

/// <summary>
/// 惩罚库的读写（单例）。
///
/// ★ 数据在哪：storage/userdata/&lt;账号&gt;/punish/&lt;id&gt;.json（服务端，见 app/punishlib.py）。
/// ★ 本机也留一份缓存：断网 / 服务器还没更新时，学生端至少能抽到上次的内容。
/// ★ 同一个账号的"老师面板"与"学生面板"读写的是同一份服务器数据 —— 与班级表同一套做法。
/// </summary>
public sealed class PunishStore
{
    public static PunishStore Current { get; } = new();

    private static readonly string CacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppPaths.FolderName, "punish");

    private readonly ObservableCollection<PunishItem> _items = new();

    /// <summary>界面直接绑这个（增删后整表刷新）。</summary>
    public ObservableCollection<PunishItem> Items => _items;

    public int Count => _items.Count;
    public bool IsEmpty => _items.Count == 0;

    private static string LocalFile => Path.Combine(
        CacheDir,
        Sanitize(AppState.Current.Auth.Session?.Username ?? LocalData.Account) + ".json");

    private static string Sanitize(string? value)
    {
        var chars = new List<char>();
        foreach (var ch in value ?? "")
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.') chars.Add(ch);
        }
        var text = new string(chars.ToArray()).Trim('.', '_');
        return text.Length > 0 ? text : "unknown";
    }

    /// <summary>
    /// 从服务器拉一次；失败就退到本机缓存。返回 true 表示这次真拿到了服务器数据。
    /// </summary>
    public async Task<bool> RefreshAsync(CancellationToken ct = default)
    {
        var auth = AppState.Current.Auth;
        if (!auth.IsSignedIn)
        {
            await RunOnUiAsync(LoadLocal).ConfigureAwait(true);
            return false;
        }

        try
        {
            var result = await auth.GetPunishItemsAsync(ct).ConfigureAwait(true);
            if (result.Ok)
            {
                var array = JsonHelp.GetArray(result.Body, "items");
                if (array is not null)
                {
                    // ★ 必须在 UI 线程改 ObservableCollection，否则教师端卡片墙不刷新 / 直接抛错被吞
                    await RunOnUiAsync(() => Apply(array)).ConfigureAwait(true);
                    SaveLocal();
                    return true;
                }

                StartupLog.Write("惩罚库：服务器返回成功但没有 items 字段");
            }
            else
            {
                StartupLog.Write("惩罚库拉取失败"
                    + (result.Message.Length > 0 ? "：" + result.Message : "")
                    + "（status=" + result.Status + "）");
            }
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("惩罚库拉取异常（改用本机缓存）", ex);
        }

        await RunOnUiAsync(LoadLocal).ConfigureAwait(true);
        return false;
    }

    /// <summary>新增或覆盖一条。返回 null 表示成功，否则是给用户看的原因。</summary>
    public async Task<string?> SaveAsync(PunishItem item)
    {
        var auth = AppState.Current.Auth;
        if (!auth.IsSignedIn) return Loc.T("punish.needLogin");

        try
        {
            var result = await auth.SavePunishItemAsync(item.ToJson()).ConfigureAwait(true);
            if (!result.Ok) return result.Message.Length > 0 ? result.Message : Loc.T("punish.saveFailed");

            var saved = FromJson(result.Body?["item"]) ?? item;
            await RunOnUiAsync(() => Upsert(saved)).ConfigureAwait(true);
            SaveLocal();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>删掉一条。返回 null 表示成功。</summary>
    public async Task<string?> DeleteAsync(string id)
    {
        var auth = AppState.Current.Auth;
        if (!auth.IsSignedIn) return Loc.T("punish.needLogin");

        try
        {
            var result = await auth.DeletePunishItemAsync(id).ConfigureAwait(true);
            if (!result.Ok) return result.Message.Length > 0 ? result.Message : Loc.T("punish.deleteFailed");

            await RunOnUiAsync(() =>
            {
                for (var i = _items.Count - 1; i >= 0; i--)
                {
                    if (_items[i].Id == id) _items.RemoveAt(i);
                }
            }).ConfigureAwait(true);
            SaveLocal();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>随机抽一条（抽签 / 转盘共用）。</summary>
    public PunishItem? PickRandom()
    {
        if (_items.Count == 0) return null;
        return _items[Random.Shared.Next(_items.Count)];
    }

    // ============================================================
    //  JSON / 缓存
    // ============================================================

    private void Apply(JsonArray array)
    {
        _items.Clear();
        // ★ 整表刷新时图片也可能换了：缓存的 ImageSource 必须一起丢，
        //   否则学生端看到的是上一次的旧图（id 没变，缓存命中）。
        PictureCache.Clear();

        var kept = 0;
        var skipped = 0;
        foreach (var node in array)
        {
            try
            {
                if (FromJson(node) is { } item)
                {
                    _items.Add(item);
                    kept++;
                }
                else skipped++;
            }
            catch (Exception ex)
            {
                skipped++;
                StartupLog.WriteException("惩罚库：跳过一条解析失败的记录", ex);
            }
        }

        if (skipped > 0)
            StartupLog.Write("惩罚库：应用 " + kept + " 条，跳过 " + skipped + " 条");
    }

    private void Upsert(PunishItem saved)
    {
        PictureCache.Remove(saved.Id);

        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].Id == saved.Id)
            {
                _items[i] = saved;
                return;
            }
        }
        _items.Add(saved);
    }

    /// <summary>
    /// 把服务端 / 本机缓存的一条 JSON 收成 PunishItem。
    /// ★ 绝不能用 (int?)/(long?) 硬转：JSON 里若是 60.0 / 1764….0 这类浮点，
    ///   System.Text.Json 会抛 FormatException，整表刷新被 catch 吃掉 → 教师端空白。
    /// </summary>
    private static PunishItem? FromJson(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;

        var id = JsonHelp.GetString(obj, "id");
        if (id.Length == 0) return null;

        return new PunishItem
        {
            Id = id,
            Title = JsonHelp.GetString(obj, "title"),
            Text = JsonHelp.GetString(obj, "text"),
            Image = JsonHelp.GetString(obj, "image"),
            Slogan = JsonHelp.GetString(obj, "slogan"),
            TimerSeconds = Math.Max(0, QuantSheet.AsInt(obj["timerSeconds"])),
            TimerX = Num(obj["timerX"], 0.68),
            TimerY = Num(obj["timerY"], 0.04),
            ImageX = Num(obj["imageX"], 0.24),
            ImageY = Num(obj["imageY"], 0.10),
            ImageW = Num(obj["imageW"], 0.52),
            TextX = Num(obj["textX"], 0.08),
            TextY = Num(obj["textY"], 0.70),
            CreatedAt = JsonHelp.GetLong(obj, "createdAt"),
        };
    }

    /// <summary>取一个数字（服务端存的是 double；老数据没有这个键就用默认值）。</summary>
    private static double Num(JsonNode? node, double fallback)
    {
        if (node is null) return fallback;
        try
        {
            var text = QuantSheet.AsString(node);
            if (text.Length == 0) return fallback;
            return double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
                ? value
                : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private void SaveLocal()
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            var array = new JsonArray();
            foreach (var item in _items) array.Add(item.ToJson());
            File.WriteAllText(LocalFile, array.ToJsonString());
        }
        catch
        {
            // 缓存写不进去不影响在线使用
        }
    }

    private void LoadLocal()
    {
        try
        {
            if (!File.Exists(LocalFile))
            {
                _items.Clear();
                PictureCache.Clear();
                return;
            }
            if (JsonNode.Parse(File.ReadAllText(LocalFile)) is not JsonArray array)
            {
                _items.Clear();
                PictureCache.Clear();
                return;
            }
            Apply(array);
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("惩罚库本机缓存读取失败", ex);
        }
    }

    /// <summary>把改 ObservableCollection 的动作送回主窗口 UI 线程。</summary>
    private static Task RunOnUiAsync(Action action)
    {
        try
        {
            var queue = App.Main?.DispatcherQueue;
            if (queue is null || queue.HasThreadAccess)
            {
                action();
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!queue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                try
                {
                    action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
            {
                // 入队失败就原地跑一遍：至少数据还在，界面能不能刷另说
                try { action(); tcs.TrySetResult(); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }

            return tcs.Task;
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    // ============================================================
    //  图片：dataURL → 本机缓存文件 → BitmapImage
    // ============================================================

    private static readonly Dictionary<string, ImageSource?> PictureCache = new();

    /// <summary>取这条惩罚的图片（没有就返回 null）。解码一次后走内存缓存。</summary>
    public static ImageSource? PictureFor(PunishItem item)
    {
        if (!item.HasImage) return null;
        if (PictureCache.TryGetValue(item.Id, out var cached)) return cached;

        ImageSource? source = null;
        try
        {
            var comma = item.Image.IndexOf(',');
            if (comma > 0 && item.Image.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = Convert.FromBase64String(item.Image[(comma + 1)..]);
                Directory.CreateDirectory(CacheDir);

                var file = Path.Combine(CacheDir, Sanitize(item.Id) + ".img");
                // 内容变了才重写（id 相同但换了图）
                if (!File.Exists(file) || new FileInfo(file).Length != bytes.Length)
                {
                    File.WriteAllBytes(file, bytes);
                }

                source = new BitmapImage { UriSource = new Uri(file) };
            }
        }
        catch
        {
            source = null;
        }

        PictureCache[item.Id] = source;
        return source;
    }
}
