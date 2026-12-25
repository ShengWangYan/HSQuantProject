using System;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HensieyeQuant.Views;

/// <summary>
/// 惩罚白板幻灯片（正面 = 老师 PPT 白板；背面 = 开箱带箱子外皮标语）。
/// ★ 布局按比例还原（ImageX/Y/W、TextX/Y、TimerX/Y）。
/// </summary>
public sealed partial class PunishCardView : UserControl
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(PunishItem), typeof(PunishCardView),
        new PropertyMetadata(null, OnVisualChanged));

    public static readonly DependencyProperty ShowBackProperty = DependencyProperty.Register(
        nameof(ShowBack), typeof(bool), typeof(PunishCardView),
        new PropertyMetadata(false, OnVisualChanged));

    public PunishItem? Item
    {
        get => (PunishItem?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    /// <summary>true = 显示卡背（开箱滚动时）；false = 显示正面。</summary>
    public bool ShowBack
    {
        get => (bool)GetValue(ShowBackProperty);
        set => SetValue(ShowBackProperty, value);
    }

    private DispatcherTimer? _countdown;
    private bool _timerDone;

    public PunishCardView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Layout();
        Loaded += (_, _) => Layout();
        Unloaded += (_, _) => StopTimer();
    }

    // ============================================================
    //  卡片计时（学生端抽到之后才开始倒数）
    // ============================================================

    /// <summary>开始倒计时（没设计时 / 显示的是卡背时什么都不做）。</summary>
    public void StartTimer()
    {
        StopTimer();
        _timerDone = false;

        if (Item is not { HasTimer: true } item || ShowBack) return;

        var remaining = item.TimerSeconds;
        TimerText.Text = PunishItem.FormatSeconds(remaining);
        TimerBadge.Visibility = Visibility.Visible;

        _countdown = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdown.Tick += (_, _) =>
        {
            remaining--;

            if (remaining <= 0)
            {
                StopTimer();
                TimerText.Text = Loc.T("punish.timeUp");
                TimerBadge.Visibility = Visibility.Visible;
                _timerDone = true;
                return;
            }

            TimerText.Text = PunishItem.FormatSeconds(remaining);
        };
        _countdown.Start();
    }

    /// <summary>停止倒计时并收起徽标（取消抽取 / 换卡 / 离开页面时调用）。</summary>
    public void StopTimer()
    {
        if (_countdown is not null)
        {
            _countdown.Stop();
            _countdown = null;
        }

        TimerBadge.Visibility = Visibility.Collapsed;
    }

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PunishCardView view) view.Layout();
    }

    private void Layout()
    {
        var item = Item;
        if (item is null) return;

        Back.Visibility = ShowBack ? Visibility.Visible : Visibility.Collapsed;
        Front.Visibility = ShowBack ? Visibility.Collapsed : Visibility.Visible;

        var width = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? 0 : Width);
        var height = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 0 : Height);

        // 开箱带卡背：统一问号（不再露标语，避免抽前泄题）
        BackText.Text = "？";
        BackText.FontSize = Math.Clamp((width > 0 ? width : 160) * 0.28, 28, 56);

        if (ShowBack || width <= 0 || height <= 0) return;

        // ---- 正面：图片 ----
        var picture = PunishStore.PictureFor(item);
        if (picture is null)
        {
            Pic.Visibility = Visibility.Collapsed;
        }
        else
        {
            Pic.Visibility = Visibility.Visible;
            Pic.Source = picture;
            Pic.Width = Math.Max(24, item.ImageW * width);
            Pic.MaxHeight = height * 0.92;
            Canvas.SetLeft(Pic, item.ImageX * width);
            Canvas.SetTop(Pic, item.ImageY * height);
        }

        // ---- 正面：文字 ----
        // ★ 说明为空就退回标题：老师只写了标题（或只有图 + 标题）时，
        //   卡片正面不至于一片空白（以前这种情况下学生确实一个字都看不到）。
        var text = !string.IsNullOrWhiteSpace(item.Text) ? item.Text : (item.Title ?? "");
        BoardText.Text = text;
        BoardText.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        // 大白板（结果 PPT）字号跟着变大；开箱小盒上仍保持可读
        BoardText.FontSize = Math.Clamp(width * 0.036, 11, 42);
        BoardText.Width = Math.Max(40, width - item.TextX * width - 10);
        Canvas.SetLeft(BoardText, item.TextX * width);
        Canvas.SetTop(BoardText, item.TextY * height);

        // ---- 正面：倒计时徽标（位置 = 老师在白板里拖的 timerX/timerY）----
        if (item.HasTimer)
        {
            // 计时进行中 / 已经结束时不要被重排覆盖掉当前数字
            if (_countdown is null && !_timerDone)
            {
                TimerText.Text = PunishItem.FormatSeconds(item.TimerSeconds);
                TimerBadge.Visibility = Visibility.Visible;
            }

            TimerText.FontSize = Math.Clamp(width * 0.042, 10, 16);

            var badgeWidth = TimerBadge.ActualWidth > 0 ? TimerBadge.ActualWidth : 64;
            var badgeHeight = TimerBadge.ActualHeight > 0 ? TimerBadge.ActualHeight : 22;
            Canvas.SetLeft(TimerBadge,
                Math.Clamp(item.TimerX * width, 0, Math.Max(0, width - badgeWidth)));
            Canvas.SetTop(TimerBadge,
                Math.Clamp(item.TimerY * height, 0, Math.Max(0, height - badgeHeight)));
        }
        else
        {
            TimerBadge.Visibility = Visibility.Collapsed;
        }
    }
}
