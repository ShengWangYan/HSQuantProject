using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;

namespace HensieyeQuant.Services;

/// <summary>
/// 单实例：同一时间只允许一个软件在跑；第二次启动只把已经在跑的那个窗口**叫出来**。
///
/// ★ 为什么更新功能必须要它：更新要替换安装目录，而正在运行的 exe 是锁着的。
///   如果开机自启的托盘实例和用户手点的实例同时存在，替换会**必然失败**。
///
/// ★ 为什么用"具名 Mutex + 具名事件"：
///   非打包应用没有现成的单实例 API；这两个是 .NET 自带的，零依赖，
///   而且不需要自定义 IPC —— 第二个实例只需要发一个"把窗口显示出来"的信号。
///
/// ★★ 为什么还要一个"回应（Ack）"通道：
///   以前第二个实例发完信号就无脑退出。万一第一个实例已经卡死 / 托盘没起来 /
///   界面是坏的，信号发出去没人接，第二个又退了 ——
///   用户看到的就是"点图标毫无反应"，而且**从此这台电脑上再也打不开**（每次都被它挡回去）。
///   现在第二个实例会等最多 2.5 秒等对方回应：得到回应才退出；
///   没回应就自己正常启动起来（宁可短暂多开一个，也不能打不开）。
/// </summary>
public static class SingleInstance
{
    /// <summary>主程序单实例互斥体名（更新监测进程用它判断主界面是否还在）。</summary>
    public const string MutexNameForAgent = @"Local\HensieyeQuantOpen.SingleInstance";

    private const string MutexName = MutexNameForAgent;
    private const string SignalName = @"Local\HensieyeQuantOpen.ShowWindow";
    private const string AckName = @"Local\HensieyeQuantOpen.ShowWindowAck";

    /// <summary>等第一个实例回应的最长时间。</summary>
    private const int AckTimeoutMs = 2500;

    private static Mutex? _mutex;
    private static EventWaitHandle? _signal;
    private static EventWaitHandle? _ack;

    /// <summary>
    /// 抢占"唯一实例"身份，并建好信号通道。
    /// 返回 true = 本进程是那唯一的一个；false = 已经有在跑的了（调用方应尝试交接后退出）。
    /// </summary>
    public static bool Claim()
    {
        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);

            if (!createdNew)
            {
                _mutex.Dispose();
                _mutex = null;
                return false;
            }

            // ★ 信号通道在这里就建好：晚了的话，抢在中间启动的第二个实例会 OpenExisting 失败，
            //   表现就是"点了图标没反应"。
            _signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName);

            // ★ 回应通道：第二个实例靠它判断"第一个实例是不是真的把窗口显示出来了"。
            _ack = new EventWaitHandle(false, EventResetMode.AutoReset, AckName);

            return true;
        }
        catch
        {
            // 拿不到互斥体（权限等极端情况）时宁可允许多开，也不能让程序打不开
            return false;
        }
    }

    /// <summary>第二个实例调用：通知"已经在跑的那个"把窗口显示出来。</summary>
    public static void SignalFirst()
    {
        try
        {
            using var handle = EventWaitHandle.OpenExisting(SignalName);
            handle.Set();
        }
        catch
        {
            // 第一个实例还没建好通道：这次就算点了没反应，下次会正常
        }
    }

    /// <summary>
    /// 第二个实例调用：把已有实例叫出来，并**等它回应**。
    /// 返回 true  = 对方真的把窗口显示出来了，本进程可以安全退出；
    /// 返回 false = 对方没回应（卡死 / 界面坏了 / 通道没建好），调用方应当自己启动。
    /// </summary>
    public static bool HandOverToFirst()
    {
        SignalFirst();

        var deadline = Environment.TickCount64 + AckTimeoutMs;
        while (true)
        {
            var remain = deadline - Environment.TickCount64;
            if (remain <= 0) return false;

            try
            {
                using var ack = EventWaitHandle.OpenExisting(AckName);
                return ack.WaitOne((int)remain);
            }
            catch
            {
                // 对方还没把回应通道建起来（正在启动中）：等一小会儿再试
                try { Thread.Sleep(120); } catch { }
            }
        }
    }

    /// <summary>
    /// 第一个实例调用：后台等着被叫，收到信号就在界面线程上把窗口显示出来，
    /// 显示成功后再回一个"我已经响应了"的信号（见 HandOverToFirst）。
    /// </summary>
    public static void Listen(DispatcherQueue? queue, Action show)
    {
        if (_signal is null || queue is null) return;

        _ = Task.Run(() =>
        {
            while (true)
            {
                try
                {
                    if (!_signal.WaitOne()) break;

                    queue.TryEnqueue(() =>
                    {
                        try
                        {
                            show();

                            // ★ 只有真的显示出来了才回应 —— show 抛异常时不应答，
                            //   于是第二个实例会自己启动起来（总比谁都打不开强）。
                            try { _ack?.Set(); } catch { }
                        }
                        catch (Exception ex)
                        {
                            Services.StartupLog.WriteException("单实例：被叫醒时显示窗口失败", ex);
                        }
                    });
                }
                catch
                {
                    break;
                }
            }
        });
    }
}
