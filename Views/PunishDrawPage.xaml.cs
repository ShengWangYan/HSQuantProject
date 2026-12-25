using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI;

namespace HensieyeQuant.Views;

/// <summary>
/// 惩罚抽取页（学生端）。
///
/// ★ 开箱：一条横条「箱子」带滚动（CS2 式），停下后弹出老师做的 16:9 PPT 白板。
/// ★ 转盘：停下来后同样弹出同一块白板（不再用竖卡片）。
/// </summary>
public sealed partial class PunishDrawPage : Page
{
    // ---- 开箱带：16:9 小盒（不是竖卡）----
    private const double CrateW = 168;
    private const double CrateH = 94;
    private const double CrateGap = 12;
    private const double StartPad = 24;
    private const int ReelCount = 60;
    private const int TargetIndex = 52;

    private static double Step => CrateW + CrateGap;

    // ---- 转盘 ----
    private const double WheelSize = 420;
    private const double WheelCenter = 210;
    private const double WheelRadius = 196;
    private const int MaxWheelSlices = 10;

    private static readonly Color[] WheelColors =
    {
        Color.FromArgb(255, 0x5B, 0x8F, 0xF9),
        Color.FromArgb(255, 0x61, 0xDD, 0xAA),
        Color.FromArgb(255, 0x65, 0x78, 0x9B),
        Color.FromArgb(255, 0xF6, 0xBD, 0x16),
        Color.FromArgb(255, 0x72, 0x62, 0xFD),
        Color.FromArgb(255, 0x78, 0xD3, 0xF8),
        Color.FromArgb(255, 0x96, 0x61, 0xBC),
        Color.FromArgb(255, 0xF6, 0x90, 0x3D),
        Color.FromArgb(255, 0x30, 0xBF, 0xA4),
        Color.FromArgb(255, 0xE8, 0x68, 0x6A),
        Color.FromArgb(255, 0x8F, 0xB0, 0x4A),
        Color.FromArgb(255, 0xD1, 0x7A, 0xC9),
        Color.FromArgb(255, 0x4F, 0xA3, 0xE3),
        Color.FromArgb(255, 0xC0, 0x8A, 0x5E),
        Color.FromArgb(255, 0x6C, 0x7C, 0xE0),
        Color.FromArgb(255, 0x3F, 0xA8, 0x7A),
    };

    private readonly List<PunishItem> _wheelItems = new();
    /// <summary>当前显示哪种抽取界面：draw（默认）/ wheel / gg。</summary>
    private string _mode = "draw";
    private bool _spinning;
    private int _pendingIndex = -1;
    private Storyboard? _spinStory;
    private Storyboard? _reelStory;

    public string L(string key) => Loc.T(key);

    public PunishDrawPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;

        // ★ 页面被换走时把两种动画都停掉：不然旧 Storyboard 还挂在控件上，
        //   回来再抽时角度会"接着上次的动画"跳一下（之前那个抖动的来源之一）。
        Unloaded += (_, _) =>
        {
            try { _reelStory?.Stop(); } catch { }
            _reelStory = null;
            StopCountdown();
            ResetSpin();
            try { App.Main?.StopGgVideo(); } catch { }
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await ReloadAsync();

        // ★ 2026-12-04：不再有"先选模式"那一屏 —— 进来直接停在默认那一项（抽卡）
        EnterMode(_mode);
    }

    private async Task ReloadAsync()
    {
        try
        {
            await PunishStore.Current.RefreshAsync();
        }
        catch
        {
            // 断网就用本机缓存
        }

        BuildReel();
        BuildWheel();
        SetBusy(false);
        UpdateEmptyState();
    }

    // ============================================================
    //  底部三个固定按钮 → 切换上方抽取界面
    // ------------------------------------------------------------
    //  ★★ 2026-12-04 按用户要求：三个按钮固定在工具栏上方、排列整齐，
    //     点哪个上方就显示哪个；按钮本身位置不动（纯 Visibility 切换，不导航）。
    // ============================================================

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode }) EnterMode(mode);
    }

    /// <summary>切到某一个抽取界面：只换上方内容并给当前按钮加高亮。</summary>
    private void EnterMode(string mode)
    {
        if (mode is not ("draw" or "wheel" or "gg")) return;

        // GG 播放中不许切走（视频停不下来）
        if (_spinning && _mode == "gg") return;

        // 同一项重复点：什么都不做（免得重播动画、把进行中的那一次重置掉）
        var already = _mode == mode && mode switch
        {
            "draw" => DrawPanel.Visibility == Visibility.Visible,
            "wheel" => WheelPanel.Visibility == Visibility.Visible,
            "gg" => GgPanel.Visibility == Visibility.Visible,
            _ => false,
        };
        if (already) return;

        _mode = mode;

        DrawPanel.Visibility = mode == "draw" ? Visibility.Visible : Visibility.Collapsed;
        WheelPanel.Visibility = mode == "wheel" ? Visibility.Visible : Visibility.Collapsed;
        GgPanel.Visibility = mode == "gg" ? Visibility.Visible : Visibility.Collapsed;

        UpdateTabHighlight();

        try { _reelStory?.Stop(); } catch { }
        _reelStory = null;
        try { _spinStory?.Stop(); } catch { }
        _spinStory = null;

        SetBusy(false);
        StopCountdown();
        ResultOverlay.Visibility = Visibility.Collapsed;

        if (mode == "draw")
        {
            BuildReel();
            ReelShift.X = 0;
        }
        else if (mode == "wheel")
        {
            BuildWheel();
        }

        UpdateEmptyState();

        // ★ 内容建好之后再播入场过渡，动画一开始就是完整画面
        switch (mode)
        {
            case "draw":
                PlayPanelEnter(DrawPanel, DrawPanelMotion);
                break;

            case "wheel":
                PlayPanelEnter(WheelPanel, WheelPanelMotion);
                break;

            case "gg":
                PlayPanelEnter(GgPanel, GgPanelMotion);
                break;
        }
    }

    /// <summary>底部三个按钮：当前那一项用强调色样式，其余恢复默认样式。</summary>
    private void UpdateTabHighlight()
    {
        try
        {
            Style? accent = null;
            if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var value)
                && value is Style style)
            {
                accent = style;
            }

            foreach (var button in new[] { PickDrawButton, PickWheelButton, PickGgButton })
            {
                var on = button.Tag is string tag && tag == _mode;

                if (on && accent is not null) button.Style = accent;
                else button.ClearValue(FrameworkElement.StyleProperty);
            }
        }
        catch
        {
            // 高亮画不出来不影响切换本身
        }
    }

    /// <summary>
    /// 抽奖界面的入场过渡：淡入（200ms）+ 轻微放大 0.96→1（260ms）+ 自下而上 10px（260ms）。
    /// ★ 一律原生 Storyboard + CubicEase，与学生端底栏那套动画同一手感；
    ///   动画失败只是"没动画"，绝不影响抽奖本身。
    /// </summary>
    private static void PlayPanelEnter(UIElement panel, CompositeTransform motion)
    {
        try
        {
            var sb = new Storyboard();
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            void Add(DependencyObject target, string property, double from, double to, int ms)
            {
                var animation = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                    EasingFunction = ease,
                };
                Storyboard.SetTarget(animation, target);
                Storyboard.SetTargetProperty(animation, property);
                sb.Children.Add(animation);
            }

            Add(panel, "Opacity", 0, 1, 200);
            Add(motion, "ScaleX", 0.96, 1, 260);
            Add(motion, "ScaleY", 0.96, 1, 260);
            Add(motion, "TranslateY", 10, 0, 260);

            sb.Begin();
        }
        catch
        {
            // 播不出动画照常抽
        }
    }

    // ============================================================
    //  抽签：CS2 开箱
    // ============================================================

    private void ReelHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ReelClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
    }

    /// <summary>静态摆一条卡背带（没在抽的时候也像个箱子的"内容区"）。</summary>
    private void BuildReel()
    {
        ReelCanvas.Children.Clear();
        var items = PunishStore.Current.Items;
        if (items.Count == 0) return;

        for (var i = 0; i < ReelCount; i++)
        {
            AddReelCard(items[Random.Shared.Next(items.Count)], i);
        }
    }

    private void AddReelCard(PunishItem item, int index)
    {
        // 开箱带：原生描边卡片 + 问号；背景透明（不铺自定义底色）
        _ = item;
        var mark = new TextBlock
        {
            Text = "？",
            FontSize = 40,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
        };

        var crate = new Border
        {
            Width = CrateW,
            Height = CrateH,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            Child = mark,
        };

        Canvas.SetLeft(crate, StartPad + index * Step);
        Canvas.SetTop(crate, Math.Max(0, (150 - CrateH) / 2));
        ReelCanvas.Children.Add(crate);
    }

    private void Draw_Click(object sender, RoutedEventArgs e)
    {
        // 同一颗按钮：进行中点一下 = 停止
        if (_spinning)
        {
            StopDraw();
            return;
        }

        var items = PunishStore.Current.Items;
        if (items.Count == 0)
        {
            UpdateEmptyState();
            return;
        }

        SetBusy(true);
        StopCountdown();
        ResultOverlay.Visibility = Visibility.Collapsed;
        StatusText.Text = Loc.T("punish.drawing");

        // 均匀随机：每张卡被抽中的概率一样，没有权重
        var picked = items[Random.Shared.Next(items.Count)];

        ReelCanvas.Children.Clear();
        for (var i = 0; i < ReelCount; i++)
        {
            var item = i == TargetIndex ? picked : items[Random.Shared.Next(items.Count)];
            AddReelCard(item, i);
        }

        ReelShift.X = 0;

        var viewport = ReelHost.ActualWidth > 0 ? ReelHost.ActualWidth : 800;
        var targetCenter = StartPad + TargetIndex * Step + CrateW / 2;
        var offset = Math.Max(0, targetCenter - viewport / 2);

        // ★★ 2026-12-04 按用户要求：抽卡带改成"摩擦 + 回弹"的物理手感 ——
        //   ① 先高速冲过中线一点点（指数缓出 = 越到后面越慢，就是摩擦减速）；
        //   ② 再像弹簧一样弹回精确位置（ElasticEase 一次振荡，停下的那一下是"顿"住的）。
        var frames = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };

        frames.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(4.0)),
            Value = -offset * 1.015,
            EasingFunction = new ExponentialEase { Exponent = 5, EasingMode = EasingMode.EaseOut },
        });

        frames.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(4.75)),
            Value = -offset,
            EasingFunction = new ElasticEase { Oscillations = 1, Springiness = 8, EasingMode = EasingMode.EaseOut },
        });

        Storyboard.SetTarget(frames, ReelShift);
        Storyboard.SetTargetProperty(frames, "X");

        var story = new Storyboard();
        story.Children.Add(frames);
        story.Completed += (_, _) =>
        {
            _reelStory = null;

            // 中途切到转盘了：不在那个模式下弹结果，只把状态放开
            if (_mode != "draw")
            {
                SetBusy(false);
                return;
            }

            Reveal(picked);
        };

        _reelStory = story;
        story.Begin();
    }

    /// <summary>开箱 / 转盘共用：亮出老师做的 PPT 白板。</summary>
    private void Reveal(PunishItem picked)
    {
        SetBusy(false);

        ResultCaption.Text = Loc.T("punish.result");
        ResultBoard.StopTimer();
        ResultBoard.Item = picked;
        ResultBoard.ShowBack = false;
        ResultOverlay.Visibility = Visibility.Visible;
        AnimateIn(ResultOverlay);

        StatusText.Text = Loc.T("punish.result");
        ResultBoard.StartTimer();
    }

    private void Again_Click(object sender, RoutedEventArgs e)
    {
        if (_spinning) return;

        StopCountdown();
        ResultOverlay.Visibility = Visibility.Collapsed;

        if (_mode == "wheel") Spin_Click(sender, e);
        else if (_mode == "gg") Gg_Click(sender, e);
        else Draw_Click(sender, e);
    }

    // ============================================================
    //  GG：全屏 star.mp4 → 播完亮出惩罚白板（共用惩罚库）
    // ============================================================

    private void Gg_Click(object sender, RoutedEventArgs e)
    {
        // 播放中不可停止：再点开始也不取消
        if (_spinning) return;

        var items = PunishStore.Current.Items;
        if (items.Count == 0)
        {
            UpdateEmptyState();
            return;
        }

        var picked = items[Random.Shared.Next(items.Count)];

        SetBusy(true);
        StopCountdown();
        ResultOverlay.Visibility = Visibility.Collapsed;
        StatusText.Text = Loc.T("punish.drawing");

        App.Main?.PlayGgVideo(onEnded: () =>
        {
            if (_mode != "gg")
            {
                SetBusy(false);
                return;
            }

            Reveal(picked);
        });
    }

    // ============================================================
    //  转盘
    // ============================================================

    private void BuildWheel()
    {
        // ★ 重画之前先停掉上一次的动画并复位：
        //   否则 RotationTransform 还被旧 Storyboard 占着，_spinning 也会一直卡在 true。
        ResetSpin();

        // ★ 旋转原点只认 RotateTransform 的 CenterX/CenterY：
        //   把 RenderTransformOrigin 显式归零，避免它和 Center 叠加把盘甩出去。
        WheelCanvas.RenderTransformOrigin = new Point(0, 0);

        WheelCanvas.Children.Clear();
        _wheelItems.Clear();
        WheelRotate.Angle = 0;

        var all = PunishStore.Current.Items;
        if (all.Count <= MaxWheelSlices)
        {
            foreach (var item in all) _wheelItems.Add(item);
        }
        else
        {
            var pool = new List<PunishItem>(all);
            for (var i = pool.Count - 1; i > 0; i--)
            {
                var j = Random.Shared.Next(i + 1);
                (pool[i], pool[j]) = (pool[j], pool[i]);
            }
            for (var i = 0; i < MaxWheelSlices; i++) _wheelItems.Add(pool[i]);
        }

        // 底盘：外圈 + 内圈（无论有没有内容都画，空盘也像个转盘）
        var rim = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = WheelSize - 4,
            Height = WheelSize - 4,
            Stroke = TryBrush("AccentFillColorDefaultBrush") ?? new SolidColorBrush(Microsoft.UI.Colors.SteelBlue),
            StrokeThickness = 3,
            Fill = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)),
        };
        Canvas.SetLeft(rim, 2);
        Canvas.SetTop(rim, 2);
        WheelCanvas.Children.Add(rim);

        var n = _wheelItems.Count;
        if (n == 0) return;

        var sweep = 360.0 / n;
        for (var i = 0; i < n; i++)
        {
            var start = -90 + i * sweep;

            var sector = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = n == 1
                    ? new EllipseGeometry
                    {
                        Center = new Point(WheelCenter, WheelCenter),
                        RadiusX = WheelRadius,
                        RadiusY = WheelRadius,
                    }
                    : SectorGeometry(WheelCenter, WheelCenter, WheelRadius, start, sweep),
                // ★ 颜色跟着"这条惩罚在库里的位置"走：
                //   老师每加一条就多一种颜色，同一条在盘上的颜色永远不变
                //   （以前按扇区序号 i 取色，重画一次颜色就全变了）。
                Fill = new SolidColorBrush(WheelColors[ColorIndexOf(_wheelItems[i]) % WheelColors.Length]),
                Stroke = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
                StrokeThickness = 1.5,
            };
            WheelCanvas.Children.Add(sector);

            if (sweep < 20) continue;

            // ★ 文字沿**半径**方向（与这块扇区同一个方向）：Angle = mid。
            //   以前写的是 mid + 90，那是切向 —— 12 点那块是横的，看着和扇区不是一回事。
            var mid = start + sweep / 2;
            var rad = mid * Math.PI / 180;
            var dist = WheelRadius * 0.64;
            var label = new TextBlock
            {
                Text = Shorten(_wheelItems[i].DisplayTitle, sweep >= 45 ? 7 : 5),
                FontSize = sweep >= 45 ? 13 : 11,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                TextAlignment = TextAlignment.Center,
                Width = 78,
                TextWrapping = TextWrapping.Wrap,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform { Angle = mid },
            };
            Canvas.SetLeft(label, WheelCenter + Math.Cos(rad) * dist - 39);
            Canvas.SetTop(label, WheelCenter + Math.Sin(rad) * dist - 12);
            WheelCanvas.Children.Add(label);
        }

        // 中心再压一圈细边，按钮坐上去更"实"
        var hub = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 104,
            Height = 104,
            Stroke = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
            StrokeThickness = 2,
            Fill = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)),
        };
        Canvas.SetLeft(hub, WheelCenter - 52);
        Canvas.SetTop(hub, WheelCenter - 52);
        WheelCanvas.Children.Add(hub);
    }

    private void Spin_Click(object sender, RoutedEventArgs e)
    {
        // 同一颗中心按钮：进行中点一下 = 停止
        if (_spinning)
        {
            StopDraw();
            return;
        }

        if (_wheelItems.Count == 0) return;

        // 上一次的动画若还挂着（例如刚切过模式），先停掉再起新的：
        // 两个 Storyboard 同时改同一个 Angle，转盘就会"抖"或突然反向。
        try { _spinStory?.Stop(); } catch { }
        _spinStory = null;

        SetBusy(true);
        StopCountdown();
        WheelEmpty.Visibility = Visibility.Collapsed;
        ResultOverlay.Visibility = Visibility.Collapsed;
        StatusText.Text = Loc.T("punish.drawing");

        var n = _wheelItems.Count;
        var sweep = 360.0 / n;
        _pendingIndex = Random.Shared.Next(n);

        // ★ 先把当前角度归一化到 [0,360)：
        //   每转一次累加 6 圈，不归一的话值会越滚越大（几千度），
        //   delta 的计算精度也会越来越差，指针停位就会偏。
        var current = WheelRotate.Angle % 360;
        if (current < 0) current += 360;
        WheelRotate.Angle = current;

        // 让第 index 块扇区的中线转到 12 点：
        //   中线在 -90 + i*sweep + sweep/2，旋转 R 后落在 12 点 → R ≡ -(i*sweep + sweep/2)
        var target = (360 - (_pendingIndex * sweep + sweep / 2)) % 360;
        var delta = (target - current + 360) % 360;

        var to = current + 360.0 * 6 + delta;

        var anim = new DoubleAnimation
        {
            From = current,
            To = to,
            Duration = TimeSpan.FromSeconds(3.2),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(anim, WheelRotate);
        Storyboard.SetTargetProperty(anim, "Angle");

        var story = new Storyboard();
        story.Children.Add(anim);
        story.Completed += (_, _) =>
        {
            _spinStory = null;
            FinishSpin();
        };

        _spinStory = story;
        story.Begin();
    }

    /// <summary>停掉转盘动画并把状态复位（切模式 / 重画 / 离开页面时调用）。</summary>
    private void ResetSpin()
    {
        try { _spinStory?.Stop(); } catch { }
        _spinStory = null;

        if (!_spinning) return;
        SetBusy(false);
    }

    /// <summary>这条惩罚在库里的位置（用来固定它的盘上颜色）。</summary>
    private static int ColorIndexOf(PunishItem item)
    {
        var all = PunishStore.Current.Items;
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].Id == item.Id) return i;
        }
        return 0;
    }

    private void FinishSpin()
    {
        if (_pendingIndex < 0 || _pendingIndex >= _wheelItems.Count)
        {
            SetBusy(false);
            return;
        }

        // 与开箱同一块 PPT 白板
        Reveal(_wheelItems[_pendingIndex]);
    }

    // ============================================================
    //  共用
    // ============================================================

    /// <summary>
    /// 抽取进行中 / 结束：主按钮文案在「开箱/抽」与「停止」之间切换，始终可点。
    /// </summary>
    private void SetBusy(bool busy)
    {
        _spinning = busy;

        var hasItems = PunishStore.Current.Count > 0;
        DrawButton.IsEnabled = busy || hasItems;
        SpinButton.IsEnabled = busy || hasItems;
        // GG 播放中禁用「开始」，避免误以为可以停
        GgButton.IsEnabled = !busy && hasItems;

        DrawButton.Content = busy ? Loc.T("punish.stop") : Loc.T("punish.open");
        SpinButton.Content = busy ? Loc.T("punish.stop") : Loc.T("punish.spin");
        GgButton.Content = Loc.T("punish.startGg");

        // GG 播放中不能切走（视频停不下来）：三个切换按钮一起禁用
        var lockTabs = busy && _mode == "gg";
        PickDrawButton.IsEnabled = !lockTabs;
        PickWheelButton.IsEnabled = !lockTabs;
        PickGgButton.IsEnabled = !lockTabs;
    }

    /// <summary>停止抽取：停在半路，不产生结果（开箱 / 转盘）。GG 播放中不可停。</summary>
    private void StopDraw()
    {
        if (!_spinning) return;
        if (_mode == "gg") return;

        try { _reelStory?.Stop(); } catch { }
        _reelStory = null;
        try { _spinStory?.Stop(); } catch { }
        _spinStory = null;

        // 开箱条回到起点；转盘由 Storyboard.Stop 还原到本次开始前的角度
        ReelShift.X = 0;
        ResultOverlay.Visibility = Visibility.Collapsed;
        StopCountdown();

        SetBusy(false);
        StatusText.Text = Loc.T("punish.cancelled");
        UpdateEmptyState();
    }

    /// <summary>
    /// 抽到之后不想要这个结果：清掉结果、停表，就当没抽过。
    /// ★ 这是**结果展示阶段**的取消（动画进行中的停止见 StopDraw）。
    /// </summary>
    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        StopCountdown();

        ResultOverlay.Visibility = Visibility.Collapsed;
        WheelEmpty.Visibility = PunishStore.Current.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        SetBusy(false);
        StatusText.Text = Loc.T("punish.cancelled");
    }

    /// <summary>停掉结果白板上的倒计时。</summary>
    private void StopCountdown()
    {
        ResultBoard.StopTimer();
    }

    private void UpdateEmptyState()
    {
        var count = PunishStore.Current.Count;
        var empty = count == 0;

        // 开箱/转盘：进行中主按钮仍可点（文案是「停止」）；GG 播放中不可停
        DrawButton.IsEnabled = _spinning || !empty;
        SpinButton.IsEnabled = _spinning || !empty;
        GgButton.IsEnabled = !_spinning && !empty;

        if (empty)
        {
            ReelCanvas.Children.Clear();
            ResultOverlay.Visibility = Visibility.Collapsed;
            StatusText.Text = Loc.T("punish.empty");
        }
        else
        {
            StatusText.Text = Loc.T("punish.count", count);
        }
    }

    private static Brush? TryBrush(string key)
    {
        try
        {
            return Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
                ? brush
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>结果弹出来那一下（缩放 + 淡入）。</summary>
    private static void AnimateIn(FrameworkElement target)
    {
        try
        {
            var transform = new CompositeTransform();
            target.RenderTransform = transform;
            target.RenderTransformOrigin = new Point(0.5, 0.5);

            var story = new Storyboard();

            var scaleX = new DoubleAnimation
            {
                From = 0.86, To = 1, Duration = TimeSpan.FromMilliseconds(260),
                EnableDependentAnimation = true,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(scaleX, transform);
            Storyboard.SetTargetProperty(scaleX, "ScaleX");

            var scaleY = new DoubleAnimation
            {
                From = 0.86, To = 1, Duration = TimeSpan.FromMilliseconds(260),
                EnableDependentAnimation = true,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(scaleY, transform);
            Storyboard.SetTargetProperty(scaleY, "ScaleY");

            story.Children.Add(scaleX);
            story.Children.Add(scaleY);
            story.Begin();
        }
        catch
        {
            // 动画失败不影响结果
        }
    }

    private static Geometry SectorGeometry(double cx, double cy, double r, double start, double sweep)
    {
        var geometry = new PathGeometry();
        var figure = new PathFigure { StartPoint = new Point(cx, cy), IsClosed = true };

        figure.Segments.Add(new LineSegment { Point = PointOn(cx, cy, r, start) });
        figure.Segments.Add(new ArcSegment
        {
            Point = PointOn(cx, cy, r, start + sweep),
            Size = new Size(r, r),
            IsLargeArc = sweep > 180,
            SweepDirection = SweepDirection.Clockwise,
        });

        geometry.Figures.Add(figure);
        return geometry;
    }

    private static Point PointOn(double cx, double cy, double r, double degrees)
    {
        var rad = degrees * Math.PI / 180;
        return new Point(cx + Math.Cos(rad) * r, cy + Math.Sin(rad) * r);
    }

    private static string Shorten(string text, int max)
    {
        text = (text ?? "").Trim();
        return text.Length > max ? text[..max] + "…" : text;
    }
}
