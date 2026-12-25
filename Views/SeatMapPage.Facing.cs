using System;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace HensieyeQuant.Views;

public sealed partial class SeatMapPage
{
    private void EnsureFacingComboItems()
    {
        if (FacingCombo.Items.Count == 2 &&
            FacingCombo.Items[0] is ComboBoxItem a && a.Tag is 0 &&
            FacingCombo.Items[1] is ComboBoxItem b && b.Tag is 2)
            return;

        FacingCombo.Items.Clear();
        FacingCombo.Items.Add(new ComboBoxItem { Content = Loc.T("seatMap.facing0"), Tag = 0 });
        FacingCombo.Items.Add(new ComboBoxItem { Content = Loc.T("seatMap.facing2"), Tag = 2 });
    }

    private void SyncFacingComboSelection()
    {
        EnsureFacingComboItems();
        _layout.Facing = SeatMapFacing.ClampVertical(_layout.Facing);
        _suppressFacingCombo = true;
        FacingCombo.SelectedIndex = _layout.Facing == 2 ? 1 : 0;
        _suppressFacingCombo = false;
    }

    private void FacingCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFacingCombo || FacingCombo.SelectedItem is not ComboBoxItem item || item.Tag is not int tag)
            return;

        var next = SeatMapFacing.ClampVertical(tag);
        if (next == SeatMapFacing.ClampVertical(_layout.Facing)) return;

        _layout.Facing = next;
        MarkViewportCustom();
        SchedulePersist();
        RebuildSeatGrid();
        PushSceneLayout();
    }

    private void ApplySeatTableRotation()
    {
        if (SeatRotateHost is null || SeatLayoutGrid is null) return;

        var cols = Math.Max(1, _layout.Cols);
        var seatTotal = _layout.Placements.Count;
        var seatRows = _layout.FreeSeatLayout
            ? Math.Max(1, (int)Math.Ceiling(seatTotal / (double)cols))
            : Math.Max(1, _layout.Rows);
        var cellW = SeatMapPlacementLogic.SeatCellWidthPx;
        var cellH = SeatMapPlacementLogic.SeatCellHeightPx;
        const double axisColW = 40;
        const double headerH = 30;
        var contentW = axisColW + cols * cellW;
        var contentH = headerH + (seatRows + 1) * cellH;
        ApplyFacingLayoutRotation(SeatLayoutGrid, SeatRotateHost, _layout.Facing, contentW, contentH, uprightText: true);
    }

    /// <summary>整表按朝向旋转；可选对格内文字做反向旋转以保持横排可读。</summary>
    private static void ApplyFacingLayoutRotation(
        Grid layoutGrid,
        Grid? rotateHost,
        int facing,
        double contentW,
        double contentH,
        bool uprightText)
    {
        var f = SeatMapFacing.ClampVertical(facing);
        if (rotateHost is not null)
        {
            if (f % 2 == 1)
            {
                var pad = Math.Max(contentW, contentH);
                rotateHost.MinWidth = pad;
                rotateHost.MinHeight = pad;
            }
            else
            {
                rotateHost.MinWidth = contentW;
                rotateHost.MinHeight = contentH;
            }
        }

        var angle = SeatMapFacing.RotationDegrees(f);
        layoutGrid.RenderTransformOrigin = new Point(0.5, 0.5);
        layoutGrid.RenderTransform = Math.Abs(angle) < 0.01
            ? null
            : new RotateTransform { Angle = angle };

        if (!uprightText) return;
        foreach (var child in layoutGrid.Children)
            ApplyUprightTextTransform(child, angle);
    }

    private static void ApplyUprightTextTransform(UIElement element, double parentGridAngleDegrees)
    {
        if (element is not FrameworkElement fe) return;
        if (Math.Abs(parentGridAngleDegrees) < 0.01)
        {
            fe.RenderTransform = null;
            return;
        }

        fe.RenderTransformOrigin = new Point(0.5, 0.5);
        fe.RenderTransform = new RotateTransform { Angle = -parentGridAngleDegrees };
    }

    private void RestoreSeatCellUpright(FrameworkElement cell)
    {
        ApplyUprightTextTransform(cell, SeatMapFacing.RotationDegrees(_layout.Facing));
    }

    private void ApplySeatMapFrameLayout()
    {
        PodiumLabelText.Visibility = Visibility.Collapsed;
        if (SeatMapFrameBody is null) return;

        SeatMapFrameBody.Children.Clear();
        SeatMapFrameBody.ColumnDefinitions.Clear();
        SeatMapFrameBody.RowDefinitions.Clear();
        SeatMapFrameBody.Children.Add(SeatMapChromeBorder);
    }
}