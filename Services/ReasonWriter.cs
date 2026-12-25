using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using HensieyeQuant.Core;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>
/// **记一条缘由**（与加减分同一次操作写下的那句话）。
///
/// ★★ 为什么要抽出来（2026-10 第三阶段后半）：
///   原来这段逻辑住在量化表页的 <c>RecordReasonFromDialog</c> 里（"缘由窗口"关窗时调）。
///   而悬浮栏的「记分」也要能写缘由 —— 但**学生面板里根本没有量化表页**。
///   两处各写一份的后果不是"多几行"，而是**字段会长歪**：
///   服务器就认这一份 body（className / studentId / reason / actor / changes…），
///   两边错一个键，另一端就读不到这条缘由。
///
/// ★ 这里只**造 body + 通知老师端**（都是纯数据），**不负责发送**：
///   发送要带界面反馈（发失败要提示一句），那属于调用方的界面职责 ——
///   页面用它的 SendReasonAsync，记分条用自己那一句。
/// </summary>
internal static class ReasonWriter
{
    /// <summary>
    /// 造一条缘由记录。
    /// </summary>
    /// <param name="student">这位学生（缘由**已经写进** <c>student[ClassQuant.KeyReason]</c> 了）。</param>
    /// <param name="merged">
    /// 这一次操作里发生过的加减分（**已按项合并成净增减量**，见 ClassQuantPage.MergeSteps）——
    /// 免得缘由记录里躺着五条一模一样的"日常 +1"。
    /// </param>
    /// <param name="originalReason">
    /// 改动前的缘由原文。缘由格是**累加**的（历史缘由都留着），
    /// 靠它才能只取"这次新追加的那一段"。
    /// </param>
    /// <returns>要发给服务器的 body；没有可记的（没写缘由 / 缘由没变 / 没有加减分）时返回 null。</returns>
    public static JsonObject? Build(System.Text.Json.Nodes.JsonObject student,
        List<(string Key, string Label, double Delta)> merged, string originalReason)
    {
        try
        {
            if (SheetSession.Sheet is null) return null;
            if (merged.Count == 0) return null;      // 一次加减分都没有：缘由本来就是灰的

            var current = QuantSheet.AsString(student[ClassQuant.KeyReason]).Trim();
            var previous = (originalReason ?? "").Trim();

            var added = current;
            if (previous.Length > 0)
            {
                if (current == previous) return null;                 // 缘由没动过：不记
                if (current.StartsWith(previous, StringComparison.Ordinal))
                {
                    added = current.Substring(previous.Length).Trim(); // 只取新追加的那一段
                }
            }

            if (added.Length == 0) return null;

            var changes = new JsonArray();
            foreach (var (key, label, delta) in merged)
            {
                changes.Add(new JsonObject
                {
                    ["key"] = key,
                    ["label"] = label,
                    ["delta"] = delta,
                });
            }

            var state = AppState.Current;
            var isStudentPanel = state.Panel == PanelMode.Student;

            var body = new JsonObject
            {
                ["className"] = SheetSession.ClassName,
                ["studentId"] = QuantSheet.AsLong(student["id"]),
                ["studentNo"] = QuantSheet.Cell(student, "no"),
                ["studentName"] = QuantSheet.Cell(student, "name"),
                ["reason"] = added,
                ["actor"] = isStudentPanel ? "student" : "head",
                ["changes"] = changes,
            };

            // ★ 让老师端也知道这条缘由（Kind = reason）。
            //   埋在这里而不是缘由框的 TextChanged 里：那会**每敲一个字**报一条，
            //   这里已经是"确实写了缘由"的判定之后，一次操作只报一条。
            state.Activity.Log(new ActivityEntry
            {
                At = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Actor = state.DeviceName,
                Panel = isStudentPanel ? "student" : "head",
                ClassName = SheetSession.ClassName,
                Kind = "reason",
                Student = QuantSheet.Cell(student, "name"),
                StudentNo = QuantSheet.Cell(student, "no"),
                StudentId = QuantSheet.AsLong(student["id"]),
                Item = "缘由",
                Text = added,
            });

            return body;
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("记缘由失败（不影响加减分本身）", ex);
            return null;
        }
    }

    /// <summary>
    /// 把一句新缘由**追加**到这位学生的缘由格里（历史缘由保留，与页面里那口框一致）。
    /// 返回追加前的原文 —— 交给 <see cref="Build"/> 当 originalReason，才能只记新增那一段。
    /// </summary>
    public static string Append(System.Text.Json.Nodes.JsonObject student, string text)
    {
        var original = QuantSheet.AsString(student[ClassQuant.KeyReason]);

        var added = (text ?? "").Trim();
        if (added.Length == 0) return original;

        var existing = original.TrimEnd();
        student[ClassQuant.KeyReason] = existing.Length > 0 ? existing + "\n" + added : added;

        return original;
    }
}
