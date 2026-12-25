using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;

namespace HensieyeQuant.Views;

/// <summary>
/// 快捷工具 · 快速抽取（★ 2026-12-04）。
/// ★ 抽取内容完全由用户当场填写，只在内存里用一次；关窗即弃。
///   和主程序里的抽卡 / 惩罚抽取没有关系，也不读写任何班级或统计数据。
/// ★ 动效同样是原生 EntranceThemeTransition（结果重新加入视觉树时由系统播放）。
/// </summary>
public sealed partial class QuickDrawWindow : Window
{
    private const int RollMilliseconds = 1200;
    private const int TickMilliseconds = 60;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(TickMilliseconds) };
    private readonly Random _random = new();

    private List<string> _pool = new();
    private DateTime _stopAt;

    public QuickDrawWindow()
    {
        InitializeComponent();
        Title = "快速抽取";

        _timer.Tick += OnTick;
        Closed += (_, _) => _timer.Stop();

        if (Content is FrameworkElement root)
        {
            root.Loaded += (_, _) => QuickWindows.CenterOnWorkArea(this, 480, 440);
        }
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_timer.IsEnabled) return;

        var items = SplitLines(ItemsBox.Text);
        if (items.Count == 0)
        {
            HintText.Text = "内容是空的：先在框里填几项，每行一项。";
            return;
        }

        _pool = items;
        HintText.Text = "";
        StartButton.IsEnabled = false;
        _stopAt = DateTime.UtcNow.AddMilliseconds(RollMilliseconds);

        RestartEntrance();
        _timer.Start();
    }

    private void OnTick(object? sender, object e)
    {
        if (DateTime.UtcNow >= _stopAt)
        {
            _timer.Stop();
            StartButton.IsEnabled = true;

            ResultText.Text = _pool[_random.Next(_pool.Count)];
            RestartEntrance();
            return;
        }

        ResultText.Text = _pool[_random.Next(_pool.Count)];
    }

    private void RestartEntrance()
    {
        try
        {
            ResultHost.Children.Clear();
            ResultHost.Children.Add(ResultText);
        }
        catch
        {
        }
    }

    private static List<string> SplitLines(string text)
    {
        var list = new List<string>();

        foreach (var raw in text.Split('\n'))
        {
            var item = raw.Trim();
            if (item.Length > 0) list.Add(item);
        }

        return list;
    }
}
