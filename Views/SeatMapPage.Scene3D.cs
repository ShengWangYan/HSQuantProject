using System.Collections.Generic;
using System.Linq;
using HensieyeQuant.Controls;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;

namespace HensieyeQuant.Views;

public sealed partial class SeatMapPage
{
    private bool _sceneEventsHooked;
    private int _selectedSceneSeatIndex = -1;

    private void DeferFirstSceneLayout(object sender, RoutedEventArgs e)
    {
        SeatSceneView.Loaded -= DeferFirstSceneLayout;
        PushSceneLayout();
    }

    private void EnsureSceneEvents()
    {
        if (_sceneEventsHooked) return;
        _sceneEventsHooked = true;
        SeatSceneView.SeatPicked += (_, index) => OnScenePick(index);
        SeatSceneView.CameraChanged += (_, _) => OnSceneCameraChanged();
        SeatSceneView.SeatDragEnded += (_, args) => OnSceneSeatDragEnded(args);
    }

    private void ApplySceneViewMode()
    {
        var on = _layout.ViewPerspective;
        SeatScroll.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        SeatSceneView.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        ScaleSlider.IsEnabled = !on;
        Layout3DPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        UpdateGridSizeUi();
        if (on)
        {
            EnsureSceneEvents();
            SeatSceneView.LayoutEditMode = EditLayoutToggle.IsOn;
            if (SeatSceneView.ActualWidth > 1 && SeatSceneView.ActualHeight > 1)
                PushSceneLayout();
            else
                SeatSceneView.Loaded += DeferFirstSceneLayout;
            return;
        }

        if (_dragging) EndDrag(cancel: true);
        RebuildSeatGrid();
    }

    private void OnSceneCameraChanged()
    {
        var (az, el, dist) = SeatSceneView.GetCamera();
        _layout.CameraAzimuth = az - SeatMapFacing.CameraAzimuthOffset(_layout.Facing);
        _layout.CameraElevation = el;
        _layout.CameraDistance = dist;
        MarkViewportCustom();
        SchedulePersist();
    }

    private void OnScenePick(int index)
    {
        SeatMapPlacementLogic.EnsurePlacements(_layout);
        if (index < 0 || index >= _layout.Placements.Count) return;

        _selectedSceneSeatIndex = index;

        if (_dragging && _dragActivated)
        {
            AssignStudentToSeat(index, _dragStudentId, animateSeat: true);
            EndDrag(cancel: false);
            return;
        }

        if (EditLayoutToggle.IsOn)
            return;

        var sid = SeatMapPlacementLogic.GetStudentAt(_layout, index);
        if (sid == 0) return;
        SeatMapPlacementLogic.SetStudentAt(_layout, index, 0);
        PersistNow();
        RefreshAfterLayoutChange(animateSeatIndex: -1);
        PushSceneLayout();
    }

    private void OnSceneSeatDragEnded(SeatMap3DView.SeatDragEventArgs args)
    {
        SeatMapPlacementLogic.EnsurePlacements(_layout);
        if (args.Index < 0 || args.Index >= _layout.Placements.Count) return;
        _layout.FreeSeatLayout = true;
        _layout.Placements[args.Index].X = args.X;
        _layout.Placements[args.Index].Z = args.Z;
        SeatMapPlacementLogic.SyncSeatsFromPlacements(_layout);
        MarkViewportCustom();
        SchedulePersist();
        SeatSceneView.CommitDragPlacement(args.Index, args.X, args.Z);
        RebuildSeatGrid();
        UpdateGridSizeUi();
    }

    private bool TryAddDeskAtViewCenter(out int newIndex)
    {
        newIndex = -1;
        if (_layout.Placements.Count >= 144) return false;

        SeatMapPlacementLogic.EnsurePlacements(_layout);
        double preferX;
        double preferZ;
        if (SeatSceneView.ActualWidth > 1 && SeatSceneView.ActualHeight > 1
            && SeatSceneView.TryPickFloor(
                SeatSceneView.ActualWidth / 2,
                SeatSceneView.ActualHeight / 2,
                out var fx,
                out var fz))
        {
            preferX = fx;
            preferZ = fz;
        }
        else
        {
            preferX = 0;
            preferZ = 0;
        }

        var (x, z) = SeatMapPlacementLogic.SuggestNewPlacement(_layout, preferX, preferZ);
        _layout.FreeSeatLayout = true;
        _layout.Placements.Add(new SeatMapPlacement { X = x, Z = z, StudentId = 0 });
        SeatMapPlacementLogic.SyncSeatsFromPlacements(_layout);
        newIndex = _layout.Placements.Count - 1;
        return true;
    }

    private void PushSceneLayout()
    {
        if (!_layout.ViewPerspective) return;

        SeatMapPlacementLogic.EnsurePlacements(_layout);
        var names = new Dictionary<long, string>();
        foreach (var row in _roster)
            names[row.Id] = row.Name;

        var list = _layout.Placements
            .Select(p => new SeatMap3DView.SeatPlacementInfo((float)p.X, (float)p.Z, p.StudentId))
            .ToList();

        var light = Application.Current.RequestedTheme == ApplicationTheme.Light;
        var az = _layout.CameraAzimuth + SeatMapFacing.CameraAzimuthOffset(_layout.Facing);
        SeatSceneView.ApplyLayout(
            list,
            names,
            light,
            az,
            _layout.CameraElevation,
            _layout.CameraDistance);
    }

    private int PickSeatIndexAt(double x, double y) => SeatSceneView.PickAt(x, y);

    private void SceneHighlightAt(Windows.Foundation.Point pointInView)
    {
        if (!_layout.ViewPerspective) return;
        var idx = SeatSceneView.PickAt(pointInView.X, pointInView.Y);
        _dragHoverSeatIndex = idx;
        SeatSceneView.SetHighlightIndex(idx);
    }

    private void SeatSceneView_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_layout.ViewPerspective || !_dragging || !_dragActivated) return;
        SceneHighlightAt(e.GetCurrentPoint(SeatSceneView).Position);
    }

    private void EditLayout_Toggled(object sender, RoutedEventArgs e)
    {
        var on = EditLayoutToggle.IsOn;
        SeatSceneView.LayoutEditMode = on;
    }

    private void AddSeat_Click(object sender, RoutedEventArgs e)
    {
        if (!_layout.ViewPerspective) return;
        EditLayoutToggle.IsOn = true;
        SeatSceneView.LayoutEditMode = true;

        if (_layout.Placements.Count >= 144)
        {
            StatusText.Text = Loc.T("seatMap.addSeatLimit");
            return;
        }

        if (!TryAddDeskAtViewCenter(out var idx)) return;

        _selectedSceneSeatIndex = idx;
        MarkViewportCustom();
        PersistNow();
        RebuildSeatGrid();
        UpdateGridSizeUi();
        PushSceneLayout();
        SeatSceneView.SetHighlightIndex(idx);
        StatusText.Text = Loc.T("seatMap.addSeatDone", _layout.Placements.Count);
    }

    private void RemoveSeat_Click(object sender, RoutedEventArgs e)
    {
        SeatMapPlacementLogic.EnsurePlacements(_layout);
        var idx = _selectedSceneSeatIndex >= 0
            ? _selectedSceneSeatIndex
            : SeatSceneView.PickAt(
                SeatSceneView.ActualWidth / 2,
                SeatSceneView.ActualHeight / 2);
        if (idx < 0 || idx >= _layout.Placements.Count) return;
        if (_layout.Placements.Count <= 1) return;

        _layout.FreeSeatLayout = true;
        _layout.Placements.RemoveAt(idx);
        SeatMapPlacementLogic.SyncSeatsFromPlacements(_layout);
        _selectedSceneSeatIndex = -1;
        PersistNow();
        RebuildSeatGrid();
        UpdateStatus();
        PushSceneLayout();
        UpdateGridSizeUi();
    }
}