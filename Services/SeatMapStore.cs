using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// 座位表布局（随班级量化表 JSON 的 <c>seatMap</c> 字段同步服务器；本机另留一份离线缓存）。
/// </summary>
public sealed class SeatMapLayout
{
    public int Rows { get; set; } = 6;
    public int Cols { get; set; } = 8;

    /// <summary>长度 = Rows × Cols；0 表示空座。</summary>
    public List<long> Seats { get; set; } = new();

    /// <summary>座位表整体在画布上的偏移（像素）。</summary>
    public double PanX { get; set; }

    public double PanY { get; set; }

    /// <summary>false 时在可视区域居中；用户拖动过顶栏后为 true 并持久化坐标。</summary>
    public bool PanIsCustom { get; set; }

    /// <summary>座位表缩放（1 = 100%）。</summary>
    public double Scale { get; set; } = 1;

    /// <summary>画布滚动位置（与 Pan 一起记录用户看到的视口）。</summary>
    public double ScrollX { get; set; }

    public double ScrollY { get; set; }

    /// <summary>真 3D 教室视图（WinUI 原生 Canvas 投影）；JSON 字段名仍为 viewPerspective。</summary>
    public bool ViewPerspective { get; set; }

    public double CameraAzimuth { get; set; } = 0.65;

    public double CameraElevation { get; set; } = 0.52;

    public double CameraDistance { get; set; } = 15;

    /// <summary>3D 自由摆座；为 false 时行列改变会重排为网格。</summary>
    public bool FreeSeatLayout { get; set; }

    public List<SeatMapPlacement> Placements { get; set; } = new();

    /// <summary>0=讲台在下；1～3 为逆时针旋转 90° 的步数。</summary>
    public int Facing { get; set; }

    public int SeatCount => Placements.Count > 0
        ? Placements.Count
        : Math.Max(0, Rows) * Math.Max(0, Cols);

    public void EnsureSize()
    {
        Placements ??= new List<SeatMapPlacement>();
        Rows = Math.Clamp(Rows, 1, 12);
        Cols = Math.Clamp(Cols, 1, 12);
        var need = SeatCount;
        while (Seats.Count < need) Seats.Add(0);
        if (Seats.Count > need) Seats.RemoveRange(need, Seats.Count - need);
    }
}

/// <summary>教师端座位表：写入班级表 <c>seatMap</c> 并同步账号；本机 JSON 作离线兜底。</summary>
public static class SeatMapStore
{
    public const string RootKey = QuantSheet.SeatMapRootKey;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static string Folder =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppPaths.FolderName,
            "seatmaps");

    private static string FilePath(string className)
    {
        var safe = string.Join("_", (className ?? "").Split(Path.GetInvalidFileNameChars()));
        if (string.IsNullOrWhiteSpace(safe))
            safe = ClassSheetStore.DefaultClassName;
        return Path.Combine(Folder, safe + ".json");
    }

    /// <summary>读座位表：以班级表里的 <c>seatMap</c> 为准；无则迁本机旧数据并标记上传。</summary>
    public static SeatMapLayout LoadMerged(string className, QuantSheet? sheet)
    {
        var local = LoadLocal(className);
        var fromSheet = TryFromRoot(sheet?.Root);

        if (fromSheet is not null)
        {
            fromSheet.EnsureSize();
            SaveLocal(className, fromSheet);
            return fromSheet;
        }

        if (sheet is not null && HasMeaningfulLayout(local))
        {
            WriteToRoot(sheet, local);
            SheetSession.MarkDirty();
        }

        return local;
    }

    /// <summary>保存座位表：写回本机缓存 + 班级表 JSON，并排队同步服务器。</summary>
    public static void Persist(string className, QuantSheet? sheet, SeatMapLayout layout)
    {
        layout.EnsureSize();
        SaveLocal(className, layout);
        if (sheet is null) return;

        WriteToRoot(sheet, layout);
        SheetSession.MarkDirty();
    }

    private static SeatMapLayout LoadLocal(string className)
    {
        try
        {
            var path = FilePath(className);
            if (!File.Exists(path))
                return new SeatMapLayout();

            var json = File.ReadAllText(path);
            var layout = JsonSerializer.Deserialize<SeatMapLayout>(json, JsonOptions);
            layout ??= new SeatMapLayout();
            layout.Seats ??= new List<long>();
            layout.Placements ??= new List<SeatMapPlacement>();
            layout.EnsureSize();
            return layout;
        }
        catch
        {
            return new SeatMapLayout();
        }
    }

    private static void SaveLocal(string className, SeatMapLayout layout)
    {
        layout.EnsureSize();
        Directory.CreateDirectory(Folder);
        var json = JsonSerializer.Serialize(layout, JsonOptions);
        File.WriteAllText(FilePath(className), json);
    }

    private static SeatMapLayout? TryFromRoot(JsonObject? root)
    {
        if (root?[RootKey] is not JsonNode node) return null;
        try
        {
            var layout = node.Deserialize<SeatMapLayout>(JsonOptions);
            if (layout is not null)
            {
                layout.Seats ??= new List<long>();
                layout.Placements ??= new List<SeatMapPlacement>();
            }

            return layout;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteToRoot(QuantSheet sheet, SeatMapLayout layout)
    {
        layout.EnsureSize();
        sheet.SetSeatMapNode(JsonSerializer.SerializeToNode(layout, JsonOptions));
    }

    private static bool HasMeaningfulLayout(SeatMapLayout layout)
    {
        if (layout.Rows != 6 || layout.Cols != 8) return true;
        if (layout.PanIsCustom) return true;
        if (Math.Abs(layout.PanX) > 0.5 || Math.Abs(layout.PanY) > 0.5) return true;
        if (Math.Abs(layout.Scale - 1) > 0.01) return true;
        if (Math.Abs(layout.ScrollX) > 0.5 || Math.Abs(layout.ScrollY) > 0.5) return true;
        if (layout.ViewPerspective) return true;
        if (layout.FreeSeatLayout) return true;
        if (SeatMapFacing.ClampVertical(layout.Facing) != 0) return true;
        if (layout.Placements.Count > 0) return true;
        if (Math.Abs(layout.CameraDistance - 15) > 0.75) return true;
        return layout.Seats.Any(id => id != 0);
    }

    /// <summary>去掉已不在名单里的学生 id，并解决重复占位（保留最靠前的一格）。</summary>
    public static void PruneToRoster(SeatMapLayout layout, IReadOnlyCollection<long> rosterIds)
    {
        SeatMapPlacementLogic.EnsurePlacements(layout);
        var set = rosterIds.ToHashSet();
        var seen = new HashSet<long>();
        for (var i = 0; i < layout.Placements.Count; i++)
        {
            var id = layout.Placements[i].StudentId;
            if (id == 0) continue;
            if (!set.Contains(id) || !seen.Add(id))
            {
                layout.Placements[i].StudentId = 0;
                if (i < layout.Seats.Count) layout.Seats[i] = 0;
            }
        }
    }
}