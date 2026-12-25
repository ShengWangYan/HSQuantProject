using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace HensieyeQuant.Services;

/// <summary>
/// 手势滚动：**按住内容拖动就能滚**（不用去够那条又细又滑的滚动条），
/// 并且自动区分"点击"和"滑动"。
///
/// ★ 要解决的问题（教室一体机上的真实反馈）：
///   表格 / 缘由记录 / 每日整理 里想往下看，只能去拖右侧那条滚动条 ——
///   滑块很细，手指一点就点偏；而且手指正好落在「＋ / －」那种小按钮上时，
///   想滑一下却把分数改了。用户要求："能滑，而且要自动判定是操作还是滑动"。
///
/// ★ 判定规则（就是触摸屏的通用做法）：
///   按下之后，**移动量没超过 <see cref="Slop"/> 有效像素 → 算点击**，
///   一切照旧（按钮照点、格子照点开；这里只手不插）；
///   一旦超过 → 这次手势算**滑动**，于是：
///     ① 把指针从"被按住的按钮"手里抢过来（<c>CapturePointer</c>）——
///        按钮丢了指针就不会再触发 Click，"滑过去"不会顺手改掉一格分数；
///     ② 内容跟着手指走（<c>ChangeView</c>，拖动时关掉动画，拖起来实时跟手）。
///
/// ★★ 真触摸 vs "被模拟成鼠标"（2026-10 分道扬镳，一体机手感的关键）：
///   · **真触摸**（手指，PointerDeviceType = Touch）：**全程放手给 ScrollViewer 自己**。
///     系统的原生平移**自带惯性**（松手会滑一段再停），就是手机那种手感，
///     手搓的"跟手 + 松手即停"比不了 —— 所以这里一点不插手。
///   · **被驱动模拟成鼠标**（一体机上很常见）：系统对鼠标拖动**根本不滚动**，
///     只能由我们接手：跟手拖动 + **轴锁定** + **松手惯性**（见 StartFling）。
///
/// ★ 与系统的原生平移**不抢**（第二道保险）：
///   接手前先看一眼"滚动位置是不是已经自己动过了" ——
///   动过就说明系统自己在平移，这次手势立刻**交还给系统**，我们全程不再插手。
///
/// ★ 轴锁定（斜着划不再左右漂）：
///   越过阈值那一刻按 |dx| vs |dy| **一次性定轴**，整段手势（含惯性）只滚那一个方向 ——
///   否则在表格里想竖着滚、手稍微歪一点，整张表会跟着左右晃（列滑走，人一错行就点错）。
///
/// ★ 只动滚动位置，不改任何布局：拖动过程不重新排版，所以不会卡。
/// </summary>
internal static class DragScroll
{
    /// <summary>
    /// 超过这个移动量（有效像素）才算"滑动"，否则一律当"点击"。
    /// ★ 16：教室里是**站着点**（在讲台上操作），手比坐着时抖得多 ——
    ///   原来取 12 是"坐着近距离点鼠标"的尺度，站着点时不时会把"点一下"当成"滑了一下"。
    ///   也不能太大：太大会变成"想滑却要划很远才动"，同样难用。
    /// </summary>
    private const double Slop = 16;

    /// <summary>这次滑动锁在哪条轴上（越过阈值时定一次，整段手势不变）。</summary>
    private enum Axis
    {
        /// <summary>还没定（还没越过阈值）。</summary>
        None,

        /// <summary>只允许左右滚。</summary>
        Horizontal,

        /// <summary>只允许上下滚。</summary>
        Vertical,
    }

    /// <summary>一次手势的状态。每次按下重置。</summary>
    private sealed class State
    {
        /// <summary>正在跟的指针（uint.MaxValue = 没在跟）。</summary>
        public uint PointerId = uint.MaxValue;

        /// <summary>按下时，指针在控件坐标系里的位置。</summary>
        public double StartX;
        public double StartY;

        /// <summary>按下时的滚动位置。</summary>
        public double StartH;
        public double StartV;

        /// <summary>越过阈值了 = 这次是滑动。</summary>
        public bool Dragging;

        /// <summary>发现系统自己在滚 → 这次手势交还系统，我们全程不插手。</summary>
        public bool HandedToSystem;

        /// <summary>这次滑动锁在哪条轴。</summary>
        public Axis Locked;

        // ---- 速度采样：用**最后一小段**的位移/耗时估松手速度（不是整段平均）----
        //   ★ 为什么不用整段平均：拖到一半停住再松手（很常见）时应该**没有**惯性，
        //     而按平均速度算就会硬甩出去 —— 那才是真的难用。

        /// <summary>上一次采样（位置 + 时刻）。</summary>
        public double PrevX;
        public double PrevY;
        public double PrevTicks;

        /// <summary>最近一次采样。</summary>
        public double LastX;
        public double LastY;
        public double LastTicks;

        /// <summary>松手惯性：速度（有效像素/毫秒）。</summary>
        public double FlingVx;
        public double FlingVy;

        /// <summary>跑惯性的计时器（懒建，一个容器一个，处理器只挂一次）。</summary>
        public DispatcherQueueTimer? Fling;
    }

    /// <summary>哪些控件已经挂过了（挂两遍会让一次滑动被处理两次）。</summary>
    private static readonly ConditionalWeakTable<ScrollViewer, State> Watched = new();

    /// <summary>给一个滚动容器挂上"拖动就能滚"。</summary>
    public static void Attach(ScrollViewer? view)
    {
        if (view is null) return;

        // 已经挂过就不要再挂：重复挂 = 同一次移动被驱动两遍（滚起来会跳）。
        if (Watched.TryGetValue(view, out _)) return;

        var state = new State();
        Watched.Add(view, state);

        // ★ handledEventsToo: true —— 必须的：手指往往先被里面的按钮/单元格接到，
        //   事件被标了 Handled 就不会再往上冒；这里要的是"不管谁接了，我都要知道"。
        view.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, e) => OnPressed(view, state, e)), true);
        view.AddHandler(UIElement.PointerMovedEvent,
            new PointerEventHandler((_, e) => OnMoved(view, state, e)), true);
        view.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler((_, e) => OnFinished(view, state, e)), true);
        view.AddHandler(UIElement.PointerCanceledEvent,
            new PointerEventHandler((_, e) => OnFinished(view, state, e)), true);
        view.AddHandler(UIElement.PointerCaptureLostEvent,
            new PointerEventHandler((_, e) => OnFinished(view, state, e)), true);
    }

    /// <summary>
    /// 给一个列表（ListView 等）挂上：它里面那个滚动容器要等模板套上才存在，
    /// 所以这一步要等 Loaded 之后再做。
    /// </summary>
    public static void AttachToList(ListView? list)
    {
        if (list is null) return;

        if (list.IsLoaded)
        {
            Attach(FindScrollViewer(list));
            return;
        }

        list.Loaded += (_, _) => Attach(FindScrollViewer(list));
    }

    /// <summary>在可视树里找第一个滚动容器（列表的滚动就靠它）。</summary>
    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer found) return found;
            if (FindScrollViewer(child) is { } deeper) return deeper;
        }

        return null;
    }

    // ============================================================
    //  一次手势的四个阶段
    // ============================================================

    private static void OnPressed(ScrollViewer view, State state, PointerRoutedEventArgs e)
    {
        try
        {
            StopFling(state);   // 手一落就把上一段惯性停掉（否则会"抢方向盘"）

            // ★★ 真触摸：完全不插手，交给 ScrollViewer 的原生平移（自带惯性）。
            //   连"跟不跟"都不用判 —— 系统做得比我们好，我们只要不捣乱。
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)
            {
                state.PointerId = uint.MaxValue;
                state.Dragging = false;
                state.HandedToSystem = true;
                return;
            }

            var point = e.GetCurrentPoint(view);

            // 右键 / 中键不参与拖动滚动（右键留给菜单）
            if (point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed) return;

            // 已经有一根手指在滑了：后面几根不参与（免得互相打架）
            if (state.PointerId != uint.MaxValue) return;

            state.PointerId = e.Pointer.PointerId;
            state.StartX = point.Position.X;
            state.StartY = point.Position.Y;
            state.StartH = view.HorizontalOffset;
            state.StartV = view.VerticalOffset;
            state.PrevX = state.LastX = state.StartX;
            state.PrevY = state.LastY = state.StartY;
            state.PrevTicks = state.LastTicks = Environment.TickCount64;
            state.Dragging = false;
            state.HandedToSystem = false;
            state.Locked = Axis.None;
        }
        catch
        {
            // 手势识别出问题绝不能影响点击：这里忽略，一切照旧
        }
    }

    private static void OnMoved(ScrollViewer view, State state, PointerRoutedEventArgs e)
    {
        try
        {
            if (state.PointerId != e.Pointer.PointerId) return;

            var position = e.GetCurrentPoint(view).Position;
            var dx = position.X - state.StartX;
            var dy = position.Y - state.StartY;

            if (!state.Dragging)
            {
                // 还在"手抖"范围内：这次多半是点击，什么都别做
                if (Math.Abs(dx) < Slop && Math.Abs(dy) < Slop) return;

                // ★ 越过阈值的第一件事：看系统是不是**已经**在滚了。
                //   在真触摸屏上，ScrollViewer 的原生平移通常先手一步 ——
                //   它自己动了就把这次手势整个交还给它（原生平移带惯性，更顺），
                //   我们既不抢指针、也不再改滚动位置，免得"两边一起滚"变成双倍速度。
                if (Math.Abs(view.HorizontalOffset - state.StartH) > 2 ||
                    Math.Abs(view.VerticalOffset - state.StartV) > 2)
                {
                    state.HandedToSystem = true;
                    state.PointerId = uint.MaxValue;
                    return;
                }

                state.Dragging = true;

                // ★★ 轴锁定：按"主要往哪个方向划"定一次，整段手势只滚那一个方向。
                state.Locked = Math.Abs(dx) >= Math.Abs(dy) ? Axis.Horizontal : Axis.Vertical;

                // ★ 把指针从里面那个"被按住的按钮"手里抢过来。
                //   按钮丢了指针就会取消这次按压 → 滑完不会触发 Click，
                //   也就是"滑过去"不会顺手把某位学生的分数改了。
                view.CapturePointer(e.Pointer);
            }

            if (state.HandedToSystem) return;

            // 内容跟着手指走：手指往下拖 → 看到上面（滚动位置变小）。
            // ★ disableAnimation: true —— 拖动要实时跟手，不能有动画追帧。
            var h = state.Locked == Axis.Vertical ? state.StartH : state.StartH - dx;
            var v = state.Locked == Axis.Horizontal ? state.StartV : state.StartV - dy;

            view.ChangeView(h, v, null, true);

            // 采样：给"松手惯性"估速度用
            state.PrevX = state.LastX;
            state.PrevY = state.LastY;
            state.PrevTicks = state.LastTicks;
            state.LastX = position.X;
            state.LastY = position.Y;
            state.LastTicks = Environment.TickCount64;

            // 这一次移动已经由我们处理掉了，别再往上传（里面的单元格别再当点击处理）
            e.Handled = true;
        }
        catch
        {
            OnFinished(view, state, e);
        }
    }

    private static void OnFinished(ScrollViewer view, State state, PointerRoutedEventArgs e)
    {
        var wasDragging = false;

        try
        {
            if (state.PointerId == e.Pointer.PointerId)
            {
                wasDragging = state.Dragging && !state.HandedToSystem;
            }
        }
        catch
        {
            // 取不到指针信息也一样往下走：状态必须复位
        }

        state.PointerId = uint.MaxValue;
        state.Dragging = false;
        state.HandedToSystem = false;

        if (wasDragging) StartFling(view, state);

        state.Locked = Axis.None;
    }

    // ============================================================
    //  松手惯性（只用于"被模拟成鼠标"那条路）
    // ------------------------------------------------------------
    //  真触摸的惯性是系统给的（见 OnPressed 的说明）；这条路系统不给，
    //  所以松手后按速度往前滑一段、逐帧减速 —— 这就是一体机上"丝滑"的来源。
    // ============================================================

    /// <summary>惯性每帧的间隔（毫秒）：16 ≈ 60fps。</summary>
    private const int FlingFrameMs = 16;

    /// <summary>每帧把速度乘上这个数（越小停得越快）。</summary>
    private const double FlingDecay = 0.92;

    /// <summary>速度下限（有效像素/毫秒）：低于它就停 —— 不然会永远滑下去。</summary>
    private const double FlingMinSpeed = 0.02;

    /// <summary>速度上限（有效像素/毫秒）：甩得再猛也不会"飞出去"。</summary>
    private const double FlingMaxSpeed = 4.0;

    /// <summary>两次采样间隔超过这么久，说明"停住了一会儿才松手" → 不算甩。</summary>
    private const double FlingStaleMs = 120;

    private static void StartFling(ScrollViewer view, State state)
    {
        try
        {
            var elapsed = state.LastTicks - state.PrevTicks;
            if (elapsed < 6 || elapsed > FlingStaleMs) return;    // 太慢/停太久 → 不甩

            // 手指速度（有效像素/毫秒）→ 内容速度（方向与拖动时相反）
            var speedX = -(state.LastX - state.PrevX) / elapsed;
            var speedY = -(state.LastY - state.PrevY) / elapsed;

            speedX = Math.Clamp(speedX, -FlingMaxSpeed, FlingMaxSpeed);
            speedY = Math.Clamp(speedY, -FlingMaxSpeed, FlingMaxSpeed);

            // 轴锁定同样适用于惯性：只在一个方向上滑
            if (state.Locked == Axis.Horizontal) speedY = 0;
            if (state.Locked == Axis.Vertical) speedX = 0;

            if (Math.Abs(speedX) < FlingMinSpeed && Math.Abs(speedY) < FlingMinSpeed) return;

            var timer = EnsureFling(view, state);
            if (timer is null) return;

            state.FlingVx = speedX;
            state.FlingVy = speedY;
            timer.Start();
        }
        catch
        {
            // 惯性起不来最多是"松手就停"，不影响拖动本身
        }
    }

    /// <summary>取出（必要时建好）这个容器的惯性计时器。处理器**只挂一次**。</summary>
    private static DispatcherQueueTimer? EnsureFling(ScrollViewer view, State state)
    {
        if (state.Fling is not null) return state.Fling;

        var queue = view.DispatcherQueue;
        if (queue is null) return null;

        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(FlingFrameMs);
        timer.IsRepeating = true;
        timer.Tick += (_, _) => FlingTick(view, state);
        state.Fling = timer;

        return timer;
    }

    private static void FlingTick(ScrollViewer view, State state)
    {
        try
        {
            state.FlingVx *= FlingDecay;
            state.FlingVy *= FlingDecay;

            if (Math.Abs(state.FlingVx) < FlingMinSpeed && Math.Abs(state.FlingVy) < FlingMinSpeed)
            {
                StopFling(state);
                return;
            }

            // ★ disableAnimation: true —— 我们自己就是逐帧动的，再套一层动画会打架
            view.ChangeView(
                view.HorizontalOffset + state.FlingVx * FlingFrameMs,
                view.VerticalOffset + state.FlingVy * FlingFrameMs,
                null, true);
        }
        catch
        {
            StopFling(state);
        }
    }

    private static void StopFling(State state)
    {
        try
        {
            if (state.Fling is { IsRunning: true } timer) timer.Stop();
        }
        catch
        {
            // 停不下来也无妨：下一次按下还会再停一次
        }

        state.FlingVx = 0;
        state.FlingVy = 0;
    }
}
