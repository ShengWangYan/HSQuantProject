using System;
using Microsoft.UI.Dispatching;

namespace HensieyeQuant.Services;

/// <summary>
/// 窗口尺寸变化的**合帧器**：把"拖动窗口边缘时每帧都来一次"的重活，
/// 压成"最多每 N 毫秒干一次 + 停手后再补一次"。
///
/// ★★ 要解决的问题（老师 / 一体机上的真实反馈）：
///   按住窗口边缘拖大拖小时，系统的 <c>SizeChanged</c> 是**每一帧都发一次**的
///   （60fps 就是每秒 60 次）。而挂在它上面的活往往很重 ——
///   重算整张表的列宽（要动几百个格子的列定义，进而让几百个格子重新量一遍字）、
///   重摆几个浮动窗口（要读实际尺寸、算几何）……
///   照单全收的结果就是：拖一下卡一下，CPU 被 UI 线程占满，
///   **连系统里别的窗口都跟着顿**（这台机器上一共有几个核心，全被这一件事吃掉）。
///
/// ★★ 为什么是"限流 + 补尾单"（不是纯防抖）：
///   · 纯防抖（等停手才做）= 拖动过程中界面**完全不跟手**：窗口已经拉宽了，
///     里面的表格还停在老宽度上，右边空出一条，松手才"啪"地补上 —— 那是另一种卡。
///   · 限流 = 拖动过程中照样在变，只是从每秒 60 次降到每秒十来次：
///     看上去仍然是**连续地跟着长**，但工作量降到五分之一以下。
///   · 补尾单 = 停手那一刻再补算一次，保证**最终一定严丝合缝**
///     （不会因为最后一次没跨过间隔而留下一条缝）。
///
/// ★ 想调手感只改构造时传的 <c>intervalMs</c>：
///   调小 = 更跟手、更费 CPU；调大 = 更省 CPU、拖动时"跟"得糙一点。
///
/// ★ 计时器建不起来（极少数情况）不会让功能失效：退化成"每次都做"（与改造前一致），
///   慢一点但一件事都不会漏。
/// </summary>
internal sealed class ResizeSettle
{
    /// <summary>两次"真干活"之间至少隔这么久（毫秒）。</summary>
    private readonly double _intervalMs;

    /// <summary>真正要干的那件重活。</summary>
    private readonly Action _work;

    /// <summary>补尾单用的计时器（一次性，不重复）。</summary>
    private readonly DispatcherQueueTimer? _timer;

    /// <summary>上一次干活是在什么时候（<see cref="Environment.TickCount64"/>）。</summary>
    private long _lastRunTicks;

    /// <param name="queue">UI 线程队列（拿不到也能用，见类注释）。</param>
    /// <param name="intervalMs">两次之间至少隔多少毫秒。</param>
    /// <param name="work">要干的那件重活。</param>
    public ResizeSettle(DispatcherQueue? queue, int intervalMs, Action work)
    {
        _intervalMs = Math.Max(16, intervalMs);
        _work = work;

        if (queue is null) return;

        try
        {
            _timer = queue.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(_intervalMs);
            _timer.IsRepeating = false;                 // 尾单只要一次
            _timer.Tick += (_, _) => Run();
        }
        catch
        {
            // 建不起计时器就退化成"每次都做"（见类注释）
        }
    }

    /// <summary>
    /// 尺寸又变了。
    /// · 距上次干活已经超过间隔 → **马上**干一次（拖动刚开始的那一下要立刻跟手）；
    /// · 还在间隔里 → 排一个尾单，间隔一到就干（拖动过程中就是这样一次次跟上的）。
    /// </summary>
    public void Bump()
    {
        try
        {
            // 没有计时器（或已在同一帧里被调用过）时，退回"每次都做"
            if (_timer is null)
            {
                Run();
                return;
            }

            if (Environment.TickCount64 - _lastRunTicks >= _intervalMs)
            {
                Run();
                return;
            }

            // 拖动中：重新计时。连续 Bump 只会有一个尾单排着，不会越排越多
            _timer.Stop();
            _timer.Start();
        }
        catch
        {
            Run();
        }
    }

    /// <summary>立刻干一次（页面要走了、或者要确保"最终状态一定正确"时用）。</summary>
    public void Flush()
    {
        try { _timer?.Stop(); } catch { }
        Run();
    }

    /// <summary>把排着的尾单丢掉（页面卸载时用：不能再让一个废弃的页面去改界面）。</summary>
    public void Stop()
    {
        try { _timer?.Stop(); } catch { }
    }

    private void Run()
    {
        _lastRunTicks = Environment.TickCount64;

        try { _timer?.Stop(); } catch { }

        // ★ 先记时间再干活：重的活本身可能会再触发一次尺寸变化，
        //   有了这个时间戳就不会在它里面无限地"马上再来一次"。
        try
        {
            _work();
        }
        catch
        {
            // 一次重排失败不该把整个尺寸变化的链路带崩：下一次变化还会再试
        }
    }
}
