using System;
using System.Text.Json.Nodes;
using HensieyeQuant.Core;
using HensieyeQuant.Models;

namespace HensieyeQuant.Services;

/// <summary>一步记分的结果。</summary>
/// <param name="Ok">这一步是不是真的发生了（格子不可加减、分数没变化时为 false）。</param>
/// <param name="Reordered">名次动了没有（动了才需要整表重绘，见调用方）。</param>
internal readonly record struct ScoreStep(bool Ok, bool Reordered);

/// <summary>
/// **记分**这件事本身（与界面无关的那一半）。
///
/// ★★ 为什么要有它（2026-10 第三阶段）：
///   原来"给某个学生加减多少分"整套逻辑住在量化表页的 <c>StepCellValue</c> 里 ——
///   而下一步要做的**悬浮栏「记分」**是在学生面板里用的，那时量化表页**根本不存在**
///   （学生端没有左侧栏、也不建那一页）。
///   于是把与界面无关的那几件抽出来，**只有一份实现**：
///     · 流水（<see cref="ScoreLog"/>：谁、什么时候、给誰的哪一项、加减多少）；
///     · 学生端上报（<see cref="ActivityLog"/>：让老师端几秒内看到"学生动了表格"）；
///     · 待重放的加减分（冲突时叠到服务端最新版上，见 <see cref="SheetSession"/>）；
///     · 重算总分与名次、标脏、广播重画。
///   ★ 界面只负责"我这块视图怎么重画" —— 页面刷新那一格、
///     悬浮栏刷新它那张小表，各画各的，但**分数只有一份、落盘只有一套**。
///
/// ★ 唯一入口：<see cref="Step"/>。任何新界面要记分都调它，不要自己改格子 + 自己保存。
/// </summary>
internal static class ScoreWriter
{
    /// <summary>
    /// 给学生 <paramref name="student"/> 的 <paramref name="colKey"/> 这一项加上
    /// <paramref name="delta"/>（负数就是扣分）。
    /// </summary>
    /// <param name="itemLabel">
    /// 这一项的中文名（流水里要写人能看懂的名字，不能只写 daily）。
    /// 由调用方给 —— 因为列名可能被用户改过（见 ClassQuantPage.ScoreItemLabel）。
    /// </param>
    public static ScoreStep Step(JsonObject? student, string colKey, double delta, string itemLabel)
    {
        try
        {
            var sheet = SheetSession.Sheet;
            if (sheet is null || student is null || colKey.Length == 0) return default;

            // ★★ 上了「防误触」锁：任何界面都别想加减分（2026-10 按用户要求）。
            //    ★ 拦在**这里**而不是各个按钮上：这是所有记分路径的唯一入口
            //      （记分面板、量化表里的 ±、将来任何新界面都调它）——
            //      拦一处就全拦住了，也不会出现"某个界面忘了判断锁"。
            //    ★ 界面上的按钮该灰还灰（那是体验）；但**防线是这一句**。
            if (SheetSession.Locked) return default;

            // 格子里没有可加减的数字、或者这一下没有实际变化 → 什么都不做
            if (!Views.ClassQuantPage.TryStepValue(student[colKey], delta, out var next) || next is null)
            {
                return default;
            }

            student[colKey] = next;

            var state = AppState.Current;
            var isStudentPanel = state.Panel == PanelMode.Student;

            // ★ 实时流水：这一步真的改动了分数，立刻记一条。
            //   四样都齐 —— 谁（本机名）、什么时候、给谁的哪一项、加减了多少。
            //   ★ 上传失败不影响这里的操作：ScoreLog 会把没发出去的攒着，
            //     联网后自动补传（见 Services/ScoreLog.cs）。
            state.ScoreLog.Log(new ScoreLogEntry
            {
                At = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Actor = state.DeviceName,
                ClassName = SheetSession.ClassName,
                Student = QuantSheet.Cell(student, "name"),
                StudentNo = QuantSheet.Cell(student, "no"),
                StudentId = QuantSheet.AsLong(student["id"]),
                ItemKey = colKey,
                Item = itemLabel,
                Delta = delta,
                After = QuantSheet.CellNumber(student, colKey),
            });

            // ★ 学生端的每一次操作都让老师端知道（见 Services/ActivityLog.cs）。
            //   非学生面板时 Log 内部会直接返回 —— 老师自己操作不用通知自己。
            //   比流水多一个"操作前的分"，老师端才好显示成"10 → 11"。
            state.Activity.Log(new ActivityEntry
            {
                At = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Actor = state.DeviceName,
                Panel = isStudentPanel ? "student" : "head",
                ClassName = SheetSession.ClassName,
                Kind = "score",
                Student = QuantSheet.Cell(student, "name"),
                StudentNo = QuantSheet.Cell(student, "no"),
                StudentId = QuantSheet.AsLong(student["id"]),
                ItemKey = colKey,
                Item = itemLabel,
                Delta = delta,
                Before = QuantSheet.CellNumber(student, colKey) - delta,
                After = QuantSheet.CellNumber(student, colKey),
            });

            // ★ 两端都记：万一提交时撞上服务端的新版本，靠它把这几分重新叠上去
            //   （见 SheetSession.PendingSteps 与 MergeConflictAsync）—— 老师端与学生端一视同仁。
            SheetSession.AddPendingStep(QuantSheet.AsLong(student["id"]), colKey, delta);

            // 改一个分数会影响所有人的排名：整表重算总分与名次（只算数字，不动行顺序）
            ClassQuant.RecalcAll(sheet.Students, sheet.Columns);

            // ★ 默认不自动排列（2026-12）：加减分**不**重排行顺序，学生位置不动；
            //   要按名次重排由「计算排名」按钮显式触发（ClassQuantPage.CalcRank_Click）。

            // 标脏（400ms 防抖后落盘）+ 广播重画：
            // 首页那块、悬浮栏那块读的是**同一份表**，立刻跟着变。
            SheetSession.MarkDirty();
            SheetSession.NotifyChanged();

            if (!isStudentPanel)
                ExperimentRetentionStats.Current.RecordScoringDay();

            return new ScoreStep(true, false);
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("记分失败", ex);
            return default;
        }
    }
}
