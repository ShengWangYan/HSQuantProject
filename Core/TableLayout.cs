using System;
using System.Collections.Generic;

namespace HensieyeQuant.Core;

/// <summary>
/// 表格列宽自适应。
///
/// 量化表的列宽原本是照搬网页端的固定像素值（55~90px）。
/// 桌面窗口通常比网页内容区宽得多，照搬的结果就是：
/// 右边一大片空白，表头与表体各自缩在左边，看着很松垮。
///
/// 这里把「总宽 &lt; 可用宽度」时的差额按比例摊给每一列，
/// 让表格横向占满屏幕；总宽已经超出可用宽度时保持原样，
/// 由横向滚动条负责查看（不能为了塞下而把列压扁，
/// 那样姓名、班级名会立刻被截断）。
/// </summary>
public static class TableLayout
{
    /// <summary>
    /// 按比例放大列宽以填满可用宽度。
    /// 永远只放大不缩小，每列至少保留原宽。
    /// </summary>
    public static List<int> FitToWidth(IReadOnlyList<int> baseWidths, double availableWidth)
    {
        var result = new List<int>(baseWidths);
        if (availableWidth <= 0 || baseWidths.Count == 0) return result;

        var total = 0;
        foreach (var width in baseWidths) total += width;
        if (total <= 0 || total >= availableWidth) return result;

        var scale = availableWidth / total;
        for (var i = 0; i < baseWidths.Count; i++)
        {
            var grown = (int)Math.Round(baseWidths[i] * scale);
            result[i] = Math.Max(baseWidths[i], grown);
        }
        return result;
    }
}
