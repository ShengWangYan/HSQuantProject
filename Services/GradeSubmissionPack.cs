using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// 年级材料「一键包」：量化表 xlsx + 班风周报（文本）+ 提交说明。
/// 用于实验 A：验证班主任是否愿意为固定版式交材料付费。
/// </summary>
internal static class GradeSubmissionPack
{
    /// <summary>打成 zip；没有学生数据时返回 null。</summary>
    public static async Task<byte[]?> BuildAsync(
        ClassSheetStore store,
        QuantSheet sheet,
        string? reportText,
        CancellationToken ct = default)
    {
        if (sheet.Students.Count == 0) return null;

        var xlsx = await store.ExportAsAsync(sheet, ClassSheetStore.ExportFormat.Xlsx, ct)
            .ConfigureAwait(false);
        if (xlsx is null || xlsx.Length == 0) return null;

        var className = string.IsNullOrWhiteSpace(sheet.ClassName)
            ? ClassSheetStore.DefaultClassName
            : sheet.ClassName;

        var stamp = DateTime.Now;
        var weekEnd = stamp.ToString("yyyy-MM-dd");
        var weekStart = stamp.AddDays(-6).ToString("yyyy-MM-dd");

        var report = (reportText ?? "").Trim();
        if (report.Length == 0)
            report = ReportFacts.Local(sheet);

        var readme = new StringBuilder();
        readme.AppendLine("班级文明量化材料提交包");
        readme.AppendLine("────────────────────────");
        readme.AppendLine("班级：" + className);
        readme.AppendLine("统计周：" + weekStart + " 至 " + weekEnd);
        readme.AppendLine("生成时间：" + stamp.ToString("yyyy-MM-dd HH:mm:ss"));
        readme.AppendLine("软件版本：" + AppVersion.Text);
        readme.AppendLine();
        readme.AppendLine("【包内文件】");
        readme.AppendLine("  1_量化明细表.xlsx — 全班加扣分账本（与软件内一致）");
        readme.AppendLine("  2_班风周报.txt — 本周概况（可贴进汇报或再排版）");
        readme.AppendLine("  3_数据摘要.txt — 交给 AI/周报的原始事实清单");
        readme.AppendLine();
        readme.AppendLine("【数据口径】");
        readme.AppendLine(ReportFacts.Build(sheet).Replace("\n", Environment.NewLine));
        readme.AppendLine();
        readme.AppendLine("班主任签字：____________    日期：____________");
        readme.AppendLine("年级组签收：____________    日期：____________");

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddUtf8(zip, "0_提交说明.txt", readme.ToString());
            AddBinary(zip, "1_量化明细表.xlsx", xlsx);
            AddUtf8(zip, "2_班风周报.txt", report.Length > 0 ? report : "（本周暂无周报正文，请在软件内生成后再导出。）");
            AddUtf8(zip, "3_数据摘要.txt", ReportFacts.Build(sheet));
        }

        return buffer.ToArray();
    }

    private static void AddUtf8(ZipArchive zip, string name, string text)
    {
        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(text);
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(bom, 0, bom.Length);
        stream.Write(body, 0, body.Length);
    }

    private static void AddBinary(ZipArchive zip, string name, byte[] data)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }
}