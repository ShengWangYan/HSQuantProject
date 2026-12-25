using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HensieyeQuant.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace HensieyeQuant;

/// <summary>
/// 每日总结的右侧滑出面板（最小化到托盘时播报用）。
///
/// ★ 一个独立的小窗口，贴在屏幕右缘：老师端一有改动，到点就在学生电脑
///   右侧滑出这块"今日总结"，两列名单（左正分、右负分）。
/// ★ 和软件内弹窗是同一份数据（都来自 /api/v2/daily/summary），
///   点"查看详情"进完整的「每日整理」页。
/// </summary>
public sealed class DailyToastWindow : Window
{
    private static readonly SolidColorBrush SuccessBrush = new(Color.FromArgb(0xFF, 0x10, 0x7C, 0x41));
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C));

    private readonly DailySummary _summary;
    private StackPanel _positive = null!;
    private StackPanel _negative = null!;

    public DailyToastWindow(DailySummary summary)
    {
        _summary = summary;

        Title = "今日总结";
        try
        {
            AppWindow.Resize(new SizeInt32(420, 520));
            // 贴到屏幕右缘
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
            if (area is not null)
            {
                var wa = area.WorkArea;
                var w = 420;
                var h = 520;
                AppWindow.Move(new PointInt32(wa.X + wa.Width - w, wa.Y + (wa.Height - h) / 2));
            }
        }
        catch
        {
        }

        BuildContent();

        // ★ 本窗口是**独立窗口**，不在主窗口的可视树里 ——
        //   主窗口设的主题管不到它，不显式设一次它只会跟随系统主题：
        //   用户选浅色、系统是深色时，这扇窗还是深色，与"全软件浅色"对不上。
        Services.Appearance.ApplyThemeTo(Content as FrameworkElement, AppState.Current.Settings.Theme);
    }

    private void BuildContent()
    {
        var root = new Grid { Padding = new Thickness(18) };

        var panel = new StackPanel { Spacing = 12 };

        // 标题
        panel.Children.Add(new TextBlock
        {
            Text = "今日总结",
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = Accent(),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "日期 " + (_summary.Date.Length > 0 ? _summary.Date : "—"),
            FontSize = 12,
            Opacity = 0.75,
        });

        // 两列
        var cols = new Grid { ColumnSpacing = 14 };
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var positiveColumn = BuildColumn("总分为正", _summary.Positive, SuccessBrush, out _positive);
        cols.Children.Add(positiveColumn);
        Grid.SetColumn(positiveColumn, 0);

        var negativeColumn = BuildColumn("总分为负", _summary.Negative, ErrorBrush, out _negative);
        cols.Children.Add(negativeColumn);
        Grid.SetColumn(negativeColumn, 1);
        panel.Children.Add(cols);

        // 详情按钮
        var detail = new Button { Content = "查看详情" };
        detail.Click += (_, _) =>
        {
            try { App.Main?.ShowDaily(); App.Main?.ShowMainWindow(); } catch { }
            try { Close(); } catch { }
        };
        panel.Children.Add(detail);

        root.Children.Add(panel);

        var scroll = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Content = scroll;
    }

    private FrameworkElement BuildColumn(string title, IReadOnlyList<DailyStudent> list,
        SolidColorBrush tint, out StackPanel host)
    {
        var border = new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 0x80, 0x80, 0x80)),
        };

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = tint });

        host = new StackPanel { Spacing = 6 };
        if (list.Count == 0)
        {
            host.Children.Add(new TextBlock { Text = "（无）", FontSize = 12, Opacity = 0.6 });
        }
        else
        {
            foreach (var s in list)
            {
                host.Children.Add(new TextBlock
                {
                    Text = (s.No.Length > 0 ? s.No + " " : "") + s.Name + "　" + s.TotalText + "（" + s.DayDeltaText + "）",
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
        }

        stack.Children.Add(host);
        border.Child = stack;
        return border;
    }

    private static SolidColorBrush Accent()
    {
        try
        {
            if (Application.Current.Resources["AccentFillColorDefaultBrush"] is SolidColorBrush b) return b;
        }
        catch
        {
        }
        return new SolidColorBrush(Color.FromArgb(0xFF, 0x0F, 0x6C, 0xBD));
    }
}
