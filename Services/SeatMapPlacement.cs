using System.Collections.Generic;
using System.Linq;

namespace HensieyeQuant.Services;

/// <summary>单个课桌在教室地面上的位置（米，原点为教室中心；+Z 为讲台方向）。</summary>
public sealed class SeatMapPlacement
{
    public double X { get; set; }

    public double Z { get; set; }

    public long StudentId { get; set; }
}

public static class SeatMapPlacementLogic
{
    public const double SpacingX = 1.02;
    public const double SpacingZ = 0.94;

    /// <summary>与 3D 课桌模型一致的占地（米）。</summary>
    public const double DeskWidthM = 0.88;

    public const double DeskDepthM = 0.54;

    /// <summary>2D 座位表与 3D 地面坐标共用比例（像素/米）。</summary>
    public const double PixelsPerMeter = 40;

    public const double SeatCellWidthPx = 66;

    public const double SeatCellHeightPx = 38;

    public static void EnsurePlacements(SeatMapLayout layout)
    {
        layout.Placements ??= new List<SeatMapPlacement>();
        layout.Seats ??= new List<long>();
        if (layout.Placements.Count > 0)
        {
            SyncSeatsFromPlacements(layout);
            return;
        }

        layout.Rows = Math.Clamp(layout.Rows, 1, 12);
        layout.Cols = Math.Clamp(layout.Cols, 1, 12);
        var need = layout.Rows * layout.Cols;
        while (layout.Seats.Count < need) layout.Seats.Add(0);
        if (layout.Seats.Count > need)
            layout.Seats.RemoveRange(need, layout.Seats.Count - need);
        BuildGridPlacements(layout, layout.Rows, layout.Cols, layout.Seats);
    }

    public static void BuildGridPlacements(SeatMapLayout layout, int rows, int cols, IReadOnlyList<long> studentIds)
    {
        rows = Math.Clamp(rows, 1, 12);
        cols = Math.Clamp(cols, 1, 12);
        var width = (cols - 1) * SpacingX;
        var depth = (rows - 1) * SpacingZ;
        layout.Placements.Clear();
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                var idx = r * cols + c;
                var sid = idx < studentIds.Count ? studentIds[idx] : 0L;
                layout.Placements.Add(new SeatMapPlacement
                {
                    X = c * SpacingX - width / 2,
                    Z = r * SpacingZ - depth / 2,
                    StudentId = sid,
                });
            }
        }

        SyncSeatsFromPlacements(layout);
    }

    public static void ResizeGridPreservingOccupants(SeatMapLayout layout, int rows, int cols)
    {
        var old = layout.Placements.Count > 0
            ? layout.Placements.Select(p => p.StudentId).ToList()
            : new List<long>(layout.Seats);
        var oldRows = layout.Rows;
        var oldCols = layout.Cols;
        layout.Rows = rows;
        layout.Cols = cols;
        layout.FreeSeatLayout = false;
        layout.Seats.Clear();
        layout.EnsureSize();

        var migrated = new List<long>(rows * cols);
        for (var i = 0; i < rows * cols; i++) migrated.Add(0);
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                var ni = r * cols + c;
                if (r < oldRows && c < oldCols)
                {
                    var oi = r * oldCols + c;
                    if (oi < old.Count) migrated[ni] = old[oi];
                }
            }
        }

        for (var i = 0; i < layout.Seats.Count; i++)
            layout.Seats[i] = i < migrated.Count ? migrated[i] : 0;

        BuildGridPlacements(layout, rows, cols, layout.Seats);
    }

    public static void SyncSeatsFromPlacements(SeatMapLayout layout)
    {
        layout.Seats.Clear();
        foreach (var p in layout.Placements)
            layout.Seats.Add(p.StudentId);
        layout.Rows = Math.Clamp(layout.Rows, 1, 12);
        layout.Cols = Math.Clamp(layout.Cols, 1, 12);
    }

    public static int IndexOfPlacement(SeatMapLayout layout, int index)
    {
        if (index < 0 || index >= layout.Placements.Count) return -1;
        return index;
    }

    public static void SetStudentAt(SeatMapLayout layout, int index, long studentId)
    {
        if (index < 0 || index >= layout.Placements.Count) return;
        layout.Placements[index].StudentId = studentId;
        if (index < layout.Seats.Count) layout.Seats[index] = studentId;
        else
        {
            while (layout.Seats.Count <= index) layout.Seats.Add(0);
            layout.Seats[index] = studentId;
        }
    }

    public static long GetStudentAt(SeatMapLayout layout, int index) =>
        index >= 0 && index < layout.Placements.Count ? layout.Placements[index].StudentId
        : index >= 0 && index < layout.Seats.Count ? layout.Seats[index] : 0;

    /// <summary>在首选点附近找不与其他课桌重叠的落点（米）。</summary>
    public static (double X, double Z) SuggestNewPlacement(SeatMapLayout layout, double preferX, double preferZ)
    {
        const double minDist = 0.82;
        bool TooClose(double x, double z) =>
            layout.Placements.Any(p =>
            {
                var dx = p.X - x;
                var dz = p.Z - z;
                return dx * dx + dz * dz < minDist * minDist;
            });

        if (!TooClose(preferX, preferZ))
            return (preferX, preferZ);

        var cx = layout.Placements.Count > 0 ? layout.Placements.Average(p => p.X) : preferX;
        var cz = layout.Placements.Count > 0 ? layout.Placements.Average(p => p.Z) : preferZ;
        for (var ring = 0; ring < 96; ring++)
        {
            var col = ring % 12 - 6;
            var row = ring / 12;
            var x = cx + col * SpacingX;
            var z = cz + row * SpacingZ;
            if (!TooClose(x, z))
                return (x, z);
        }

        return (cx + layout.Placements.Count * 0.35, cz + layout.Placements.Count * 0.12);
    }
}