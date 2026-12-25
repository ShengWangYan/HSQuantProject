using System;
using HensieyeQuant.Core;

namespace HensieyeQuant.Services;

/// <summary>座位表朝向：网格固定为讲台在下；整表按档位旋转显示。</summary>
public static class SeatMapFacing
{
    public static int Normalize(int facing) => ((facing % 4) + 4) % 4;

    /// <summary>仅保留讲台在下 (0) / 在上 (2)；左右朝向归入在下。</summary>
    public static int ClampVertical(int facing) => Normalize(facing) == 2 ? 2 : 0;

    public static double RotationDegrees(int facing) => ClampVertical(facing) == 2 ? -180.0 : 0.0;

    public static (int bodyRows, int bodyCols) GridBodySize(int seatRows, int cols) => (seatRows + 1, cols);

    public static int PodiumColumn(int cols) => Math.Max(1, (cols + 1) / 2);

    public static void GetPodiumSpan(int seatRows, int cols, out int row, out int col, out int rowSpan, out int colSpan)
    {
        row = seatRows + 1;
        col = PodiumColumn(cols);
        rowSpan = 1;
        colSpan = 1;
    }

    public static bool IsPodiumCell(int gridRow, int gridCol, int seatRows, int cols) =>
        gridRow == seatRows + 1 && gridCol == PodiumColumn(cols);

    public static (int gridRow, int gridCol) MapIndexToGrid(int index, int cols, int seatRows)
    {
        if (cols < 1) cols = 1;
        var r = index / cols;
        var c = index % cols;
        if (r >= seatRows) return (-1, -1);
        return (r + 1, c + 1);
    }

    public static string PodiumAxisLabel() => Loc.T("seatMap.podiumShort");

    public static bool IsPodiumAxisRow(int gridRow, int seatRows) => gridRow == seatRows + 1;

    public static (int row, int col) LogicalSeatLabels(int index, int cols) =>
        (index / cols + 1, index % cols + 1);

    public static (double dx, double dz) ToDisplay(double x, double z, int facing) =>
        ClampVertical(facing) == 2 ? (-x, -z) : (x, z);

    public static double CameraAzimuthOffset(int facing) => ClampVertical(facing) == 2 ? Math.PI : 0.0;
}