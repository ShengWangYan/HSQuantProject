using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.UI;

namespace HensieyeQuant.Controls;

public sealed partial class SeatMap3DView : UserControl
{
    public event EventHandler<int>? SeatPicked;
    public event EventHandler? CameraChanged;
    public event EventHandler<SeatDragEventArgs>? SeatDragEnded;

    public readonly record struct SeatPlacementInfo(float X, float Z, long StudentId);

    public sealed class SeatDragEventArgs(int index, float x, float z) : EventArgs
    {
        public int Index { get; } = index;
        public float X { get; } = x;
        public float Z { get; } = z;
    }

    private const double SpacingX = 1.15;
    private const double SpacingZ = 1.05;
    private const float FovRad = (float)(48 * Math.PI / 180);
    private const float MinDist = 6f;
    private const float MaxDist = 36f;
    private const double MaxPolar = Math.PI * 0.48;
    private const int OrbitRenderIntervalMs = 40;
    private const int DragRenderIntervalMs = 40;
    private const double SeatDragThresholdPx = 10;
    private const int SsaaScaleFull = 2;
    private const int SsaaScaleFast = 1;

    [Flags]
    private enum MeshFlags
    {
        None = 0,
        Backdrop = 1,
        DoubleSided = 2,
    }

    private IReadOnlyList<SeatPlacementInfo> _placements = Array.Empty<SeatPlacementInfo>();
    private IReadOnlyDictionary<long, string> _names = new Dictionary<long, string>();
    private bool _lightTheme;

    private double _azimuth = 0.65;
    private double _elevation = 0.52;
    private double _distance = 15;

    private int _highlightIndex = -1;
    private bool _renderHooked;
    private bool _dirty = true;
    private long _lastRenderMs;
    private SceneTheme _cachedTheme;
    private SolidColorBrush? _labelBrush;
    private WriteableBitmap? _frameBuffer;
    private int _bufferW;
    private int _bufferH;
    private byte[]? _hiColorBuffer;
    private float[]? _depthBuffer;
    private int _hiW;
    private int _hiH;
    private readonly List<RasterFace> _rasterFaces = new(8192);
    private static readonly Vector3 WorldLightDir = Vector3.Normalize(new Vector3(-0.35f, -0.92f, -0.18f));

    private bool _orbiting;
    private bool _draggingSeat;
    private int _dragSeatIndex = -1;
    private int _pendingSeatDragIndex = -1;
    private Point _orbitStart;
    private double _orbitAz0;
    private double _orbitEl0;

    private bool _layoutEditMode;
    private bool _hasDragPreview;
    private float _dragPreviewX;
    private float _dragPreviewZ;

    private DispatcherTimer? _cameraTimer;

    private readonly List<DeskSlot> _desks = new();
    private readonly List<SceneMesh> _roomMeshes = new();
    private readonly List<SceneMesh> _deskMeshes = new();

    private sealed class DeskSlot
    {
        public int Index { get; init; }
        public Vector3 Center { get; init; }
        public Vector3 Min { get; init; }
        public Vector3 Max { get; init; }
        public float TopY { get; init; }
        public bool Occupied { get; init; }
        public string Label { get; init; } = "";
    }

    private readonly record struct SceneTheme(
        Color Floor,
        Color DeskYellow,
        Color DeskLeg,
        Color DeskDrawer,
        Color DeskTopAccent,
        Color PodiumWood,
        Color PodiumPanel,
        Color StepFace,
        Color StepTop,
        Color Blackboard,
        Color BlackboardFrame,
        Color Wall,
        Color Occupied,
        Color Highlight,
        Color Label);

    private sealed class SceneMesh
    {
        public required Vector3[] Corners;
        public required Color Fill;
        public int SeatIndex { get; init; } = -1;
        public MeshFlags Flags { get; init; }
        public double SortDepth { get; set; }
    }

    private sealed class RasterFace
    {
        public float X0, Y0, Z0, X1, Y1, Z1, X2, Y2, Z2, X3, Y3, Z3;
        public Color Fill;
    }

    public SeatMap3DView()
    {
        InitializeComponent();
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerWheelChanged += OnPointerWheelChanged;
        PointerCanceled += OnPointerReleased;
    }

    public bool LayoutEditMode
    {
        get => _layoutEditMode;
        set => _layoutEditMode = value;
    }

    public void ApplyLayout(
        IReadOnlyList<SeatPlacementInfo> placements,
        IReadOnlyDictionary<long, string> names,
        bool lightTheme,
        double cameraAzimuth,
        double cameraElevation,
        double cameraDistance)
    {
        _placements = placements;
        _names = names;
        _lightTheme = lightTheme;
        _azimuth = cameraAzimuth;
        _elevation = cameraElevation;
        _distance = Math.Clamp(cameraDistance, MinDist, MaxDist);
        _cachedTheme = Theme();
        Background = new SolidColorBrush(_cachedTheme.Floor);
        _labelBrush = new SolidColorBrush(_cachedTheme.Label);
        RebuildSceneGraph();
        Invalidate();
    }

    public void SetHighlightIndex(int index)
    {
        if (_highlightIndex == index) return;
        _highlightIndex = index;
        Invalidate();
    }

    /// <summary>拖放结束后仅更新单桌坐标，避免整场景 ApplyLayout。</summary>
    public void CommitDragPlacement(int index, float x, float z)
    {
        if (index < 0 || index >= _placements.Count) return;
        var list = _placements.ToList();
        var cur = list[index];
        list[index] = new SeatPlacementInfo(x, z, cur.StudentId);
        _placements = list;
        RebuildRoomMeshes();
        RebuildDeskMeshes();
        Invalidate();
    }

    public int PickAt(double x, double y)
    {
        if (ActualWidth < 1 || ActualHeight < 1) return -1;
        var ray = ScreenToWorldRay(x, y);
        if (ray is null) return -1;

        var best = -1;
        var bestT = float.MaxValue;
        foreach (var d in _desks)
        {
            if (RayIntersectsAabb(ray.Value.origin, ray.Value.dir, d.Min, d.Max, out var t) && t < bestT)
            {
                bestT = t;
                best = d.Index;
            }
        }

        return best;
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e) => Invalidate();

    private void Invalidate()
    {
        _dirty = true;
        if (_renderHooked) return;
        _renderHooked = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnRendering(object? sender, object e)
    {
        if (!_dirty) return;
        if (_orbiting || _draggingSeat)
        {
            var now = Environment.TickCount64;
            var gap = _draggingSeat ? DragRenderIntervalMs : OrbitRenderIntervalMs;
            if (now - _lastRenderMs < gap) return;
            _lastRenderMs = now;
        }

        _dirty = false;
        RenderFrame();
        if (!_orbiting && !_draggingSeat)
        {
            _renderHooked = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private int EffectiveSsaaScale =>
        _orbiting || _draggingSeat ? SsaaScaleFast : SsaaScaleFull;

    private void RebuildSceneGraph()
    {
        _hasDragPreview = false;
        RebuildRoomMeshes();
        RebuildDeskMeshes();
    }

    private void RebuildRoomMeshes()
    {
        _roomMeshes.Clear();
        var t = Theme();
        var (roomWidth, roomDepth) = ComputeRoomExtents(_placements);

        AddBoxMesh(_roomMeshes, -1,
            new Vector3((float)(-roomWidth / 2 - 2.5), 0, (float)(-roomDepth / 2 - 2)),
            new Vector3((float)(roomWidth / 2 + 2.5), 0.03f, (float)(roomDepth / 2 + 4)),
            t.Floor, MeshFlags.DoubleSided);

        AddClassroomFront(_roomMeshes, (float)roomWidth, (float)roomDepth, t);
        AddPodiumWithSteps(_roomMeshes, (float)roomWidth, (float)roomDepth, t);
    }

    private void RebuildDeskMeshes()
    {
        _deskMeshes.Clear();
        _desks.Clear();
        var t = Theme();

        for (var index = 0; index < _placements.Count; index++)
        {
            var p = _placements[index];
            var x = p.X;
            var z = p.Z;
            if (_draggingSeat && index == _dragSeatIndex && _hasDragPreview)
            {
                x = _dragPreviewX;
                z = _dragPreviewZ;
            }

            var sid = p.StudentId;
            var occupied = sid != 0;
            var name = occupied && _names.TryGetValue(sid, out var n) ? n : "—";
            if (name.Length > 8) name = name[..8] + "…";

            var slot = AddStudentDesk(_deskMeshes, index, x, z, t, occupied);
            _desks.Add(new DeskSlot
            {
                Index = slot.Index,
                Center = slot.Center,
                Min = slot.Min,
                Max = slot.Max,
                TopY = slot.TopY,
                Occupied = occupied,
                Label = occupied ? name : "",
            });
        }
    }

    private static (double width, double depth) ComputeRoomExtents(IReadOnlyList<SeatPlacementInfo> placements)
    {
        if (placements.Count == 0) return (8, 6);
        var minX = placements.Min(p => p.X);
        var maxX = placements.Max(p => p.X);
        var minZ = placements.Min(p => p.Z);
        var maxZ = placements.Max(p => p.Z);
        return (Math.Max(6, maxX - minX + 2.5), Math.Max(5, maxZ - minZ + 2.5));
    }

    private static DeskSlot AddStudentDesk(
        List<SceneMesh> list,
        int seatIndex,
        float x,
        float z,
        SceneTheme t,
        bool occupied)
    {
        const float halfW = 0.44f;
        const float halfD = 0.27f;
        const float topY = 0.76f;
        const float topThick = 0.042f;
        const float legW = 0.05f;
        const float legD = 0.06f;
        const float legH = topY - topThick;
        const float legInsetX = 0.1f;

        var legL = new Vector3(x - halfW + legInsetX, 0, z - legD * 0.5f);
        var legR = new Vector3(x + halfW - legInsetX - legW, 0, z - legD * 0.5f);

        AddBoxMesh(list, seatIndex, legL, legL + new Vector3(legW, legH, legD), t.DeskLeg);
        AddBoxMesh(list, seatIndex, legR, legR + new Vector3(legW, legH, legD), t.DeskLeg);

        var drawerMin = new Vector3(x - halfW + 0.06f, 0.12f, z - halfD + 0.04f);
        var drawerMax = new Vector3(x + halfW - 0.06f, topY - topThick - 0.02f, z + halfD - 0.02f);
        AddBoxMesh(list, seatIndex, drawerMin, drawerMax, t.DeskDrawer);

        var topMin = new Vector3(x - halfW, topY - topThick, z - halfD);
        var topMax = new Vector3(x + halfW, topY, z + halfD);
        AddBoxMesh(list, seatIndex, topMin, topMax, t.DeskYellow);

        AddBoxMesh(list, seatIndex,
            new Vector3(x - halfW + 0.02f, topY - topThick, z - halfD - 0.02f),
            new Vector3(x + halfW - 0.02f, topY - 0.01f, z - halfD + 0.02f),
            Blend(t.DeskYellow, t.DeskTopAccent, 0.35f));

        if (occupied)
        {
            AddBoxMesh(list, seatIndex,
                new Vector3(x - 0.18f, topY + 0.004f, z - 0.05f),
                new Vector3(x + 0.18f, topY + 0.018f, z + 0.12f),
                Blend(t.DeskYellow, t.Occupied, 0.22f));
        }

        var pickMin = new Vector3(x - halfW, 0, z - halfD - 0.03f);
        var pickMax = new Vector3(x + halfW, topY + 0.02f, z + halfD);
        return new DeskSlot
        {
            Index = seatIndex,
            Center = new Vector3(x, topY, z),
            Min = pickMin,
            Max = pickMax,
            TopY = topY,
        };
    }

    private static void AddPodiumWithSteps(List<SceneMesh> list, float roomWidth, float roomDepth, SceneTheme t)
    {
        var frontZ = roomDepth / 2f;
        const float podiumHalfW = 1.05f;
        const float platformH = 0.32f;

        for (var step = 0; step < 3; step++)
        {
            var rise = 0.07f * (step + 1);
            var z0 = frontZ + 0.12f + step * 0.24f;
            var z1 = z0 + 0.22f;
            var stepHalfW = podiumHalfW + 0.35f - step * 0.05f;
            AddBoxMesh(list, -1,
                new Vector3(-stepHalfW, 0, z0),
                new Vector3(stepHalfW, rise, z1),
                step == 2 ? t.StepTop : t.StepFace);
        }

        var platZ0 = frontZ + 0.84f;
        var platZ1 = frontZ + 1.38f;
        AddBoxMesh(list, -1,
            new Vector3(-podiumHalfW - 0.15f, platformH, platZ0),
            new Vector3(podiumHalfW + 0.15f, platformH + 0.08f, platZ1),
            t.PodiumWood);

        var bodyBase = platformH + 0.08f;
        var bodyTopY = 1.02f;
        AddBoxMesh(list, -1,
            new Vector3(-podiumHalfW, bodyBase, platZ0 + 0.08f),
            new Vector3(podiumHalfW, bodyTopY, platZ1 - 0.06f),
            t.PodiumWood);

        AddBoxMesh(list, -1,
            new Vector3(-podiumHalfW - 0.02f, bodyBase, platZ0 - 0.02f),
            new Vector3(podiumHalfW + 0.02f, bodyTopY - 0.05f, platZ0 + 0.1f),
            t.PodiumPanel);

        AddBoxMesh(list, -1,
            new Vector3(-podiumHalfW + 0.08f, bodyTopY - 0.05f, platZ0 - 0.04f),
            new Vector3(podiumHalfW - 0.08f, bodyTopY + 0.04f, platZ1 - 0.12f),
            Blend(t.PodiumWood, t.DeskTopAccent, 0.2f));
    }

    private static void AddClassroomFront(List<SceneMesh> list, float roomWidth, float roomDepth, SceneTheme t)
    {
        var frontZ = roomDepth / 2f;
        var wallW = Math.Max(roomWidth + 3.5f, 8f);
        var backdrop = MeshFlags.Backdrop | MeshFlags.DoubleSided;
        AddBoxMesh(list, -1,
            new Vector3(-wallW / 2f, 0, frontZ + 1.88f),
            new Vector3(wallW / 2f, 2.6f, frontZ + 2.2f),
            t.Wall, backdrop);

        var boardW = Math.Min(wallW - 1.2f, 7.2f);
        AddBoxMesh(list, -1,
            new Vector3(-boardW / 2f, 0.95f, frontZ + 1.62f),
            new Vector3(boardW / 2f, 2.05f, frontZ + 1.92f),
            t.Blackboard, backdrop);
        AddBoxMesh(list, -1,
            new Vector3(-boardW / 2f - 0.08f, 0.88f, frontZ + 1.58f),
            new Vector3(boardW / 2f + 0.08f, 2.12f, frontZ + 1.96f),
            t.BlackboardFrame, backdrop);
    }

    private static Color Blend(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0, 1);
        static byte L(byte x, byte y, float w) => (byte)Math.Clamp(x + (y - x) * w, 0, 255);
        return Color.FromArgb(
            255,
            L(a.R, b.R, t),
            L(a.G, b.G, t),
            L(a.B, b.B, t));
    }

    private void RenderFrame()
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 1 || h < 1) return;

        var bw = Math.Max(1, (int)Math.Round(w));
        var bh = Math.Max(1, (int)Math.Round(h));
        EnsureFrameBuffer(bw, bh);

        var ssaa = EffectiveSsaaScale;
        var rw = bw * ssaa;
        var rh = bh * ssaa;
        EnsureHiBuffers(rw, rh);
        var hiAspect = (float)(rw / (double)rh);
        var camHi = BuildCamera(hiAspect);
        _rasterFaces.Clear();

        foreach (var mesh in _roomMeshes)
            CollectFaces(mesh, camHi, _rasterFaces, rw, rh);
        foreach (var mesh in _deskMeshes)
            CollectFaces(mesh, camHi, _rasterFaces, rw, rh);

        if (_highlightIndex >= 0 && _highlightIndex < _desks.Count)
        {
            var d = _desks[_highlightIndex];
            AppendHighlightBox(d.Min, d.Max, _cachedTheme.Highlight, camHi, rw, rh);
        }

        RasterSceneToBitmap(_frameBuffer!, _cachedTheme.Floor, rw, rh);

        SceneImage.Source = _frameBuffer;

        var camUi = BuildCamera((float)(bw / (double)bh));
        LabelCanvas.Children.Clear();
        if (_orbiting && !_draggingSeat) return;

        foreach (var d in _desks)
        {
            if (!d.Occupied || string.IsNullOrEmpty(d.Label)) continue;
            if (!TryProjectPoint(d.Center + new Vector3(0, 0.14f, 0), camUi, bw, bh, MeshFlags.None, out var sx, out var sy))
                continue;

            var tb = new TextBlock
            {
                Text = d.Label,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = _labelBrush,
            };
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(tb, sx - tb.DesiredSize.Width / 2);
            Canvas.SetTop(tb, sy - tb.DesiredSize.Height / 2);
            LabelCanvas.Children.Add(tb);
        }
    }

    private void EnsureFrameBuffer(int w, int h)
    {
        if (_frameBuffer is not null && _bufferW == w && _bufferH == h) return;
        _bufferW = w;
        _bufferH = h;
        _frameBuffer = new WriteableBitmap(w, h);
    }

    private void EnsureHiBuffers(int w, int h)
    {
        if (_hiColorBuffer is not null && _hiW == w && _hiH == h) return;
        _hiW = w;
        _hiH = h;
        _hiColorBuffer = new byte[w * h * 4];
        _depthBuffer = new float[w * h];
    }

    private void CollectFaces(SceneMesh mesh, CameraState cam, List<RasterFace> faces, double w, double h)
    {
        var corners = mesh.Corners;
        if (corners.Length != 8) return;

        ReadOnlySpan<int[]> quads =
        [
            [0, 1, 2, 3],
            [4, 5, 6, 7],
            [0, 1, 5, 4],
            [2, 3, 7, 6],
            [0, 3, 7, 4],
            [1, 2, 6, 5],
        ];

        foreach (var q in quads)
        {
            var visible = FaceVisible(corners, q, cam);
            if (visible)
                EmitFace(mesh, corners, q, cam, faces, w, h, reverse: false);
            else if ((mesh.Flags & MeshFlags.DoubleSided) != 0)
                EmitFace(mesh, corners, q, cam, faces, w, h, reverse: true);
        }
    }

    private static void EmitFace(
        SceneMesh mesh,
        Vector3[] corners,
        int[] q,
        CameraState cam,
        List<RasterFace> faces,
        double w,
        double h,
        bool reverse)
    {
        var idx = reverse ? new[] { q[0], q[3], q[2], q[1] } : q;
        if (!TryProjectQuad(corners, idx, cam, w, h, mesh.Flags,
                out var x0, out var y0, out var z0,
                out var x1, out var y1, out var z1,
                out var x2, out var y2, out var z2,
                out var x3, out var y3, out var z3))
            return;

        var a = corners[idx[0]];
        var b = corners[idx[1]];
        var c = corners[idx[2]];
        var normal = Vector3.Normalize(Vector3.Cross(b - a, c - a));
        if (reverse) normal = -normal;
        var shaded = ShadeColor(mesh.Fill, normal);

        faces.Add(new RasterFace
        {
            X0 = x0, Y0 = y0, Z0 = z0,
            X1 = x1, Y1 = y1, Z1 = z1,
            X2 = x2, Y2 = y2, Z2 = z2,
            X3 = x3, Y3 = y3, Z3 = z3,
            Fill = shaded,
        });
    }

    private static bool TryProjectQuad(
        Vector3[] corners,
        int[] idx,
        CameraState cam,
        double w,
        double h,
        MeshFlags flags,
        out float x0, out float y0, out float z0,
        out float x1, out float y1, out float z1,
        out float x2, out float y2, out float z2,
        out float x3, out float y3, out float z3)
    {
        x0 = y0 = z0 = x1 = y1 = z1 = x2 = y2 = z2 = x3 = y3 = z3 = 0;
        if (!ProjectCorner(corners[idx[0]], cam, w, h, flags, out x0, out y0, out z0)) return false;
        if (!ProjectCorner(corners[idx[1]], cam, w, h, flags, out x1, out y1, out z1)) return false;
        if (!ProjectCorner(corners[idx[2]], cam, w, h, flags, out x2, out y2, out z2)) return false;
        if (!ProjectCorner(corners[idx[3]], cam, w, h, flags, out x3, out y3, out z3)) return false;
        return true;
    }

    private static bool ProjectCorner(
        Vector3 world,
        CameraState cam,
        double width,
        double height,
        MeshFlags flags,
        out float sx,
        out float sy,
        out float vz)
    {
        sx = sy = 0;
        vz = ViewDepth(world, cam);
        var vp = cam.View * cam.Projection;
        var clip = Vector4.Transform(new Vector4(world, 1), vp);
        if (Math.Abs(clip.W) < 1e-4f)
            clip.W = clip.W < 0 ? -1e-4f : 1e-4f;
        var ndc = clip / clip.W;
        if (Math.Abs(ndc.X) > 3.5f || Math.Abs(ndc.Y) > 3.5f)
            return false;
        ndc.X = Math.Clamp(ndc.X, -2.8f, 2.8f);
        ndc.Y = Math.Clamp(ndc.Y, -2.8f, 2.8f);
        sx = (float)((ndc.X + 1) * 0.5 * width);
        sy = (float)((1 - ndc.Y) * 0.5 * height);
        return true;
    }

    private static Color ShadeColor(Color baseColor, Vector3 worldNormal)
    {
        var ndotl = Math.Max(0.15f, Vector3.Dot(worldNormal, -WorldLightDir));
        var lit = 0.38f + 0.62f * ndotl;
        if (worldNormal.Y > 0.82f) lit += 0.08f;
        if (worldNormal.Y < -0.5f) lit *= 0.82f;
        lit = Math.Clamp(lit, 0, 1.12f);
        static byte S(byte v, float m) => (byte)Math.Clamp(v * m, 0, 255);
        return Color.FromArgb(255, S(baseColor.R, lit), S(baseColor.G, lit), S(baseColor.B, lit));
    }

    private static bool FaceVisible(Vector3[] corners, int[] q, CameraState cam)
    {
        var a = corners[q[0]];
        var b = corners[q[1]];
        var c = corners[q[2]];
        var normal = Vector3.Normalize(Vector3.Cross(b - a, c - a));
        var view = Vector3.Normalize(cam.Eye - (a + b + c) / 3f);
        return Vector3.Dot(normal, view) > 0;
    }

    private static void AddBoxMesh(
        List<SceneMesh> list,
        int seatIndex,
        Vector3 min,
        Vector3 max,
        Color color,
        MeshFlags flags = MeshFlags.DoubleSided)
    {
        list.Add(new SceneMesh
        {
            SeatIndex = seatIndex,
            Fill = color,
            Flags = flags,
            Corners =
            [
                new(min.X, min.Y, min.Z),
                new(max.X, min.Y, min.Z),
                new(max.X, min.Y, max.Z),
                new(min.X, min.Y, max.Z),
                new(min.X, max.Y, min.Z),
                new(max.X, max.Y, min.Z),
                new(max.X, max.Y, max.Z),
                new(min.X, max.Y, max.Z),
            ],
        });
    }

    private void AppendHighlightBox(Vector3 min, Vector3 max, Color color, CameraState cam, double w, double h)
    {
        var mesh = new SceneMesh
        {
            SeatIndex = -1,
            Fill = color,
            Flags = MeshFlags.DoubleSided,
            Corners =
            [
                new(min.X, min.Y, min.Z),
                new(max.X, min.Y, min.Z),
                new(max.X, min.Y, max.Z),
                new(min.X, min.Y, max.Z),
                new(min.X, max.Y, min.Z),
                new(max.X, max.Y, min.Z),
                new(max.X, max.Y, max.Z),
                new(min.X, max.Y, max.Z),
            ],
        };
        CollectFaces(mesh, cam, _rasterFaces, w, h);
    }

    private sealed record CameraState(Vector3 Eye, Vector3 Target, Matrix4x4 View, Matrix4x4 Projection);

    private CameraState BuildCamera(float aspect)
    {
        var (_, roomDepth) = ComputeRoomExtents(_placements);
        var targetY = 0.45f;
        var target = new Vector3(0, targetY, (float)(-roomDepth * 0.25));
        var dist = (float)_distance;
        var el = (float)_elevation;
        var az = (float)_azimuth;
        var cx = dist * MathF.Cos(el) * MathF.Sin(az);
        var cy = dist * MathF.Sin(el) + targetY;
        var cz = dist * MathF.Cos(el) * MathF.Cos(az);
        var eye = new Vector3(cx, cy, cz);

        var view = Matrix4x4.CreateLookAt(eye, target, Vector3.UnitY);
        aspect = Math.Max(0.2f, aspect);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(FovRad, aspect, 0.1f, 120f);
        return new CameraState(eye, target, view, proj);
    }

    private static float ViewDepth(Vector3 world, CameraState cam)
    {
        var v = Vector4.Transform(new Vector4(world, 1), cam.View);
        return v.Z;
    }

    private static bool TryProjectPoint(
        Vector3 world,
        CameraState cam,
        double width,
        double height,
        MeshFlags flags,
        out float sx,
        out float sy)
    {
        sx = sy = 0;
        var vp = cam.View * cam.Projection;
        var clip = Vector4.Transform(new Vector4(world, 1), vp);
        if (clip.W <= 1e-4f)
            clip.W = 1e-4f;

        var ndc = clip / clip.W;
        if (ndc.X < -2.8f || ndc.X > 2.8f || ndc.Y < -2.8f || ndc.Y > 2.8f)
            return false;

        sx = (float)((ndc.X + 1) * 0.5 * width);
        sy = (float)((1 - ndc.Y) * 0.5 * height);
        return true;
    }

    private (Vector3 origin, Vector3 dir)? ScreenToWorldRay(double x, double y)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 1 || h < 1) return null;

        var aspect = (float)(w / h);
        var cam = BuildCamera(aspect);
        var vp = cam.View * cam.Projection;
        if (!Matrix4x4.Invert(vp, out var inv)) return null;

        var ndcX = (float)(x / w * 2 - 1);
        var ndcY = (float)(1 - y / h * 2);
        var near = Vector4.Transform(new Vector4(ndcX, ndcY, 0, 1), inv);
        var far = Vector4.Transform(new Vector4(ndcX, ndcY, 1, 1), inv);
        if (Math.Abs(near.W) < 1e-6f || Math.Abs(far.W) < 1e-6f) return null;
        near /= near.W;
        far /= far.W;
        var o = new Vector3(near.X, near.Y, near.Z);
        var d = Vector3.Normalize(new Vector3(far.X, far.Y, far.Z) - o);
        return (o, d);
    }

    private static bool RayIntersectsAabb(Vector3 origin, Vector3 dir, Vector3 min, Vector3 max, out float t)
    {
        t = 0;
        var tmax = float.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            var o = i switch { 0 => origin.X, 1 => origin.Y, _ => origin.Z };
            var d = i switch { 0 => dir.X, 1 => dir.Y, _ => dir.Z };
            var mn = i switch { 0 => min.X, 1 => min.Y, _ => min.Z };
            var mx = i switch { 0 => max.X, 1 => max.Y, _ => max.Z };
            if (Math.Abs(d) < 1e-8f)
            {
                if (o < mn || o > mx) return false;
                continue;
            }

            var t1 = (mn - o) / d;
            var t2 = (mx - o) / d;
            if (t1 > t2) (t1, t2) = (t2, t1);
            t = Math.Max(t, t1);
            tmax = Math.Min(tmax, t2);
            if (t > tmax) return false;
        }

        return tmax >= 0;
    }

    private SceneTheme Theme()
    {
        if (_lightTheme)
        {
            return new SceneTheme(
                Floor: Color.FromArgb(255, 198, 190, 178),
                DeskYellow: Color.FromArgb(255, 244, 210, 78),
                DeskLeg: Color.FromArgb(255, 168, 138, 48),
                DeskDrawer: Color.FromArgb(255, 218, 182, 62),
                DeskTopAccent: Color.FromArgb(255, 255, 232, 140),
                PodiumWood: Color.FromArgb(255, 120, 82, 48),
                PodiumPanel: Color.FromArgb(255, 86, 58, 36),
                StepFace: Color.FromArgb(255, 176, 168, 158),
                StepTop: Color.FromArgb(255, 194, 186, 174),
                Blackboard: Color.FromArgb(255, 46, 92, 72),
                BlackboardFrame: Color.FromArgb(255, 92, 68, 44),
                Wall: Color.FromArgb(255, 236, 232, 220),
                Occupied: Color.FromArgb(255, 64, 128, 196),
                Highlight: Color.FromArgb(255, 0, 120, 212),
                Label: Color.FromArgb(255, 26, 26, 26));
        }

        return new SceneTheme(
            Floor: Color.FromArgb(255, 72, 68, 64),
            DeskYellow: Color.FromArgb(255, 228, 186, 54),
            DeskLeg: Color.FromArgb(255, 148, 118, 38),
            DeskDrawer: Color.FromArgb(255, 198, 158, 48),
            DeskTopAccent: Color.FromArgb(255, 248, 218, 96),
            PodiumWood: Color.FromArgb(255, 102, 68, 40),
            PodiumPanel: Color.FromArgb(255, 72, 46, 28),
            StepFace: Color.FromArgb(255, 98, 92, 86),
            StepTop: Color.FromArgb(255, 112, 106, 98),
            Blackboard: Color.FromArgb(255, 32, 68, 52),
            BlackboardFrame: Color.FromArgb(255, 78, 56, 36),
            Wall: Color.FromArgb(255, 58, 56, 54),
            Occupied: Color.FromArgb(255, 52, 118, 178),
            Highlight: Color.FromArgb(255, 0, 120, 212),
            Label: Color.FromArgb(255, 248, 248, 248));
    }

    public bool TryPickFloor(double sx, double sy, out float worldX, out float worldZ)
    {
        worldX = worldZ = 0;
        var ray = ScreenToWorldRay(sx, sy);
        if (ray is null) return false;
        var dy = ray.Value.dir.Y;
        if (Math.Abs(dy) < 1e-5f) return false;
        var t = -ray.Value.origin.Y / dy;
        if (t < 0) return false;
        var hit = ray.Value.origin + ray.Value.dir * t;
        worldX = hit.X;
        worldZ = hit.Z;
        return true;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(this).Position;
        _orbitStart = pos;
        _orbitAz0 = _azimuth;
        _orbitEl0 = _elevation;

        if (_layoutEditMode)
        {
            var desk = PickAt(pos.X, pos.Y);
            if (desk >= 0)
            {
                CapturePointer(e.Pointer);
                _pendingSeatDragIndex = desk;
                _draggingSeat = false;
                _dragSeatIndex = desk;
                _orbiting = false;
                _hasDragPreview = false;
                SetHighlightIndex(desk);
                return;
            }
        }

        CapturePointer(e.Pointer);
        _orbiting = true;
        _draggingSeat = false;
        Invalidate();
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(this).Position;
        if (_pendingSeatDragIndex >= 0 && !_draggingSeat)
        {
            var pdx = pos.X - _orbitStart.X;
            var pdy = pos.Y - _orbitStart.Y;
            if (pdx * pdx + pdy * pdy >= SeatDragThresholdPx * SeatDragThresholdPx)
            {
                _draggingSeat = true;
                _dragSeatIndex = _pendingSeatDragIndex;
                _pendingSeatDragIndex = -1;
                _hasDragPreview = false;
                Invalidate();
            }
            else
                return;
        }

        if (_draggingSeat && _dragSeatIndex >= 0)
        {
            if (TryPickFloor(pos.X, pos.Y, out var fx, out var fz))
            {
                _dragPreviewX = fx;
                _dragPreviewZ = fz;
                _hasDragPreview = true;
                RebuildDeskMeshes();
            }

            SetHighlightIndex(_dragSeatIndex);
            Invalidate();
            return;
        }

        if (!_orbiting) return;
        var dx = pos.X - _orbitStart.X;
        var dy = pos.Y - _orbitStart.Y;
        _azimuth = _orbitAz0 + dx * 0.008;
        _elevation = Math.Clamp(_orbitEl0 + dy * 0.006, 0.12, MaxPolar);
        Invalidate();
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(this).Position;
        if (_draggingSeat || _pendingSeatDragIndex >= 0)
        {
            var picked = _draggingSeat ? _dragSeatIndex : _pendingSeatDragIndex;
            var wasDrag = _draggingSeat && _hasDragPreview;
            _draggingSeat = false;
            _pendingSeatDragIndex = -1;
            ReleasePointerCapture(e.Pointer);
            if (wasDrag)
                SeatDragEnded?.Invoke(this, new SeatDragEventArgs(picked, _dragPreviewX, _dragPreviewZ));
            else if (picked >= 0)
                SeatPicked?.Invoke(this, picked);
            _dragSeatIndex = -1;
            _hasDragPreview = false;
            RebuildDeskMeshes();
            _dirty = true;
            Invalidate();
            return;
        }

        if (!_orbiting) return;
        _orbiting = false;
        ReleasePointerCapture(e.Pointer);
        _renderHooked = false;
        CompositionTarget.Rendering -= OnRendering;
        _dirty = true;
        Invalidate();

        var tapDx = pos.X - _orbitStart.X;
        var tapDy = pos.Y - _orbitStart.Y;
        var tap = tapDx * tapDx + tapDy * tapDy < 36;
        if (tap)
        {
            var idx = PickAt(pos.X, pos.Y);
            if (idx >= 0)
                SeatPicked?.Invoke(this, idx);
        }
        else
            ScheduleCameraPost();
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        _distance = Math.Clamp(_distance - delta * 0.012, MinDist, MaxDist);
        Invalidate();
        ScheduleCameraPost();
        e.Handled = true;
    }

    private void ScheduleCameraPost()
    {
        _cameraTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _cameraTimer.Stop();
        _cameraTimer.Tick -= CameraTimer_Tick;
        _cameraTimer.Tick += CameraTimer_Tick;
        _cameraTimer.Start();
    }

    private void CameraTimer_Tick(object? sender, object e)
    {
        _cameraTimer?.Stop();
        CameraChanged?.Invoke(this, EventArgs.Empty);
    }

    public void NotifyCameraFromHost(double azimuth, double elevation, double distance)
    {
        _azimuth = azimuth;
        _elevation = elevation;
        _distance = Math.Clamp(distance, MinDist, MaxDist);
        Invalidate();
    }

    public (double Azimuth, double Elevation, double Distance) GetCamera() => (_azimuth, _elevation, _distance);

    private void RasterSceneToBitmap(WriteableBitmap bitmap, Color clear, int renderW, int renderH)
    {
        var hi = _hiColorBuffer!;
        FillSolid(hi, clear);
        var depth = _depthBuffer!;
        Array.Fill(depth, float.NegativeInfinity);
        foreach (var f in _rasterFaces)
            FillConvexQuad(hi, depth, renderW, renderH, f);

        DownscaleHiToBitmap(hi, renderW, renderH, bitmap);
        bitmap.Invalidate();
    }

    private static void DownscaleHiToBitmap(byte[] hi, int hiW, int hiH, WriteableBitmap lo)
    {
        var loW = lo.PixelWidth;
        var loH = lo.PixelHeight;
        if (hiW == loW && hiH == loH)
        {
            using var streamEq = lo.PixelBuffer.AsStream();
            streamEq.Write(hi, 0, hi.Length);
            return;
        }

        using var stream = lo.PixelBuffer.AsStream();
        var span = new byte[stream.Length];
        var scaleX = hiW / loW;
        var scaleY = hiH / loH;
        for (var y = 0; y < loH; y++)
        {
            var sy = y * scaleY;
            var sy1 = Math.Min(sy + 1, hiH - 1);
            for (var x = 0; x < loW; x++)
            {
                var sx = x * scaleX;
                var sx1 = Math.Min(sx + 1, hiW - 1);
                var i00 = (sy * hiW + sx) * 4;
                var i10 = (sy * hiW + sx1) * 4;
                var i01 = (sy1 * hiW + sx) * 4;
                var i11 = (sy1 * hiW + sx1) * 4;
                var o = (y * loW + x) * 4;
                span[o] = (byte)((hi[i00] + hi[i10] + hi[i01] + hi[i11]) / 4);
                span[o + 1] = (byte)((hi[i00 + 1] + hi[i10 + 1] + hi[i01 + 1] + hi[i11 + 1]) / 4);
                span[o + 2] = (byte)((hi[i00 + 2] + hi[i10 + 2] + hi[i01 + 2] + hi[i11 + 2]) / 4);
                span[o + 3] = 255;
            }
        }

        stream.Seek(0, System.IO.SeekOrigin.Begin);
        stream.Write(span, 0, span.Length);
    }

    private static void FillSolid(byte[] pixels, Color c)
    {
        var p = (uint)(255u << 24 | (uint)c.B << 16 | (uint)c.G << 8 | c.R);
        var ints = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        ints.Fill(p);
    }

    private static void FillConvexQuad(byte[] pixels, float[] depth, int bw, int bh, RasterFace f)
    {
        FillTriangle(pixels, depth, bw, bh, f.X0, f.Y0, f.Z0, f.X1, f.Y1, f.Z1, f.X2, f.Y2, f.Z2, f.Fill);
        FillTriangle(pixels, depth, bw, bh, f.X0, f.Y0, f.Z0, f.X2, f.Y2, f.Z2, f.X3, f.Y3, f.Z3, f.Fill);
    }

    private static void FillTriangle(
        byte[] pixels,
        float[] depth,
        int bw,
        int bh,
        float x0, float y0, float z0,
        float x1, float y1, float z1,
        float x2, float y2, float z2,
        Color c)
    {
        var minX = Math.Max(0, (int)Math.Floor(Math.Min(x0, Math.Min(x1, x2))));
        var maxX = Math.Min(bw - 1, (int)Math.Ceiling(Math.Max(x0, Math.Max(x1, x2))));
        var minY = Math.Max(0, (int)Math.Floor(Math.Min(y0, Math.Min(y1, y2))));
        var maxY = Math.Min(bh - 1, (int)Math.Ceiling(Math.Max(y0, Math.Max(y1, y2))));
        if (minX > maxX || minY > maxY) return;

        var area = Edge(x0, y0, x1, y1, x2, y2);
        if (Math.Abs(area) < 1e-4f) return;

        var stride = bw * 4;
        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5f;
            var row = y * stride;
            var di = y * bw;
            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5f;
                var w0 = Edge(x1, y1, x2, y2, px, py);
                var w1 = Edge(x2, y2, x0, y0, px, py);
                var w2 = Edge(x0, y0, x1, y1, px, py);
                if (area > 0 && (w0 < 0 || w1 < 0 || w2 < 0)) continue;
                if (area < 0 && (w0 > 0 || w1 > 0 || w2 > 0)) continue;

                var iz = (w0 * z0 + w1 * z1 + w2 * z2) / area;
                var dIdx = di + x;
                if (iz <= depth[dIdx]) continue;

                depth[dIdx] = iz;
                var o = row + x * 4;
                pixels[o] = (byte)c.B;
                pixels[o + 1] = (byte)c.G;
                pixels[o + 2] = (byte)c.R;
                pixels[o + 3] = 255;
            }
        }
    }

    private static float Edge(float ax, float ay, float bx, float by, float px, float py) =>
        (px - ax) * (by - ay) - (py - ay) * (bx - ax);
}