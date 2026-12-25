using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HensieyeQuant.Core;

namespace HensieyeQuant.Services;

/// <summary>座位表导出：与量化表相同四种格式；讲台为讲台行正中的一列。</summary>
public static class SeatMapExporter
{
    public sealed record ExportGrid(
        string ClassName,
        List<string> Header,
        List<object?[]> Rows,
        int PlacedCount,
        int SeatCount);

    public static ExportGrid? BuildGrid(SeatMapLayout layout, string className, IReadOnlyDictionary<long, string> names)
    {
        SeatMapPlacementLogic.EnsurePlacements(layout);
        if (layout.Placements.Count == 0) return null;

        var cols = Math.Clamp(Math.Max(1, layout.Cols), 1, 12);
        var seatTotal = layout.Placements.Count;
        var seatRows = layout.FreeSeatLayout
            ? Math.Max(1, (int)Math.Ceiling(seatTotal / (double)cols))
            : Math.Clamp(Math.Max(1, layout.Rows), 1, 12);
        var (bodyRows, bodyCols) = SeatMapFacing.GridBodySize(seatRows, cols);
        var podiumText = Loc.T("seatMap.podium");

        var header = new List<string> { Loc.T("seatMap.axisCols") };
        for (var c = 1; c <= bodyCols; c++)
            header.Add(c.ToString());

        var gridRows = new List<object?[]>();
        var placed = 0;
        var seatByGrid = new Dictionary<(int gr, int gc), int>();
        for (var index = 0; index < seatTotal; index++)
        {
            var (gr, gc) = SeatMapFacing.MapIndexToGrid(index, cols, seatRows);
            if (gr > 0 && gc > 0)
                seatByGrid[(gr, gc)] = index;
        }

        for (var gr = 1; gr <= bodyRows; gr++)
        {
            var line = new object?[bodyCols + 1];
            line[0] = SeatMapFacing.IsPodiumAxisRow(gr, seatRows)
                ? SeatMapFacing.PodiumAxisLabel()
                : gr.ToString();

            for (var gc = 1; gc <= bodyCols; gc++)
            {
                if (SeatMapFacing.IsPodiumCell(gr, gc, seatRows, cols))
                {
                    line[gc] = podiumText;
                    continue;
                }

                if (!seatByGrid.TryGetValue((gr, gc), out var idx))
                {
                    line[gc] = "";
                    continue;
                }

                var sid = layout.Placements[idx].StudentId;
                if (sid != 0)
                {
                    placed++;
                    line[gc] = names.TryGetValue(sid, out var n) && !string.IsNullOrWhiteSpace(n) ? n : sid.ToString();
                }
                else
                {
                    line[gc] = "";
                }
            }

            gridRows.Add(line);
        }

        var safeClass = string.IsNullOrWhiteSpace(className) ? ClassSheetStore.DefaultClassName : className.Trim();
        return new ExportGrid(safeClass, header, gridRows, placed, seatTotal);
    }

    public static Task<byte[]?> ExportAsAsync(ExportGrid grid, ClassSheetStore.ExportFormat format, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var title = Loc.T("seatMap.exportDocTitle") + "　" + grid.ClassName;
        var meta = Loc.T("seatMap.exportMeta", grid.ClassName, grid.PlacedCount, grid.SeatCount,
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));

        byte[] bytes = format switch
        {
            ClassSheetStore.ExportFormat.Xls => TableExporters.Xls(
                Loc.T("seatMap.exportSheetName"), title, meta, grid.Header, grid.Rows),
            ClassSheetStore.ExportFormat.Csv => TableExporters.Csv(grid.Header, grid.Rows),
            ClassSheetStore.ExportFormat.Docx => TableExporters.Docx(title, meta, grid.Header, grid.Rows),
            _ => XlsxWriter.Build(
                sheetName: Loc.T("seatMap.exportSheetName"),
                title: title,
                meta: meta,
                header: grid.Header,
                rows: grid.Rows,
                numberCols: new List<int>(),
                emphasisCols: new List<int>()),
        };

        return Task.FromResult<byte[]?>(bytes);
    }
}