using System;
using HensieyeQuant.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HensieyeQuant.Views;

/// <summary>
/// 今日总结面板（悬浮窗与软件内弹窗共用同一份界面）。
///
/// ★ 为什么做成 UserControl 而不是在代码里拼控件：
///   WinUI 的"质感"来自系统主题资源（CardBackgroundFillColorDefaultBrush、
///   SystemFillColorSuccessBrush、TitleTextBlockStyle 等），而这些 {ThemeResource}
///   只有在 XAML 里才能按当前主题正确解析 —— 代码里 Application.Current.Resources[key]
///   取不到主题字典里的键（取到 null 就只能自己写死颜色，那正是"看起来像随手画的"的原因）。
///
/// ★ 按钮行：悬浮窗自己用（触发 DetailRequested / CloseRequested）；
///   放进 ContentDialog 时由弹窗提供按钮，这里用 ShowActions=false 藏起来。
/// </summary>
public sealed partial class DailyToastPanel : UserControl
{
    public event EventHandler? DetailRequested;
    public event EventHandler? CloseRequested;

    public DailyToastPanel()
    {
        InitializeComponent();
    }

    /// <summary>放进 ContentDialog 时调用：藏掉自带按钮行。</summary>
    public bool ShowActions
    {
        get => ActionRow.Visibility == Visibility.Visible;
        set => ActionRow.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public void Load(DailySummary summary)
    {
        // 与"每日整理"整页一致：日期　　2026年10月2日
        SubtitleText.Text = summary.DateText.Length > 0 ? "日期　　" + summary.DateText : "";

        PositiveList.ItemsSource = summary.Positive;
        NegativeList.ItemsSource = summary.Negative;

        EmptyPositive.Visibility = summary.Positive.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyNegative.Visibility = summary.Negative.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Detail_Click(object sender, RoutedEventArgs e) => DetailRequested?.Invoke(this, EventArgs.Empty);

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
