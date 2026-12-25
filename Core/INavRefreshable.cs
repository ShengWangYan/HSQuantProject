namespace HensieyeQuant.Core;

/// <summary>
/// 外壳复用已构造的页面实例时回调（避免每次侧栏切换都重新解析 XAML）。
/// </summary>
public interface INavRefreshable
{
    /// <param name="firstTime">首次进入该页（刚 new 出来）</param>
    void OnNavigatedTo(bool firstTime);
}