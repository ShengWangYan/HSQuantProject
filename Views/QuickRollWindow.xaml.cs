using System;
using System.Collections.Generic;
using HensieyeQuant.Models;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;

namespace HensieyeQuant.Views;

/// <summary>
/// 快捷工具 · 快速点名（★ 2026-12-04）。
/// ★ 名单来源 = 软件里**当前打开的班级表格**（<see cref="SheetSession.Sheet"/>），
///   用户不需要导入、也没有地方设置名单；界面里那份预览是只读的。
/// ★ 只随机挑一个名字显示，不改分数、不写日志、不动表格 ——
///   和主程序里的抽卡 / 惩罚抽取不是一回事。
/// ★ 动效：60ms 换一次名字（视觉上滚动），1.2 秒后定格；
///   定格时把结果重新加入视觉树，触发 XAML 里的 EntranceThemeTransition（原生动画）。
/// </summary>
public sealed partial class QuickRollWindow : Window
{
    private const int RollMilliseconds = 1200;
    private const int TickMilliseconds = 60;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(TickMilliseconds) };
    private readonly Random _random = new();

    private List<string> _pool = new();
    private DateTime _stopAt;

    public QuickRollWindow()
    {
        InitializeComponent();
        Title = "快速点名";

        _timer.Tick += OnTick;
        Closed += (_, _) => _timer.Stop();

        if (Content is FrameworkElement root)
        {
            root.Loaded += (_, _) =>
            {
                QuickWindows.CenterOnWorkArea(this, 480, 460);
                LoadRoster();
            };
        }
    }

    /// <summary>
    /// 从当前班级表格取名单。表格没打开（或还没加载完）时给一句明确提示，
    /// 而不是让用户对着空列表猜。
    /// </summary>
    private void LoadRoster()
    {
        var sheet = SheetSession.Sheet;
        var names = new List<string>();

        if (sheet is not null)
        {
            foreach (var student in sheet.Students)
            {
                var no = QuantSheet.AsString(student["no"]).Trim();
                var name = QuantSheet.AsString(student["name"]).Trim();

                if (no.Length == 0 && name.Length == 0) continue;

                names.Add(name.Length > 0
                    ? (no.Length > 0 ? no + "  " + name : name)
                    : no);
            }
        }

        _pool = names;
        NameList.ItemsSource = names;

        SourceText.Text = sheet is null
            ? "没读到当前表格：请先在软件里打开班级表格，再回来点开这个窗口"
            : SheetSession.ClassName + " · 共 " + names.Count + " 人";
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_timer.IsEnabled) return;

        if (_pool.Count == 0)
        {
            HintText.Text = SheetSession.Sheet is null
                ? "当前没有打开班级表格。"
                : "当前班级表格里没有学生。";
            return;
        }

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
            RestartEntrance();      // 定格时再播一次原生进入动画
            return;
        }

        ResultText.Text = _pool[_random.Next(_pool.Count)];
    }

    /// <summary>
    /// 让结果区重播原生进入动画：Clear 之后再 Add 回同一个 Grid，
    /// 触发 ChildrenTransitions 里的 EntranceThemeTransition（系统动画，不是手写 Storyboard）。
    /// </summary>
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
}
