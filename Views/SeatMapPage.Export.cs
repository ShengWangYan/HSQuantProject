using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace HensieyeQuant.Views;

public sealed partial class SeatMapPage
{
    private bool _exportFlyoutBuilt;

    private void EnsureExportFlyout()
    {
        if (_exportFlyoutBuilt) return;
        _exportFlyoutBuilt = true;
        ExportFormatPanel.Children.Clear();

        ExportFormatPanel.Children.Add(new TextBlock
        {
            Text = Loc.T("export.title"),
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        ExportFormatPanel.Children.Add(new TextBlock
        {
            Text = Loc.T("seatMap.exportHint"),
            FontSize = 11,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4),
        });

        AddExportFormat(Symbol.Document, "export.xlsx", "export.xlsxDesc", ".xlsx", ClassSheetStore.ExportFormat.Xlsx);
        AddExportFormat(Symbol.Page, "export.xls", "export.xlsDesc", ".xls", ClassSheetStore.ExportFormat.Xls);
        AddExportFormat(Symbol.Bullets, "export.csv", "export.csvDesc", ".csv", ClassSheetStore.ExportFormat.Csv);
        AddExportFormat(Symbol.Edit, "export.docx", "export.docxDesc", ".docx", ClassSheetStore.ExportFormat.Docx);

        void AddExportFormat(Symbol icon, string nameKey, string descKey, string extension,
            ClassSheetStore.ExportFormat format)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var symbol = new SymbolIcon { Symbol = icon, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(symbol, 0);
            row.Children.Add(symbol);

            var text = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = Loc.T(nameKey), FontSize = 13 });
            text.Children.Add(new TextBlock
            {
                Text = Loc.T(descKey),
                FontSize = 11,
                Opacity = 0.7,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);

            var ext = new TextBlock
            {
                Text = extension,
                FontSize = 11,
                Opacity = 0.65,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(ext, 2);
            row.Children.Add(ext);

            var button = new Button
            {
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(8, 4, 8, 4),
            };
            button.Click += async (_, _) => await ExportSeatMapAsync(format);
            ExportFormatPanel.Children.Add(button);
        }
    }

    private void ExportSeatBtn_Click(object sender, RoutedEventArgs e) => EnsureExportFlyout();

    private async Task ExportSeatMapAsync(ClassSheetStore.ExportFormat format)
    {
        PersistNow();
        SeatMapPlacementLogic.EnsurePlacements(_layout);

        var names = BuildNameMap();
        var grid = SeatMapExporter.BuildGrid(_layout, SheetSession.ClassName, names);
        if (grid is null)
        {
            StatusText.Text = Loc.T("export.noData");
            return;
        }

        var extension = format switch
        {
            ClassSheetStore.ExportFormat.Xls => ".xls",
            ClassSheetStore.ExportFormat.Csv => ".csv",
            ClassSheetStore.ExportFormat.Docx => ".docx",
            _ => ".xlsx",
        };

        try
        {
            var data = await SeatMapExporter.ExportAsAsync(grid, format);
            if (data is null || data.Length == 0)
            {
                StatusText.Text = Loc.T("export.fail", Loc.T("export.noData"));
                return;
            }

            var folder = ExportFolder.Ensure();
            var prefix = Loc.T("seatMap.exportFilePrefix");
            var name = prefix + "_" + grid.ClassName + "_" + DateTime.Now.ToString("yyyyMMdd_HHmm");
            var path = FileSaver.SaveBytesTo(data, folder, name, extension);
            StatusText.Text = path is null
                ? Loc.T("export.fail", folder)
                : Loc.T("export.done", path);
            if (ExportSeatBtn.Flyout is Flyout f)
                f.Hide();
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.T("export.fail", ex.Message);
        }
    }

    private Dictionary<long, string> BuildNameMap()
    {
        var names = new Dictionary<long, string>();
        foreach (var row in _roster)
            names[row.Id] = row.Name;
        return names;
    }

    private void ExcelViewToggle_Changed(object sender, RoutedEventArgs e)
    {
        var show = ExcelViewToggle.IsChecked == true;
        ExcelPreviewHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
            CloseExcelExpanded();
        else
            UpdateExcelPreview();
    }

    private void ExcelExpandBtn_Click(object sender, RoutedEventArgs e) => ShowExcelExpanded();

    private void ExcelCollapseBtn_Click(object sender, RoutedEventArgs e) => CloseExcelExpanded();

    private void ExcelExpandedOverlay_Backdrop(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ExcelExpandedOverlay))
            CloseExcelExpanded();
    }

    private void ShowExcelExpanded()
    {
        ExcelExpandedOverlay.Visibility = Visibility.Visible;
        UpdateExcelPreview();
    }

    private void CloseExcelExpanded()
    {
        ExcelExpandedOverlay.Visibility = Visibility.Collapsed;
        ExcelExpandedGrid.Children.Clear();
    }

    private void UpdateExcelPreview()
    {
        var compactOn = ExcelViewToggle.IsChecked == true;
        var expandedOn = ExcelExpandedOverlay.Visibility == Visibility.Visible;
        if (!compactOn && !expandedOn) return;

        var grid = SeatMapExporter.BuildGrid(_layout, SheetSession.ClassName, BuildNameMap());
        if (grid is null)
        {
            if (compactOn) ClearExcelGrid(ExcelPreviewGrid);
            if (expandedOn) ClearExcelGrid(ExcelExpandedGrid);
            return;
        }

        if (compactOn)
            PopulateExcelGrid(ExcelPreviewGrid, grid, compact: true);
        if (expandedOn)
            PopulateExcelGrid(ExcelExpandedGrid, grid, compact: false);
    }

    private void ClearExcelGrid(Grid target)
    {
        target.Children.Clear();
        target.RowDefinitions.Clear();
        target.ColumnDefinitions.Clear();
        var host = target == ExcelPreviewGrid ? ExcelPreviewRotateHost : ExcelExpandedRotateHost;
        ApplyFacingLayoutRotation(target, host, 0, 0, 0, uprightText: false);
    }

    private void PopulateExcelGrid(Grid target, SeatMapExporter.ExportGrid grid, bool compact)
    {
        ClearExcelGrid(target);

        for (var c = 0; c < grid.Header.Count; c++)
            target.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var r = 0; r <= grid.Rows.Count; r++)
            target.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var c = 0; c < grid.Header.Count; c++)
            AddExcelPreviewCell(target, 0, c, grid.Header[c], header: true, compact);

        for (var r = 0; r < grid.Rows.Count; r++)
        {
            var line = grid.Rows[r];
            for (var c = 0; c < line.Length; c++)
                AddExcelPreviewCell(target, r + 1, c, line[c]?.ToString() ?? "", header: c == 0, compact);
        }

        var colCount = grid.Header.Count;
        var rowCount = grid.Rows.Count + 1;
        var estCellW = compact ? 64.0 : 96.0;
        var estCellH = compact ? 22.0 : 28.0;
        var estAxis = compact ? 36.0 : 52.0;
        var contentW = estAxis + Math.Max(0, colCount - 1) * estCellW;
        var contentH = rowCount * estCellH;
        var host = target == ExcelPreviewGrid ? ExcelPreviewRotateHost : ExcelExpandedRotateHost;
        ApplyFacingLayoutRotation(target, host, _layout.Facing, contentW, contentH, uprightText: true);
    }

    private void AddExcelPreviewCell(Grid target, int row, int col, string text, bool header, bool compact)
    {
        var fontSize = compact ? (header ? 10 : 11) : (header ? 12 : 13);
        var pad = compact ? new Thickness(4, 2, 4, 2) : new Thickness(8, 4, 8, 4);
        var maxCell = compact ? (col == 0 ? 36 : 64) : (col == 0 ? 52 : 100);

        var cell = new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(col == 0 ? 1 : 0, 1, 1, 1),
            Background = header
                ? (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"]
                : (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            Padding = pad,
            Child = new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = header
                    ? Microsoft.UI.Text.FontWeights.SemiBold
                    : Microsoft.UI.Text.FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = maxCell,
            },
        };
        Grid.SetRow(cell, row);
        Grid.SetColumn(cell, col);
        target.Children.Add(cell);
    }
}