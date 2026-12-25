using System.Threading.Tasks;

namespace HensieyeQuant.Core;

/// <summary>
/// 页面若实现此接口，外壳就能在退出程序之前让它把还没落盘的内容保存下来。
/// </summary>
public interface IReloadable
{
    /// <summary>
    /// 把还没落盘的改动立刻写回本机。
    /// 退出程序前会 await 一次 —— 否则"改完最后一个数字就关窗口"会丢掉那次改动
    /// （页面里是 400 毫秒防抖保存，来不及触发）。
    /// </summary>
    Task FlushPendingAsync() => Task.CompletedTask;
}
