using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.System;

// CompositionTarget 在 Microsoft.UI.Xaml.Media
using CompositionTarget = Microsoft.UI.Xaml.Media.CompositionTarget;

namespace HensieyeQuant.Views;

/// <summary>
/// 教师端座位表：指针跟手拖拽 + 放置动效。
/// </summary>
public sealed partial class SeatMapPage : Page, INavRefreshable, IShellCachedPage
{
    private const double DragThreshold = 4;
    private const double WorldExtent = 300_000;

    private sealed class RosterRow
    {
        public long Id { get; init; }
        public string Name { get; init; } = "";
    }

    private readonly SeatMapLayout _layout = new();
    private readonly List<RosterRow> _roster = new();
    private readonly List<Button> _seatButtons = new();
    private readonly Dictionary<Button, Brush> _seatDefaultBackground = new();

    private bool _dragging;
    private bool _dragActivated;
    private uint _pointerId;
    private long _dragStudentId;
    private FrameworkElement? _dragSource;
    private Border? _dragGhost;
    private Point _dragStartRoot;
    private Point _ghostOffset;
    private Button? _hoverSeat;
    private int _dragHoverSeatIndex = -1;

    private bool _panning;
    private uint _panPointerId;
    private Point _panStart;
    private double _panStartX;
    private double _panStartY;
    private bool _suppressScaleSlider;

    private readonly DispatcherTimer _hoverTimer = new();
    private long _hoverStudentId;
    private FrameworkElement? _hoverTarget;

    private FrameworkElement? _hoverHighlightElement;
    private Brush? _hoverHighlightOldBrush;
    private Thickness _hoverHighlightOldThickness;

    private ScaleTransform? _seatMapScale;
    private TranslateTransform? _panNudge;
    private TransformGroup? _seatMapTransforms;
    private readonly Dictionary<FrameworkElement, long> _hoverStudentMap = new();

    private Point _pendingDragRoot;
    private Point _pendingDragHost;
    private Point _pendingDragWeb;
    private bool _dragFrameHooked;

    private bool _panExtentsDeferred;
    private bool _panFrameHooked;
    private Point _pendingPanCanvas;

    private bool _suppressScrollPersist;
    private readonly DispatcherTimer _persistTimer = new();
    private bool _persistDirty;

    private bool _initialLoadDone;
    private bool _shellCacheSuspendUnload;
    private readonly DispatcherTimer _sheetSyncTimer = new();

    private bool _suppressPerspectiveUi;

    private static readonly SolidColorBrush DropHighlightBrush = new(Windows.UI.Color.FromArgb(80, 0, 120, 215));
    private static readonly SolidColorBrush GhostBackgroundBrush = new(Windows.UI.Color.FromArgb(230, 255, 255, 255));

    public string PageTitle => Loc.T("seatMap.title");
    public string RowsHeader => Loc.T("seatMap.rows");
    public string ColsHeader => Loc.T("seatMap.cols");
    public string AutoFillLabel => Loc.T("seatMap.autoFill");
    public string ClearAllLabel => Loc.T("seatMap.clearAll");
    public string PodiumLabel => Loc.T("seatMap.podium");
    public string ScaleHeader => Loc.T("seatMap.scale");
    public string PanHint => Loc.T("seatMap.panHint");
    public string View3DLabel => Loc.T("seatMap.view3d");
    public string EditLayoutLabel => Loc.T("seatMap.editLayout");
    public string AddSeatLabel => Loc.T("seatMap.addSeat");
    public string AddSeatHint => Loc.T("seatMap.addSeatHint");
    public string RemoveSeatLabel => Loc.T("seatMap.removeSeat");
    public string ExportSeatLabel => Loc.T("seatMap.export");
    public string ExcelViewLabel => Loc.T("seatMap.excelView");
    public string ExcelExpandLabel => Loc.T("seatMap.excelExpand");
    public string ExcelCollapseLabel => Loc.T("seatMap.excelCollapse");
    public string FacingHeader => Loc.T("seatMap.facingHeader");

    private bool _suppressFacingCombo;

    public SeatMapPage()
    {
        InitializeComponent();
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(90);
        _hoverTimer.Tick += (_, _) =>
        {
            _hoverTimer.Stop();
            if (_hoverStudentId != 0 && !_dragging)
                ShowStudentInfoPopup(_hoverStudentId, _hoverTarget);
        };

        PanHandle.PointerPressed += PanHandle_PointerPressed;
        PanHandle.PointerMoved += PanHandle_PointerMoved;
        PanHandle.PointerReleased += PanHandle_PointerReleased;
        PanHandle.PointerCanceled += PanHandle_PointerCanceled;

        _persistTimer.Interval = TimeSpan.FromMilliseconds(350);
        _persistTimer.Tick += (_, _) => FlushPersistScheduled();

        _sheetSyncTimer.Interval = TimeSpan.FromMilliseconds(220);
        _sheetSyncTimer.Tick += (_, _) =>
        {
            _sheetSyncTimer.Stop();
            SyncFromSheetPreserveViewport();
        };

        SeatScroll.ViewChanged += SeatScroll_ViewChanged;
        Services.DragScroll.Attach(SeatScroll);

        PageRoot.SizeChanged += (_, _) => SyncInfoOverlaySize();
        Loaded += (_, _) =>
        {
            SyncInfoOverlaySize();
            if (_initialLoadDone)
            {
                ApplyScrollFromLayout();
                ApplySceneViewMode();
                return;
            }

            _initialLoadDone = true;
            ReloadAll();
        };
        Unloaded += async (_, _) =>
        {
            if (_shellCacheSuspendUnload)
            {
                _shellCacheSuspendUnload = false;
                HideStudentInfoPopup();
                EndDrag(cancel: true);
                FlushPersistScheduled();
                return;
            }

            SheetSession.Changed -= OnSheetChanged;
            HideStudentInfoPopup();
            EndDrag(cancel: true);
            FlushPersistScheduled();
            try { await SheetSession.FlushAsync(force: true); } catch { /* ignore */ }
        };
    }

    public void SuspendForShellCache() => _shellCacheSuspendUnload = true;

    private void OnSheetChanged()
    {
        _sheetSyncTimer.Stop();
        _sheetSyncTimer.Start();
    }

    private void ReloadAll()
    {
        try
        {
            ReloadAllCore();
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("座位表加载失败", ex);
            _layout.Placements ??= new List<SeatMapPlacement>();
            SeatMapPlacementLogic.EnsurePlacements(_layout);
            RebuildRosterPanel();
            RebuildSeatGrid();
            UpdateGridSizeUi();
            UpdateStatus();
            StatusText.Text = Loc.T("seatMap.loadFailed");
        }
    }

    private void ReloadAllCore()
    {
        SheetSession.Changed -= OnSheetChanged;
        SheetSession.Changed += OnSheetChanged;

        var sheet = SheetSession.Sheet;
        _roster.Clear();
        if (sheet is not null)
        {
            foreach (var student in sheet.Students)
            {
                var id = QuantSheet.AsLong(student["id"]);
                var name = QuantSheet.Cell(student, "name");
                if (string.IsNullOrWhiteSpace(name)) name = "—";
                _roster.Add(new RosterRow { Id = id, Name = name });
            }
        }

        var loaded = SeatMapStore.LoadMerged(SheetSession.ClassName, sheet);
        _layout.Rows = loaded.Rows;
        _layout.Cols = loaded.Cols;
        _layout.Seats = new List<long>(loaded.Seats);
        _layout.PanX = loaded.PanX;
        _layout.PanY = loaded.PanY;
        _layout.PanIsCustom = loaded.PanIsCustom;
        if (!_layout.PanIsCustom && (Math.Abs(loaded.PanX) > 400 || Math.Abs(loaded.PanY) > 400))
            _layout.PanIsCustom = true;
        if (!_layout.PanIsCustom &&
            (Math.Abs(loaded.Scale - 1) > 0.01 ||
             Math.Abs(loaded.ScrollX) > 0.5 ||
             Math.Abs(loaded.ScrollY) > 0.5))
            _layout.PanIsCustom = true;
        _layout.Scale = loaded.Scale <= 0 ? 1 : loaded.Scale;
        _layout.ScrollX = loaded.ScrollX;
        _layout.ScrollY = loaded.ScrollY;
        _layout.ViewPerspective = loaded.ViewPerspective;
        _layout.CameraAzimuth = loaded.CameraAzimuth;
        _layout.CameraElevation = loaded.CameraElevation;
        _layout.CameraDistance = loaded.CameraDistance <= 0 ? 15 : loaded.CameraDistance;
        _layout.FreeSeatLayout = loaded.FreeSeatLayout;
        _layout.Facing = SeatMapFacing.ClampVertical(loaded.Facing);
        _layout.Placements = (loaded.Placements ?? new List<SeatMapPlacement>())
            .Select(p => new SeatMapPlacement
            {
                X = p.X,
                Z = p.Z,
                StudentId = p.StudentId,
            }).ToList();
        _layout.EnsureSize();
        SeatMapPlacementLogic.EnsurePlacements(_layout);
        SeatMapStore.PruneToRoster(_layout, _roster.Select(r => r.Id).ToList());
        UpdateGridSizeUi();
        SyncFacingComboSelection();

        _suppressScaleSlider = true;
        ScaleSlider.Value = Math.Clamp(loaded.Scale <= 0 ? 1 : loaded.Scale, ScaleSlider.Minimum, ScaleSlider.Maximum);
        _suppressScaleSlider = false;

        _suppressPerspectiveUi = true;
        View3DToggle.IsOn = _layout.ViewPerspective;
        _suppressPerspectiveUi = false;

        RebuildRosterPanel();
        RebuildSeatGrid();
        ApplySeatMapTransform();
        ApplySceneViewMode();
        UpdateWorldExtents();
        EnsureSeatMapCenteredIfNeeded();
        ScrollViewportToSeatMap();
        UpdateStatus();
    }

    public void OnNavigatedTo(bool firstTime)
    {
        if (firstTime) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyScrollFromLayout();
            ApplySceneViewMode();
        });
    }

    private void SyncFromSheetPreserveViewport()
    {
        var viewPan = _layout.PanX;
        var viewPanY = _layout.PanY;
        var viewScale = _layout.Scale;
        var viewScrollX = _layout.ScrollX;
        var viewScrollY = _layout.ScrollY;
        var viewCustom = _layout.PanIsCustom;

        ReloadAll();

        if (viewCustom)
        {
            _layout.PanIsCustom = true;
            _layout.PanX = viewPan;
            _layout.PanY = viewPanY;
            _layout.Scale = viewScale;
            _layout.ScrollX = viewScrollX;
            _layout.ScrollY = viewScrollY;
            ApplySeatMapTransform();
            ApplyScrollFromLayout();
            UpdateWorldExtents();
        }
    }

    private void SyncInfoOverlaySize()
    {
        InfoOverlay.Width = PageRoot.ActualWidth;
        InfoOverlay.Height = PageRoot.ActualHeight;
        if (StudentInfoCard.Visibility == Visibility.Visible && _hoverTarget is not null)
            PositionStudentInfoCard(_hoverTarget);
    }

    private void EnsureSeatMapCenteredIfNeeded()
    {
        if (_layout.PanIsCustom) return;
        if (SeatScroll.ViewportWidth <= 0 || SeatScroll.ViewportHeight <= 0) return;

        SeatMapFrame.UpdateLayout();
        var fw = SeatMapFrame.ActualWidth > 8 ? SeatMapFrame.ActualWidth : 400;
        var fh = SeatMapFrame.ActualHeight > 8 ? SeatMapFrame.ActualHeight : 260;
        var vw = SeatScroll.ViewportWidth;
        var vh = SeatScroll.ViewportHeight;

        _layout.PanX = Math.Max(0, (vw - fw) * 0.5);
        _layout.PanY = Math.Max(0, (vh - fh) * 0.5);
        Canvas.SetLeft(SeatMapFrame, _layout.PanX);
        Canvas.SetTop(SeatMapFrame, _layout.PanY);
        UpdateWorldExtents();
    }

    private void ScrollViewportToSeatMap() => ApplyScrollFromLayout();

    private void ApplyScrollFromLayout()
    {
        if (SeatScroll.ViewportWidth <= 0) return;
        _suppressScrollPersist = true;
        try
        {
            if (_layout.PanIsCustom && (_layout.ScrollX > 0.5 || _layout.ScrollY > 0.5))
            {
                var maxX = Math.Max(0, WorldCanvas.Width - SeatScroll.ViewportWidth);
                var maxY = Math.Max(0, WorldCanvas.Height - SeatScroll.ViewportHeight);
                var x = Math.Clamp(_layout.ScrollX, 0, maxX);
                var y = Math.Clamp(_layout.ScrollY, 0, maxY);
                SeatScroll.ChangeView(x, y, null, false);
                return;
            }

            if (_layout.PanIsCustom)
            {
                var x = Math.Clamp(_layout.PanX - 40, 0, Math.Max(0, WorldCanvas.Width - SeatScroll.ViewportWidth));
                var y = Math.Clamp(_layout.PanY - 40, 0, Math.Max(0, WorldCanvas.Height - SeatScroll.ViewportHeight));
                SeatScroll.ChangeView(x, y, null, false);
                return;
            }

            SeatScroll.ChangeView(0, 0, null, false);
        }
        finally
        {
            _suppressScrollPersist = false;
        }
    }

    private void CaptureScrollToLayout()
    {
        _layout.ScrollX = SeatScroll.HorizontalOffset;
        _layout.ScrollY = SeatScroll.VerticalOffset;
    }

    private void SeatScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_suppressScrollPersist || e.IsIntermediate) return;
        if (_panning) return;
        CaptureScrollToLayout();
        MarkViewportCustom();
        SchedulePersist();
    }

    private void MarkViewportCustom() => _layout.PanIsCustom = true;

    private void UpdateWorldExtents()
    {
        const double pad = 240;
        var seatW = SeatMapFrame.ActualWidth > 8 ? SeatMapFrame.ActualWidth : 400;
        var seatH = SeatMapFrame.ActualHeight > 8 ? SeatMapFrame.ActualHeight : 260;
        var vw = Math.Max(200, SeatScroll.ViewportWidth);
        var vh = Math.Max(200, SeatScroll.ViewportHeight);
        var w = Math.Max(vw + pad, _layout.PanX + seatW + pad);
        var h = Math.Max(vh + pad, _layout.PanY + seatH + pad);
        w = Math.Min(WorldExtent, w);
        h = Math.Min(WorldExtent, h);
        WorldCanvas.Width = w;
        WorldCanvas.Height = h;
    }

    private void SeatScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        EnsureSeatMapCenteredIfNeeded();
        UpdateWorldExtents();
        if (StudentInfoCard.Visibility == Visibility.Visible && _hoverTarget is not null)
            PositionStudentInfoCard(_hoverTarget);
    }

    private void ApplySeatMapTransform()
    {
        _layout.Scale = Math.Clamp(_layout.Scale, 0.5, 2);
        _seatMapScale ??= new ScaleTransform();
        _panNudge ??= new TranslateTransform();
        if (_seatMapTransforms is null)
        {
            _seatMapTransforms = new TransformGroup();
            _seatMapTransforms.Children.Add(_seatMapScale);
            _seatMapTransforms.Children.Add(_panNudge);
        }

        _seatMapScale.ScaleX = _layout.Scale;
        _seatMapScale.ScaleY = _layout.Scale;
        _panNudge.X = 0;
        _panNudge.Y = 0;
        SeatMapFrame.RenderTransform = _seatMapTransforms;
        SeatMapFrame.RenderTransformOrigin = new Point(0, 0);
        Canvas.SetLeft(SeatMapFrame, _layout.PanX);
        Canvas.SetTop(SeatMapFrame, _layout.PanY);
    }

    private void         View3D_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressPerspectiveUi) return;
        _layout.ViewPerspective = View3DToggle.IsOn;
        MarkViewportCustom();
        ApplySceneViewMode();
        UpdateGridSizeUi();
        if (_layout.ViewPerspective)
            PushSceneLayout();
        SchedulePersist();
    }

    private void RebuildRosterPanel()
    {
        RosterPanel.Children.Clear();
        var placed = new HashSet<long>(_layout.Seats.Where(id => id != 0));
        var maxTextWidth = 0.0;

        foreach (var row in _roster)
        {
            var nameBlock = new TextBlock
            {
                Text = row.Name,
                FontSize = 14,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 140,
            };
            nameBlock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            maxTextWidth = Math.Max(maxTextWidth, nameBlock.DesiredSize.Width);

            var chip = new Border
            {
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(1, 0, 1, 0),
                CornerRadius = new CornerRadius(0),
                BorderThickness = new Thickness(2),
                BorderBrush = DefaultCardBorderBrush(),
                Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                Child = nameBlock,
                Tag = row.Id,
                Opacity = placed.Contains(row.Id) ? 0.45 : 1,
            };
            WireDragSource(chip);
            WireStudentHover(chip, row.Id);
            RosterPanel.Children.Add(chip);
        }

        if (_roster.Count == 0)
        {
            RosterPanel.Children.Add(new TextBlock
            {
                Text = Loc.T("seatMap.emptyRosterShort"),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Opacity = 0.7,
                Margin = new Thickness(4, 8, 4, 0),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 120,
            });
            RosterBorder.Width = 120;
            return;
        }

        RosterBorder.Width = Math.Clamp(maxTextWidth + 22, 56, 160);
    }

    private void WireDragSource(FrameworkElement element)
    {
        element.PointerPressed -= DragSource_PointerPressed;
        element.PointerMoved -= DragSource_PointerMoved;
        element.PointerReleased -= DragSource_PointerReleased;
        element.PointerCanceled -= DragSource_PointerCanceled;
        element.PointerPressed += DragSource_PointerPressed;
        element.PointerMoved += DragSource_PointerMoved;
        element.PointerReleased += DragSource_PointerReleased;
        element.PointerCanceled += DragSource_PointerCanceled;
    }

    private void RebuildSeatGrid()
    {
        SeatMapPlacementLogic.EnsurePlacements(_layout);
        SeatLayoutGrid.Children.Clear();
        SeatLayoutGrid.RowDefinitions.Clear();
        SeatLayoutGrid.ColumnDefinitions.Clear();
        SeatHost.Children.Clear();
        _seatButtons.Clear();
        _seatDefaultBackground.Clear();
        _layout.EnsureSize();

        RebuildSeatGridFromPlacements();
        ApplySeatTableRotation();
        ApplySeatMapFrameLayout();
        UpdateExcelPreview();
    }

    /// <summary>行列标尺与座位格对齐；规整网格用单元格，自由布局用画布。</summary>
    private void RebuildSeatGridFromPlacements()
    {
        var cols = Math.Max(1, _layout.Cols);
        var seatTotal = _layout.Placements.Count;
        var rows = _layout.FreeSeatLayout
            ? Math.Max(1, (int)Math.Ceiling(seatTotal / (double)cols))
            : Math.Max(1, _layout.Rows);
        var cellW = SeatMapPlacementLogic.SeatCellWidthPx;
        var cellH = SeatMapPlacementLogic.SeatCellHeightPx;
        var (bodyRows, bodyCols) = SeatMapFacing.GridBodySize(rows, cols);

        SeatLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var r = 0; r < bodyRows; r++)
            SeatLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(cellH) });

        SeatLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var c = 0; c < bodyCols; c++)
            SeatLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(cellW) });

        AddSeatAxisLabel(0, 0, Loc.T("seatMap.axisCols"), header: true, narrow: true);
        for (var gc = 1; gc <= bodyCols; gc++)
            AddSeatAxisLabel(0, gc, gc.ToString(), header: true, narrow: false);

        for (var gr = 1; gr <= bodyRows; gr++)
        {
            var rowText = SeatMapFacing.IsPodiumAxisRow(gr, rows)
                ? SeatMapFacing.PodiumAxisLabel()
                : gr.ToString();
            AddSeatAxisLabel(gr, 0, rowText, header: true, narrow: true);
        }

        AddPodiumInGrid(rows, cols, cellW, cellH);

        var placements = _layout.Placements;
        if (placements.Count == 0) return;

        if (_layout.FreeSeatLayout)
        {
            SeatHost.Visibility = Visibility.Visible;
            Grid.SetRow(SeatHost, 1);
            Grid.SetColumn(SeatHost, 1);
            Grid.SetRowSpan(SeatHost, rows);
            Grid.SetColumnSpan(SeatHost, cols);
            if (!SeatLayoutGrid.Children.Contains(SeatHost))
                SeatLayoutGrid.Children.Add(SeatHost);
            RebuildFreeLayoutCanvas(placements, cols, rows, cellW, cellH);
            return;
        }

        SeatHost.Visibility = Visibility.Collapsed;
        for (var index = 0; index < placements.Count; index++)
        {
            var (gr, gc) = SeatMapFacing.MapIndexToGrid(index, cols, rows);
            if (gr < 1 || gc < 1) continue;

            var p = placements[index];
            var btn = CreateSeatButton(index, p.StudentId, inGrid: true);
            var (rowNum, colNum) = SeatMapFacing.LogicalSeatLabels(index, cols);
            ToolTipService.SetToolTip(btn, Loc.T("seatMap.seatRcHint", rowNum, colNum));
            Grid.SetRow(btn, gr);
            Grid.SetColumn(btn, gc);
            SeatLayoutGrid.Children.Add(btn);
            _seatButtons.Add(btn);
        }
    }

    private void RebuildFreeLayoutCanvas(
        IReadOnlyList<SeatMapPlacement> placements,
        int cols,
        int rows,
        double cellW,
        double cellH)
    {
        SeatHost.Children.Clear();
        var canvas = new Canvas { Width = cols * cellW, Height = rows * cellH };
        const double padM = 0.25;
        var minX = placements.Min(p => p.X) - padM;
        var maxX = placements.Max(p => p.X) + padM;
        var minZ = placements.Min(p => p.Z) - padM;
        var maxZ = placements.Max(p => p.Z) + padM;
        var spanX = Math.Max(0.01, maxX - minX);
        var spanZ = Math.Max(0.01, maxZ - minZ);
        var canvasW = cols * cellW;
        var canvasH = rows * cellH;

        for (var index = 0; index < placements.Count; index++)
        {
            var dx = placements[index].X;
            var dz = placements[index].Z;
            var btn = CreateSeatButton(index, placements[index].StudentId, inGrid: true);
            btn.Width = cellW - 2;
            btn.Height = cellH - 2;
            var (rowNum, colNum) = SeatMapFacing.LogicalSeatLabels(index, cols);
            ToolTipService.SetToolTip(btn, Loc.T("seatMap.seatRcHint", rowNum, colNum));
            var left = (dx - minX) / spanX * (canvasW - btn.Width);
            var top = (dz - minZ) / spanZ * (canvasH - btn.Height);
            Canvas.SetLeft(btn, Math.Clamp(left, 0, canvasW - btn.Width));
            Canvas.SetTop(btn, Math.Clamp(top, 0, canvasH - btn.Height));
            canvas.Children.Add(btn);
            _seatButtons.Add(btn);
        }

        SeatHost.Children.Add(canvas);
    }

    private void AddSeatAxisLabel(int row, int col, string text, bool header, bool narrow)
    {
        var cell = new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(col == 0 ? 1 : 0, row == 0 ? 1 : 0, 1, 1),
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            Padding = new Thickness(narrow ? 3 : 4, 2, narrow ? 3 : 4, 2),
            Child = new TextBlock
            {
                Text = text,
                FontSize = narrow ? 12 : 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Opacity = 0.9,
                TextAlignment = TextAlignment.Center,
                MinWidth = narrow ? 22 : 28,
            },
        };
        Grid.SetRow(cell, row);
        Grid.SetColumn(cell, col);
        SeatLayoutGrid.Children.Add(cell);
    }

    private void AddPodiumInGrid(int seatRows, int cols, double cellW, double cellH)
    {
        SeatMapFacing.GetPodiumSpan(seatRows, cols, out var pr, out var pc, out var rs, out var cs);
        var border = new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
            BorderThickness = new Thickness(2),
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            Padding = new Thickness(4, 2, 4, 2),
            Child = new TextBlock
            {
                Text = Loc.T("seatMap.podium"),
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
            },
        };
        Grid.SetRow(border, pr);
        Grid.SetColumn(border, pc);
        Grid.SetRowSpan(border, rs);
        Grid.SetColumnSpan(border, cs);
        if (rs == 1) border.MinHeight = cellH - 2;
        if (cs == 1) border.MinWidth = Math.Max(36, cellW * 0.85);
        SeatLayoutGrid.Children.Add(border);
    }

    private Button CreateSeatButton(int index, long studentId, bool inGrid = false)
    {
        var btn = new Button
        {
            MinWidth = inGrid ? 0 : 68,
            MinHeight = inGrid ? 0 : 34,
            Padding = new Thickness(2, 1, 2, 1),
            Margin = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            BorderThickness = new Thickness(1.5),
            BorderBrush = DefaultCardBorderBrush(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Tag = index,
            FontSize = 14.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Content = SeatLabel(studentId),
        };
        _seatDefaultBackground[btn] = btn.Background;
        btn.Click += SeatButton_Click;
        if (studentId != 0)
        {
            WireDragSource(btn);
            WireStudentHover(btn, studentId);
        }

        return btn;
    }

    private void DragSource_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        long studentId = 0;
        if (fe.Tag is long rosterId)
            studentId = rosterId;
        else if (fe is Button seatBtn && seatBtn.Tag is int idx && idx >= 0 && idx < _layout.Seats.Count)
            studentId = _layout.Seats[idx];

        if (studentId == 0) return;

        HideStudentInfoPopup();
        ClearHoverHighlight();
        _dragging = true;
        _dragActivated = false;
        _pointerId = e.Pointer.PointerId;
        _dragStudentId = studentId;
        _dragSource = fe;
        _dragStartRoot = e.GetCurrentPoint(PageRoot).Position;

        fe.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void DragSource_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || e.Pointer.PointerId != _pointerId) return;

        var pos = e.GetCurrentPoint(PageRoot).Position;
        _pendingDragHost = e.GetCurrentPoint(SeatLayoutGrid).Position;
        _pendingDragWeb = e.GetCurrentPoint(SeatSceneView).Position;
        if (!_dragActivated)
        {
            var dx = pos.X - _dragStartRoot.X;
            var dy = pos.Y - _dragStartRoot.Y;
            if (dx * dx + dy * dy < DragThreshold * DragThreshold) return;
            ActivateDrag();
        }

        _pendingDragRoot = pos;
        HookDragFrame();
        e.Handled = true;
    }

    private void HookDragFrame()
    {
        if (_dragFrameHooked) return;
        _dragFrameHooked = true;
        CompositionTarget.Rendering += OnDragFrame;
    }

    private void UnhookDragFrame()
    {
        if (!_dragFrameHooked) return;
        _dragFrameHooked = false;
        CompositionTarget.Rendering -= OnDragFrame;
    }

    private void OnDragFrame(object? sender, object e)
    {
        if (!_dragging)
        {
            UnhookDragFrame();
            return;
        }

        if (!_dragActivated) return;
        MoveGhost(_pendingDragRoot);
        if (_layout.ViewPerspective && SeatSceneView.Visibility == Visibility.Visible)
            SceneHighlightAt(_pendingDragWeb);
        else
            UpdateHoverSeat(_pendingDragHost);
    }

    private async void DragSource_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || e.Pointer.PointerId != _pointerId) return;
        e.Handled = true;

        if (!_dragActivated)
        {
            EndDrag(cancel: true);
            return;
        }

        if (_layout.ViewPerspective && SeatSceneView.Visibility == Visibility.Visible)
        {
            ClearHoverSeat();
            var pt = e.GetCurrentPoint(SeatSceneView).Position;
            var index = PickSeatIndexAt(pt.X, pt.Y);
            if (index < 0)
                index = _dragHoverSeatIndex;
            if (index >= 0)
                AssignStudentToSeat(index, _dragStudentId, animateSeat: false);
            EndDrag(cancel: false);
            PushSceneLayout();
            return;
        }

        var target = SeatAtHostPoint(e.GetCurrentPoint(SeatLayoutGrid).Position);
        ClearHoverSeat();

        if (target is not null && target.Tag is int index2)
        {
            await AnimateGhostToElementAsync(target);
            AssignStudentToSeat(index2, _dragStudentId, animateSeat: true);
        }

        EndDrag(cancel: false);
    }

    private void DragSource_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId == _pointerId)
            EndDrag(cancel: true);
    }

    private void ActivateDrag()
    {
        _dragActivated = true;
        if (_dragSource is null) return;

        var name = SeatLabel(_dragStudentId);
        _dragGhost = new Border
        {
            Padding = new Thickness(8, 5, 8, 5),
            CornerRadius = new CornerRadius(0),
            Background = GhostBackgroundBrush,
            BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
            BorderThickness = new Thickness(2),
            Child = new TextBlock { Text = name, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
            RenderTransform = new ScaleTransform { ScaleX = 0.92, ScaleY = 0.92 },
            Opacity = 0.95,
        };
        DragOverlay.Children.Add(_dragGhost);
        DragOverlay.Visibility = Visibility.Visible;

        _dragSource.Opacity = 0.35;
        AnimateGhostLift();

        var srcPos = _dragStartRoot;
        var ghostW = Math.Max(48, _dragSource.ActualWidth);
        _ghostOffset = new Point(-ghostW * 0.5, -18);
        MoveGhost(srcPos);
    }

    private void MoveGhost(Point rootPos)
    {
        if (_dragGhost is null) return;
        Canvas.SetLeft(_dragGhost, rootPos.X + _ghostOffset.X);
        Canvas.SetTop(_dragGhost, rootPos.Y + _ghostOffset.Y);
    }

    private void AnimateGhostLift()
    {
        if (_dragGhost?.RenderTransform is not ScaleTransform scale) return;
        var animX = new DoubleAnimation
        {
            From = 0.92,
            To = 1.05,
            Duration = TimeSpan.FromMilliseconds(140),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        var animY = new DoubleAnimation
        {
            From = 0.92,
            To = 1.05,
            Duration = TimeSpan.FromMilliseconds(140),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(animX, scale);
        Storyboard.SetTargetProperty(animX, "ScaleX");
        Storyboard.SetTarget(animY, scale);
        Storyboard.SetTargetProperty(animY, "ScaleY");
        var sb = new Storyboard();
        sb.Children.Add(animX);
        sb.Children.Add(animY);
        sb.Begin();
    }

    private Task AnimateGhostToElementAsync(FrameworkElement target)
    {
        if (_dragGhost is null) return Task.CompletedTask;
        var t = target.TransformToVisual(PageRoot);
        var targetPoint = t.TransformPoint(new Point(target.ActualWidth * 0.5, target.ActualHeight * 0.5));

        var startX = Canvas.GetLeft(_dragGhost);
        var startY = Canvas.GetTop(_dragGhost);
        var endX = targetPoint.X + _ghostOffset.X;
        var endY = targetPoint.Y + _ghostOffset.Y;

        var duration = TimeSpan.FromMilliseconds(160);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var sb = new Storyboard { Duration = duration };
        void AddAnim(string prop, double from, double to)
        {
            var anim = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = duration,
                EasingFunction = ease,
            };
            Storyboard.SetTarget(anim, _dragGhost);
            Storyboard.SetTargetProperty(anim, prop);
            sb.Children.Add(anim);
        }

        AddAnim("(Canvas.Left)", startX, endX);
        AddAnim("(Canvas.Top)", startY, endY);
        AddAnim("Opacity", _dragGhost.Opacity, 0.35);

        if (_dragGhost.RenderTransform is ScaleTransform scale)
        {
            var sx = new DoubleAnimation
            {
                From = scale.ScaleX,
                To = 0.92,
                Duration = duration,
                EasingFunction = ease,
            };
            var sy = new DoubleAnimation
            {
                From = scale.ScaleY,
                To = 0.92,
                Duration = duration,
                EasingFunction = ease,
            };
            Storyboard.SetTarget(sx, scale);
            Storyboard.SetTargetProperty(sx, "ScaleX");
            Storyboard.SetTarget(sy, scale);
            Storyboard.SetTargetProperty(sy, "ScaleY");
            sb.Children.Add(sx);
            sb.Children.Add(sy);
        }

        var tcs = new TaskCompletionSource<bool>();
        sb.Completed += (_, _) => tcs.TrySetResult(true);
        sb.Begin();
        return tcs.Task;
    }

    private void EndDrag(bool cancel)
    {
        UnhookDragFrame();
        if (_dragSource is not null)
            _dragSource.Opacity = 1;
        try { _dragSource?.ReleasePointerCaptures(); } catch { /* ignore */ }

        ClearHoverSeat();
        DragOverlay.Children.Clear();
        DragOverlay.Visibility = Visibility.Collapsed;
        _dragGhost = null;
        _dragSource = null;
        _dragging = false;
        _dragActivated = false;
        _dragStudentId = 0;
        _dragHoverSeatIndex = -1;
    }

    private Button? SeatAtHostPoint(Point hostPoint)
    {
        for (var i = _seatButtons.Count - 1; i >= 0; i--)
        {
            var btn = _seatButtons[i];
            if (btn.ActualWidth < 1 || btn.ActualHeight < 1) continue;
            var t = btn.TransformToVisual(SeatLayoutGrid);
            var topLeft = t.TransformPoint(new Point(0, 0));
            var rect = new Rect(topLeft.X, topLeft.Y, btn.ActualWidth, btn.ActualHeight);
            if (rect.Contains(hostPoint))
                return btn;
        }

        return null;
    }

    private void UpdateHoverSeat(Point hostPoint)
    {
        var seat = SeatAtHostPoint(hostPoint);
        _dragHoverSeatIndex = seat?.Tag is int idx ? idx : -1;
        if (seat == _hoverSeat) return;
        ClearHoverSeat();
        _hoverSeat = seat;
        if (_hoverSeat is not null)
            _hoverSeat.Background = DropHighlightBrush;
    }

    private void ClearHoverSeat()
    {
        if (_hoverSeat is not null && _seatDefaultBackground.TryGetValue(_hoverSeat, out var brush))
            _hoverSeat.Background = brush;
        _hoverSeat = null;
    }

    private void AssignStudentToSeat(int index, long studentId, bool animateSeat)
    {
        if (!_roster.Any(r => r.Id == studentId)) return;
        SeatMapPlacementLogic.EnsurePlacements(_layout);
        if (index < 0 || index >= _layout.Placements.Count) return;

        var sourceIndex = _layout.Seats.FindIndex(id => id == studentId);
        var targetOccupant = SeatMapPlacementLogic.GetStudentAt(_layout, index);
        if (sourceIndex == index) return;

        if (sourceIndex >= 0)
            SeatMapPlacementLogic.SetStudentAt(_layout, sourceIndex, 0);

        if (targetOccupant != 0 && targetOccupant != studentId)
        {
            if (sourceIndex >= 0)
                SeatMapPlacementLogic.SetStudentAt(_layout, sourceIndex, targetOccupant);
            else
                PlaceStudentInFirstEmpty(targetOccupant, skipIndex: index);
        }

        SeatMapPlacementLogic.SetStudentAt(_layout, index, studentId);
        PersistNow();
        RefreshAfterLayoutChange(animateSeatIndex: animateSeat ? index : -1);
    }

    private void PlaceStudentInFirstEmpty(long studentId, int skipIndex)
    {
        for (var i = 0; i < _layout.Placements.Count; i++)
        {
            if (i == skipIndex) continue;
            if (SeatMapPlacementLogic.GetStudentAt(_layout, i) == 0)
            {
                SeatMapPlacementLogic.SetStudentAt(_layout, i, studentId);
                return;
            }
        }
    }

    private string SeatLabel(long studentId)
    {
        if (studentId == 0) return "—";
        var row = _roster.FirstOrDefault(r => r.Id == studentId);
        return row?.Name ?? "—";
    }

    private void SeatButton_Click(object sender, RoutedEventArgs e)
    {
        if (_dragActivated) return;
        if (sender is not Button btn || btn.Tag is not int index) return;
        if (index < 0 || index >= _layout.Seats.Count) return;
        if (_layout.Seats[index] == 0) return;

        SeatMapPlacementLogic.SetStudentAt(_layout, index, 0);
        PersistNow();
        RefreshAfterLayoutChange(animateSeatIndex: -1);
    }

    private void RefreshAfterLayoutChange(int animateSeatIndex)
    {
        if (_layout.Placements.Count != _seatButtons.Count)
        {
            RebuildSeatGrid();
            RebuildRosterPanel();
            UpdateStatus();
            PushSceneLayout();
            return;
        }

        for (var i = 0; i < _seatButtons.Count && i < _layout.Seats.Count; i++)
        {
            var id = _layout.Seats[i];
            var btn = _seatButtons[i];
            btn.Content = SeatLabel(id);
            btn.PointerPressed -= DragSource_PointerPressed;
            btn.PointerMoved -= DragSource_PointerMoved;
            btn.PointerReleased -= DragSource_PointerReleased;
            btn.PointerCanceled -= DragSource_PointerCanceled;
            UnwireStudentHover(btn);
            if (id != 0)
            {
                WireDragSource(btn);
                WireStudentHover(btn, id);
            }

            if (i == animateSeatIndex)
                _ = AnimateSeatPopAsync(btn);
        }

        RebuildRosterPanel();
        UpdateStatus();
        PushSceneLayout();
        UpdateExcelPreview();
    }

    private Task AnimateSeatPopAsync(Button btn)
    {
        var cx = btn.ActualWidth * 0.5;
        var cy = btn.ActualHeight * 0.5;
        var scale = new ScaleTransform { ScaleX = 0.9, ScaleY = 0.9, CenterX = cx, CenterY = cy };
        btn.RenderTransform = scale;
        btn.Opacity = 0.65;

        var duration = TimeSpan.FromMilliseconds(180);
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };

        var sb = new Storyboard { Duration = duration };
        var animX = new DoubleAnimation
        {
            From = 0.9,
            To = 1,
            Duration = duration,
            EasingFunction = ease,
        };
        var animY = new DoubleAnimation
        {
            From = 0.9,
            To = 1,
            Duration = duration,
            EasingFunction = ease,
        };
        var animO = new DoubleAnimation
        {
            From = 0.65,
            To = 1,
            Duration = duration,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(animX, scale);
        Storyboard.SetTargetProperty(animX, "ScaleX");
        Storyboard.SetTarget(animY, scale);
        Storyboard.SetTargetProperty(animY, "ScaleY");
        Storyboard.SetTarget(animO, btn);
        Storyboard.SetTargetProperty(animO, "Opacity");
        sb.Children.Add(animX);
        sb.Children.Add(animY);
        sb.Children.Add(animO);

        var tcs = new TaskCompletionSource<bool>();
        sb.Completed += (_, _) =>
        {
            btn.RenderTransform = null;
            RestoreSeatCellUpright(btn);
            btn.Opacity = 1;
            tcs.TrySetResult(true);
        };
        sb.Begin();
        return tcs.Task;
    }

    private void ApplyGridSizeChange(int rows, int cols)
    {
        rows = Math.Clamp(rows, 1, 12);
        cols = Math.Clamp(cols, 1, 12);
        if (_layout.FreeSeatLayout)
        {
            var n = Math.Max(1, _layout.Placements.Count);
            _layout.Cols = Math.Clamp(_layout.Cols, 1, 12);
            _layout.Rows = Math.Clamp((int)Math.Ceiling(n / (double)_layout.Cols), 1, 12);
            _layout.FreeSeatLayout = false;
        }

        SeatMapPlacementLogic.ResizeGridPreservingOccupants(_layout, rows, cols);
        SeatMapStore.PruneToRoster(_layout, _roster.Select(x => x.Id).ToList());
        PersistNow();
        RebuildSeatGrid();
        RebuildRosterPanel();
        UpdateStatus();
        UpdateGridSizeUi();
        PushSceneLayout();
    }

    private void RowsInc_Click(object sender, RoutedEventArgs e) =>
        ApplyGridSizeChange(_layout.Rows + 1, _layout.Cols);

    private void RowsDec_Click(object sender, RoutedEventArgs e) =>
        ApplyGridSizeChange(_layout.Rows - 1, _layout.Cols);

    private void ColsInc_Click(object sender, RoutedEventArgs e) =>
        ApplyGridSizeChange(_layout.Rows, _layout.Cols + 1);

    private void ColsDec_Click(object sender, RoutedEventArgs e) =>
        ApplyGridSizeChange(_layout.Rows, _layout.Cols - 1);

    private void UpdateGridSizeUi()
    {
        RowsValueText.Text = _layout.Rows.ToString();
        ColsValueText.Text = _layout.Cols.ToString();
        var seats = _layout.Placements.Count > 0 ? _layout.Placements.Count : _layout.SeatCount;
        var seatRows = _layout.FreeSeatLayout
            ? Math.Max(1, (int)Math.Ceiling(seats / (double)Math.Max(1, _layout.Cols)))
            : _layout.Rows;
        var (bodyRows, bodyCols) = SeatMapFacing.GridBodySize(seatRows, Math.Max(1, _layout.Cols));
        GridSummaryText.Text = _layout.FreeSeatLayout
            ? Loc.T("seatMap.gridSummaryFreePodium", bodyRows, bodyCols, seats)
            : Loc.T("seatMap.gridSummaryPodium", bodyRows, bodyCols, seats);
        GridSizePanel.Opacity = 1;
        RowsDecBtn.IsEnabled = RowsIncBtn.IsEnabled = ColsDecBtn.IsEnabled = ColsIncBtn.IsEnabled = true;
    }

    private void AutoFill_Click(object sender, RoutedEventArgs e)
    {
        if (_roster.Count == 0) return;
        SeatMapPlacementLogic.EnsurePlacements(_layout);
        foreach (var p in _layout.Placements)
            p.StudentId = 0;

        var seat = 0;
        foreach (var row in _roster)
        {
            while (seat < _layout.Placements.Count && _layout.Placements[seat].StudentId != 0)
                seat++;
            if (seat >= _layout.Placements.Count) break;
            _layout.Placements[seat++].StudentId = row.Id;
        }

        SeatMapPlacementLogic.SyncSeatsFromPlacements(_layout);

        PersistNow();
        RefreshAfterLayoutChange(animateSeatIndex: -1);
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        SeatMapPlacementLogic.EnsurePlacements(_layout);
        foreach (var p in _layout.Placements)
            p.StudentId = 0;
        SeatMapPlacementLogic.SyncSeatsFromPlacements(_layout);
        PersistNow();
        RefreshAfterLayoutChange(animateSeatIndex: -1);
    }

    private void Persist() => SeatMapStore.Persist(SheetSession.ClassName, SheetSession.Sheet, _layout);

    private void SchedulePersist()
    {
        _persistDirty = true;
        _persistTimer.Stop();
        _persistTimer.Start();
    }

    private void FlushPersistScheduled()
    {
        _persistTimer.Stop();
        if (!_persistDirty) return;
        _persistDirty = false;
        CaptureScrollToLayout();
        Persist();
    }

    private void PersistNow()
    {
        _persistTimer.Stop();
        _persistDirty = false;
        CaptureScrollToLayout();
        Persist();
    }

    private void UpdateStatus()
    {
        if (_roster.Count == 0)
        {
            StatusText.Text = Loc.T("seatMap.emptyRoster");
            return;
        }

        var placed = _layout.Seats.Count(id => id != 0);
        StatusText.Text = Loc.T("seatMap.status", SheetSession.ClassName, placed, _roster.Count);
    }

    private void ScaleSlider_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressScaleSlider || double.IsNaN(e.NewValue)) return;
        _layout.Scale = Math.Clamp(e.NewValue, 0.5, 2);
        if (_seatMapScale is not null)
        {
            _seatMapScale.ScaleX = _layout.Scale;
            _seatMapScale.ScaleY = _layout.Scale;
        }

        MarkViewportCustom();
        SchedulePersist();
    }

    private void SeatScroll_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var state = e.KeyModifiers;
        if (state.HasFlag(VirtualKeyModifiers.Control))
        {
            var delta = e.GetCurrentPoint(SeatScroll).Properties.MouseWheelDelta;
            var step = delta > 0 ? 0.08 : -0.08;
            var next = Math.Clamp(_layout.Scale + step, 0.5, 2);
            if (Math.Abs(next - _layout.Scale) < 0.001) return;
            _layout.Scale = next;
            _suppressScaleSlider = true;
            ScaleSlider.Value = next;
            _suppressScaleSlider = false;
            if (_seatMapScale is not null)
            {
                _seatMapScale.ScaleX = next;
                _seatMapScale.ScaleY = next;
            }

            MarkViewportCustom();
            SchedulePersist();
            e.Handled = true;
        }
    }

    private void PanHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _panning = true;
        _panPointerId = e.Pointer.PointerId;
        _panStart = e.GetCurrentPoint(WorldCanvas).Position;
        _panStartX = _layout.PanX;
        _panStartY = _layout.PanY;
        PanHandle.CapturePointer(e.Pointer);
        HideStudentInfoPopup();
        e.Handled = true;
    }

    private void PanHandle_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_panning || e.Pointer.PointerId != _panPointerId) return;
        _pendingPanCanvas = e.GetCurrentPoint(WorldCanvas).Position;
        HookPanFrame();
        e.Handled = true;
    }

    private void HookPanFrame()
    {
        if (_panFrameHooked) return;
        _panFrameHooked = true;
        CompositionTarget.Rendering += OnPanFrame;
    }

    private void UnhookPanFrame()
    {
        if (!_panFrameHooked) return;
        _panFrameHooked = false;
        CompositionTarget.Rendering -= OnPanFrame;
    }

    private void OnPanFrame(object? sender, object e)
    {
        if (!_panning)
        {
            UnhookPanFrame();
            return;
        }

        var pos = _pendingPanCanvas;
        var dx = pos.X - _panStart.X;
        var dy = pos.Y - _panStart.Y;
        if (_panNudge is not null)
        {
            _panNudge.X = dx;
            _panNudge.Y = dy;
        }

        _panExtentsDeferred = true;
    }

    private void PanHandle_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _panPointerId) return;
        EndPan();
        e.Handled = true;
    }

    private void PanHandle_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId == _panPointerId)
            EndPan();
    }

    private void EndPan()
    {
        if (!_panning) return;
        _panning = false;
        UnhookPanFrame();
        try { PanHandle.ReleasePointerCaptures(); } catch { /* ignore */ }

        if (_panNudge is not null)
        {
            _layout.PanX = Math.Clamp(_panStartX + _panNudge.X, 0, WorldExtent);
            _layout.PanY = Math.Clamp(_panStartY + _panNudge.Y, 0, WorldExtent);
            _panNudge.X = 0;
            _panNudge.Y = 0;
            Canvas.SetLeft(SeatMapFrame, _layout.PanX);
            Canvas.SetTop(SeatMapFrame, _layout.PanY);
        }

        if (_panExtentsDeferred)
            UpdateWorldExtents();
        _panExtentsDeferred = false;
        MarkViewportCustom();
        CaptureScrollToLayout();
        PersistNow();
    }

    private void WireStudentHover(FrameworkElement element, long studentId)
    {
        _hoverStudentMap[element] = studentId;
        element.PointerEntered += StudentHover_Entered;
        element.PointerExited += StudentHover_Exited;
        element.PointerMoved += StudentHover_Moved;
    }

    private void UnwireStudentHover(FrameworkElement element)
    {
        _hoverStudentMap.Remove(element);
        element.PointerEntered -= StudentHover_Entered;
        element.PointerExited -= StudentHover_Exited;
        element.PointerMoved -= StudentHover_Moved;
    }

    private void StudentHover_Entered(object sender, PointerRoutedEventArgs e)
    {
        if (_dragging || sender is not FrameworkElement fe) return;
        if (!_hoverStudentMap.TryGetValue(fe, out var id) || id == 0) return;
        _hoverTarget = fe;
        _hoverStudentId = id;
        SetHoverHighlight(fe);
        _hoverTimer.Stop();
        _hoverTimer.Start();
    }

    private void StudentHover_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (StudentInfoCard.Visibility == Visibility.Visible && _hoverTarget is not null)
            PositionStudentInfoCard(_hoverTarget);
    }

    private void StudentHover_Exited(object sender, PointerRoutedEventArgs e)
    {
        _hoverTimer.Stop();
        _hoverStudentId = 0;
        _hoverTarget = null;
        ClearHoverHighlight();
        HideStudentInfoPopup();
    }

    private static Brush DefaultCardBorderBrush() =>
        (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];

    private static Brush HoverAccentBorderBrush() =>
        (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];

    private void SetHoverHighlight(FrameworkElement fe)
    {
        ClearHoverHighlight();
        _hoverHighlightElement = fe;
        switch (fe)
        {
            case Border border:
                _hoverHighlightOldThickness = border.BorderThickness;
                _hoverHighlightOldBrush = border.BorderBrush;
                border.BorderBrush = HoverAccentBorderBrush();
                border.BorderThickness = new Thickness(2);
                break;
            case Button btn:
                _hoverHighlightOldThickness = btn.BorderThickness;
                _hoverHighlightOldBrush = btn.BorderBrush;
                btn.BorderBrush = HoverAccentBorderBrush();
                btn.BorderThickness = new Thickness(2);
                break;
        }
    }

    private void ClearHoverHighlight()
    {
        switch (_hoverHighlightElement)
        {
            case Border border:
                border.BorderThickness = _hoverHighlightOldThickness;
                border.BorderBrush = _hoverHighlightOldBrush ?? DefaultCardBorderBrush();
                break;
            case Button btn:
                btn.BorderThickness = _hoverHighlightOldThickness;
                btn.BorderBrush = _hoverHighlightOldBrush ?? DefaultCardBorderBrush();
                break;
        }

        _hoverHighlightElement = null;
        _hoverHighlightOldBrush = null;
    }

    private JsonObject? StudentById(long id) =>
        SheetSession.Sheet?.Students.FirstOrDefault(s => QuantSheet.AsLong(s["id"]) == id);

    private Dictionary<string, string> ReadColLabels()
    {
        var map = new Dictionary<string, string>();
        var node = SheetSession.Sheet?.Root?["prefs"]?["col_labels"];
        if (node is not JsonObject obj) return map;
        foreach (var pair in obj)
        {
            var text = QuantSheet.AsString(pair.Value).Trim();
            if (pair.Key.Length > 0 && text.Length > 0) map[pair.Key] = text;
        }

        return map;
    }

    private string LabelOf(string key, string fallback, IReadOnlyDictionary<string, string> labels)
    {
        if (labels.TryGetValue(key, out var custom) && custom.Length > 0) return custom;
        return fallback;
    }

    private static string FormatCell(JsonObject student, string key, string type)
    {
        if (type is "number" or "custom")
        {
            var n = QuantSheet.CellNumber(student, key);
            if (!double.IsNaN(n) && !double.IsInfinity(n))
                return n.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        }

        var text = QuantSheet.Cell(student, key).Trim();
        return string.IsNullOrEmpty(text) ? "—" : text;
    }

    private void ShowStudentInfoPopup(long studentId, FrameworkElement? anchor)
    {
        var student = StudentById(studentId);
        if (student is null) return;

        var labels = ReadColLabels();
        StudentInfoPanel.Children.Clear();

        void AddRow(string label, string value)
        {
            var grid = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 1, 0, 1) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var lbl = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Opacity = 0.72,
                MaxWidth = 88,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var val = new TextBlock
            {
                Text = value,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetColumn(lbl, 0);
            Grid.SetColumn(val, 1);
            grid.Children.Add(lbl);
            grid.Children.Add(val);
            StudentInfoPanel.Children.Add(grid);
        }

        foreach (var col in ClassQuant.FixedColumns)
        {
            if (col.Key == ClassQuant.KeyReason) continue;
            var label = LabelOf(col.Key, col.Label, labels);
            AddRow(label, FormatCell(student, col.Key, col.Type));
        }

        var sheet = SheetSession.Sheet;
        if (sheet is not null)
        {
            foreach (var col in sheet.Columns)
            {
                var key = ClassQuant.ColumnKey(col);
                var label = ClassQuant.ColumnLabel(col);
                var type = QuantSheet.AsString(col["type"]);
                AddRow(label, FormatCell(student, key, type));
            }
        }

        foreach (var col in ClassQuant.AutoColumns)
            AddRow(col.Label, FormatCell(student, col.Key, col.Type));

        var rating = QuantSheet.AsString(student[ClassQuant.KeyRating]).Trim();
        if (rating.Length > 0)
            AddRow(Loc.T("seatMap.rating"), rating);

        var wasVisible = StudentInfoCard.Visibility == Visibility.Visible;
        StudentInfoCard.Visibility = Visibility.Visible;
        StudentInfoCard.UpdateLayout();
        if (anchor is not null)
            PositionStudentInfoCard(anchor);
        if (!wasVisible)
            PlayInfoCardEntrance();
    }

    private void PlayInfoCardEntrance()
    {
        if (StudentInfoCard.RenderTransform is not ScaleTransform scale) return;
        scale.ScaleX = scale.ScaleY = 0.94;
        StudentInfoCard.Opacity = 0;

        var duration = TimeSpan.FromMilliseconds(200);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard { Duration = duration };

        var sx = new DoubleAnimation
        {
            From = 0.94,
            To = 1,
            Duration = duration,
            EasingFunction = ease,
        };
        var sy = new DoubleAnimation
        {
            From = 0.94,
            To = 1,
            Duration = duration,
            EasingFunction = ease,
        };
        var op = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = duration,
            EasingFunction = ease,
        };
        Storyboard.SetTarget(sx, scale);
        Storyboard.SetTargetProperty(sx, "ScaleX");
        Storyboard.SetTarget(sy, scale);
        Storyboard.SetTargetProperty(sy, "ScaleY");
        Storyboard.SetTarget(op, StudentInfoCard);
        Storyboard.SetTargetProperty(op, "Opacity");
        sb.Children.Add(sx);
        sb.Children.Add(sy);
        sb.Children.Add(op);
        sb.Begin();
    }

    private void PositionStudentInfoCard(FrameworkElement anchor)
    {
        if (anchor.ActualWidth <= 0 || anchor.ActualHeight <= 0) return;

        StudentInfoCard.Measure(new Size(320, double.PositiveInfinity));
        var cardW = StudentInfoCard.DesiredSize.Width;
        var cardH = StudentInfoCard.DesiredSize.Height;
        if (cardW <= 0) cardW = 160;
        if (cardH <= 0) cardH = 48;

        var toOverlay = anchor.TransformToVisual(InfoOverlay);
        var topLeft = toOverlay.TransformPoint(new Point(0, 0));
        var bottomRight = toOverlay.TransformPoint(new Point(anchor.ActualWidth, anchor.ActualHeight));

        var x = bottomRight.X;
        var y = topLeft.Y;

        var overlayW = InfoOverlay.ActualWidth > 0 ? InfoOverlay.ActualWidth : PageRoot.ActualWidth;
        var overlayH = InfoOverlay.ActualHeight > 0 ? InfoOverlay.ActualHeight : PageRoot.ActualHeight;

        if (x + cardW > overlayW && topLeft.X >= cardW)
            x = topLeft.X - cardW;

        y = Math.Clamp(y, 0, Math.Max(0, overlayH - cardH));

        Canvas.SetLeft(StudentInfoCard, x);
        Canvas.SetTop(StudentInfoCard, y);
    }

    private void HideStudentInfoPopup()
    {
        _hoverTimer.Stop();
        StudentInfoCard.Visibility = Visibility.Collapsed;
    }
}