using System;
using System.Collections.Generic;
using HensieyeQuant.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace HensieyeQuant.Views;

/// <summary>
/// 服务器公告卡片 —— 一个**通用容器**，装什么由服务器下发的 JSON 决定。
///
/// ★ 为什么要有它：
///   软件分发出去之后，想告诉用户点事（维护通知、使用提醒、活动说明）不该
///   再打一个安装包。服务端改一个 notice.json，客户端十来秒内就能显示出来。
/// ★ 为什么是"原生界面 + JSON"而不是"直接渲染服务器给的 HTML"：
///   原生的部分（排版、滚动、按钮、深浅色、高分屏）由软件保证，
///   服务器只能**配内容**，不能决定软件做什么 —— 没有脚本执行面。
///   哪天真需要复杂排版，再加"受限 HTML 片段"也不迟（外壳仍然是这个外壳）。
/// ★ 一次可以把多条公告装进同一个卡片（中间画分隔线），
///   免得攒了几条就"啪啦啪啦"连弹好几次。
/// ★ 卡片本身的显隐由 MainWindow 的 NoticeLayer 管；这里只负责"画什么"，
///   以及"用户关掉了"这件事通过 Closed 事件告诉外面。
/// </summary>
public sealed partial class NoticePanel : UserControl
{
    /// <summary>用户关掉了公告（点关闭、点按钮、或按 Esc）。外面据此把整层藏起来。</summary>
    public event EventHandler? Closed;

    /// <summary>XAML 里 {x:Bind L('key')} 的入口：取当前语言的文案。</summary>
    public string L(string key) => Loc.T(key);

    public NoticePanel()
    {
        InitializeComponent();
    }

    /// <summary>把这一批公告画出来（每次都从空白重画）。</summary>
    public void Present(List<Notice> notices)
    {
        if (notices is null || notices.Count == 0) return;

        BodyHost.Children.Clear();
        ActionHost.Children.Clear();

        var first = notices[0];

        TitleText.Text = first.Title.Length > 0 ? first.Title : Loc.T("notice.windowTitle");
        ApplyLevel(HighestLevel(notices));

        for (var i = 0; i < notices.Count; i++)
        {
            // 第一条的标题已经在标题行了；后面几条各显示一次自己的小标题
            if (i > 0)
            {
                AddSeparator();
                AddNoticeTitle(notices[i]);
            }

            foreach (var block in notices[i].Blocks) AddBlock(block);
        }

        // 服务器没给按钮时，给一个"知道了"，否则用户不知道怎么关
        if (ActionHost.Children.Count == 0)
        {
            AddAction(new NoticeAction { Label = Loc.T("notice.dismiss"), Action = "dismiss" });
        }
    }

    // ============================================================
    //  渲染：把 blocks 变成界面
    // ============================================================

    private void AddBlock(NoticeBlock block)
    {
        switch (block.Type)
        {
            case "text":
                BodyHost.Children.Add(PlainText(block.Value, 13));
                break;

            case "list":
                // 正常是数组（Items）；万一写成一个字符串，也当一条读
                var items = block.Items.Count > 0
                    ? block.Items
                    : new List<string> { block.Value };

                foreach (var item in items)
                {
                    if (item.Length == 0) continue;
                    BodyHost.Children.Add(Bullet(item));
                }
                break;

            case "image":
                if (block.Value.Length > 0) BodyHost.Children.Add(NoticeImage(block.Value));
                break;

            case "divider":
                AddSeparator();
                break;

            case "buttons":
                foreach (var action in block.Actions)
                {
                    // ★ 2026-12-05 按用户要求：公告里不再显示"查看详情"这类会跳浏览器的按钮。
                    //   服务器（notice.json）就算配了 openUrl，这里也直接忽略 ——
                    //   只保留"知道了 / 关闭"这一种，用户不会被带离软件。
                    if (action.Action == "openUrl") continue;

                    AddAction(action);
                }
                break;
        }
    }

    private void AddNoticeTitle(Notice notice)
    {
        if (notice.Title.Length == 0) return;

        BodyHost.Children.Add(new TextBlock
        {
            Text = notice.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
    }

    private void AddSeparator()
    {
        BodyHost.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 2, 0, 2),
            Background = BrushOf("HyDividerBrush"),
        });
    }

    private static TextBlock PlainText(string text, double size) => new()
    {
        Text = text,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = size + 7,
    };

    /// <summary>列表里的一行：前面一个圆点，后面是正文（多行时正文自动折行）。</summary>
    private static UIElement Bullet(string text)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dot = new TextBlock
        {
            Text = "•",
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Top,
            Foreground = BrushOf("HyTextTertiaryBrush"),
        };

        var body = PlainText(text, 13);

        Grid.SetColumn(dot, 0);
        Grid.SetColumn(body, 1);
        row.Children.Add(dot);
        row.Children.Add(body);

        return row;
    }

    /// <summary>
    /// 一张图片。
    /// ★ 直接给 BitmapImage 一个 http 网址即可 —— 它自己会下载。
    ///   下载不出来（断网 / 404）就把这张图藏掉，而不是留一块空白。
    /// </summary>
    private static UIElement NoticeImage(string url)
    {
        var image = new Image
        {
            Stretch = Stretch.Uniform,
            MaxHeight = 180,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        try
        {
            image.Source = new BitmapImage(new Uri(url));
        }
        catch
        {
            // 网址不合法：这张图直接不显示
            image.Visibility = Visibility.Collapsed;
            return image;
        }

        image.ImageFailed += (_, _) =>
        {
            try { image.Visibility = Visibility.Collapsed; } catch { }
        };

        return image;
    }

    private void AddAction(NoticeAction action)
    {
        var button = new Button
        {
            Content = action.Label.Length > 0 ? action.Label : Loc.T("notice.dismiss"),
            MinWidth = 88,
        };

        button.Click += (_, _) => RunAction(action);
        ActionHost.Children.Add(button);
    }

    // ============================================================
    //  等级：只影响图标与颜色，不影响任何行为
    // ============================================================

    private static string HighestLevel(List<Notice> notices)
    {
        var best = "info";
        var rank = 0;

        foreach (var notice in notices)
        {
            var value = notice.Level switch
            {
                "urgent" => 2,
                "warn" => 1,
                _ => 0,
            };

            if (value > rank)
            {
                rank = value;
                best = notice.Level;
            }
        }

        return best;
    }

    private void ApplyLevel(string level)
    {
        var (glyph, brushKey) = level switch
        {
            "warn" => ("\uE7BA", "HyWarningBrush"),
            "urgent" => ("\uE783", "HyErrorBrush"),
            _ => ("\uE946", "HyTextSecondaryBrush"),
        };

        try
        {
            LevelIcon.Glyph = glyph;
            if (BrushOf(brushKey) is { } brush) LevelIcon.Foreground = brush;
        }
        catch
        {
            // 图标画不出来不影响公告内容
        }
    }

    private static Brush? BrushOf(string key)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush)
            {
                return brush;
            }
        }
        catch
        {
            // 取不到就用默认色
        }

        return null;
    }

    // ============================================================
    //  按钮动作
    // ============================================================

    /// <summary>
    /// ★ 这就是那条边界：只认下面这几种动作，
    ///   服务器的 JSON 再怎么改也变不出别的行为来 ——
    ///   它可以让软件"显示什么"，但不能让软件"做什么"。
    /// </summary>
    private async void RunAction(NoticeAction action)
    {
        try
        {
            // 只放行 http / https：file:// 这类一律不碰
            if (action.Action == "openUrl"
                && action.Target.Length > 0
                && Uri.TryCreate(action.Target, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                await Windows.System.Launcher.LaunchUriAsync(uri);
            }
        }
        catch
        {
            // 没有默认浏览器等情况：点不开也不该抛到界面
        }

        CloseSafely();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseSafely();

    private void CloseSafely()
    {
        try { Closed?.Invoke(this, EventArgs.Empty); } catch { }
    }
}
