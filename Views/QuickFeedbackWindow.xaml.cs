using System;
using System.IO;
using System.Text;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;

namespace HensieyeQuant.Views;

/// <summary>
/// 快捷工具 · 反馈（★ 2026-12-04）。
/// ★ 不做网络上传：提交后落到本机
///   %LOCALAPPDATA%\HensieyeQuant\feedback\feedback-yyyyMMdd-HHmmss.txt，
///   既不依赖服务器、也不需要登录，断网也能记下来。
/// ★ 走普通 IO 就够了（一次几 KB），没必要异步；失败时把原因写回提示行。
/// </summary>
public sealed partial class QuickFeedbackWindow : Window
{
    public QuickFeedbackWindow()
    {
        InitializeComponent();
        Title = "反馈";

        if (Content is FrameworkElement root)
        {
            root.Loaded += (_, _) => QuickWindows.CenterOnWorkArea(this, 440, 380);
        }
    }

    private void Send_Click(object sender, RoutedEventArgs e)
    {
        var title = TitleBox.Text.Trim();
        var body = BodyBox.Text.Trim();

        if (title.Length == 0 && body.Length == 0)
        {
            HintText.Text = "内容还是空的。";
            return;
        }

        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppPaths.FolderName,
                "feedback");

            Directory.CreateDirectory(folder);

            var file = Path.Combine(folder, $"feedback-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

            var text = new StringBuilder();
            text.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            if (title.Length > 0) text.AppendLine("标题：" + title);
            text.AppendLine();
            text.AppendLine(body);

            File.WriteAllText(file, text.ToString(), Encoding.UTF8);

            HintText.Text = "已记录：" + file;
            TitleBox.Text = "";
            BodyBox.Text = "";
        }
        catch (Exception ex)
        {
            // 磁盘满 / 没权限：把原因原样写出来，别让用户以为提交成功了
            HintText.Text = "保存失败：" + ex.Message;
        }
    }
}
