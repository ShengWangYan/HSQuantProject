using System;
using System.IO;
using HensieyeQuant.Core;
using HensieyeQuant.Services;
using HensieyeQuant.Services.GradeAnalysis;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace HensieyeQuant.Views;

/// <summary>
/// 成绩分析（老师端）：导入成绩单 → 规则引擎识别与分析 → 给出建议。
/// ★ 不用 AI，全部自研规则（见 Services/GradeAnalysis）。
/// </summary>
public sealed partial class GradeAnalysisPage : Page
{
    public string L(string key) => Loc.T(key);

    public GradeAnalysisPage()
    {
        InitializeComponent();
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Shell.MainWindowHandle);
            picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            picker.FileTypeFilter.Add(".xlsx");
            picker.FileTypeFilter.Add(".csv");
            picker.FileTypeFilter.Add(".txt");

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            StatusText.Text = Loc.T("grade.reading");
            var data = await File.ReadAllBytesAsync(file.Path);
            var grid = GradeSheetLoader.LoadGrid(data, file.Name);
            var sheet = GradeSheetRecognizer.Recognize(grid, file.Name);

            if (sheet.Students.Count == 0 || sheet.Subjects.Count == 0)
            {
                ClearResult();
                StatusText.Text = Loc.T("grade.recognizeFail");
                return;
            }

            var report = GradeAnalysisEngine.Analyze(sheet);
            RenderReport(report);
            StatusText.Text = Loc.T("grade.done", report.StudentCount, report.SubjectCount);
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.T("grade.fail", ex.Message);
        }
    }

    private void ClearResult()
    {
        EmptyText.Visibility = Visibility.Visible;
        SummaryGrid.Visibility = Visibility.Collapsed;
        AdvicePanel.Visibility = Visibility.Collapsed;
        SubjectPanel.Visibility = Visibility.Collapsed;
        WatchPanel.Visibility = Visibility.Collapsed;
        AdviceHost.Children.Clear();
        SubjectHost.Children.Clear();
        WatchText.Text = "";
    }

    private void RenderReport(GradeReport report)
    {
        EmptyText.Visibility = Visibility.Collapsed;
        SummaryGrid.Visibility = Visibility.Visible;
        AdvicePanel.Visibility = Visibility.Visible;
        SubjectPanel.Visibility = Visibility.Visible;

        CardStudents.Child = SummaryCard(Loc.T("grade.stat.students"), report.StudentCount.ToString());
        CardSubjects.Child = SummaryCard(Loc.T("grade.stat.subjects"), report.SubjectCount.ToString());
        CardPass.Child = SummaryCard(Loc.T("grade.stat.pass"),
            (report.AveragePassRate * 100).ToString("0") + "%");
        CardFocus.Child = SummaryCard(Loc.T("grade.stat.multiFail"), report.MultiFailCount.ToString());

        AdviceHost.Children.Clear();
        foreach (var advice in report.Advices)
            AdviceHost.Children.Add(MakeRow(advice.Tag, advice.Text));

        SubjectHost.Children.Clear();
        foreach (var s in report.Subjects)
        {
            var detail = Loc.T("grade.subject.line",
                s.Mean.ToString("0.#"),
                s.Median.ToString("0.#"),
                (s.PassRate * 100).ToString("0"),
                (s.ExcellentRate * 100).ToString("0"),
                s.StdDev.ToString("0.#"));
            SubjectHost.Children.Add(MakeRow(s.Name + "  ·  " + s.Level, detail));
        }

        if (report.WatchList.Count > 0)
        {
            WatchPanel.Visibility = Visibility.Visible;
            WatchText.Text = string.Join("、", report.WatchList);
        }
        else
        {
            WatchPanel.Visibility = Visibility.Collapsed;
            WatchText.Text = "";
        }
    }

    private static Border MakeRow(string title, string detail)
    {
        return new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 6),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush"),
            Background = ThemeBrush("CardBackgroundFillColorDefaultBrush"),
            Child = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock
                    {
                        Text = title,
                        FontWeight = FontWeights.SemiBold,
                    },
                    new TextBlock
                    {
                        Text = detail,
                        Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
                        TextWrapping = TextWrapping.Wrap,
                    },
                },
            },
        };
    }

    private static UIElement SummaryCard(string label, string value)
    {
        return new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock
                {
                    Text = label,
                    Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
                    FontSize = 12,
                },
                new TextBlock
                {
                    Text = value,
                    FontSize = 22,
                    FontWeight = FontWeights.SemiBold,
                },
            },
        };
    }

    private static Brush ThemeBrush(string key)
    {
        if (Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush)
            return brush;
        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }
}
