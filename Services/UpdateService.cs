using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HensieyeQuant.Services;

/// <summary>
/// 软件更新（检查 / 下载 / 解压覆盖）。
///
/// 服务器上只需要**两样东西**，都在站点的 public/download/ 下
/// （由 app/__init__.py 的 /download/&lt;文件名&gt; 路由直接服务，不需要登录）：
///
///     （开源演示版不连接更新服务器）
///
/// ★ 规则刻意做到最少，就是为了不再出"清单和包配不上"这类问题：
///     · 清单里**只需要一个版本号**（可选的说明文字纯装饰，不影响任何判断）；
///     · 包名由版本号**推导**（PackageNameFor），两边唯一的一条约定；
///     · 不校验 sha256、不比字节数 —— 下载完先解压到待用目录，
///       解压成功之后才去动安装目录（失败就什么都没发生）。
///
/// ★ 全流程只碰两个地方：
///       %LOCALAPPDATA%\HensieyeQuant\update\    下载的包 + 解压出来的新版本
///       安装目录                                 由 UpdateApplier 在程序退出后覆盖
///   ★★ 用户数据（班级表 / 偏好 / settings / 会话）全在
///      %LOCALAPPDATA%\HensieyeQuant\ 下的 data 与根目录，**更新永远不碰它们** ——
///      所以"更新后数据不丢"是结构上就成立的，不是靠小心翼翼地避开。
/// </summary>
public static class UpdateService
{
    /// <summary>服务器上的清单文件名。</summary>
    public const string ManifestName = "latest.json";

    /// <summary>更新相关文件的根目录。</summary>
    public static string Root => Path.Combine(LocalRoot, "update");

    /// <summary>解压好待用的新版本目录。</summary>
    public static string StagedDir => Path.Combine(Root, "staged");

    /// <summary>下载好的更新包。</summary>
    public static string PackagePath => Path.Combine(Root, "package.zip");

    /// <summary>更新包所在目录（清单与包都放在这里；包名由版本号推导）。</summary>
    public static string DownloadBaseUrl => AuthApi.BaseUrl + "/download";

    /// <summary>清单地址。</summary>
    public static string ManifestUrl => DownloadBaseUrl + "/" + ManifestName;

    /// <summary>
    /// 某个版本的更新包名（**全流程唯一的一条命名约定**）：
    ///
    ///     HensieyeQuant-1.2.4-win-x64.zip
    ///
    /// ★ 打包脚本（installer\build.ps1）产出的就是这个名字，客户端由清单里的版本号
    ///   推导出同一个名字。改这条规则要两边一起改，只改一边就会"找不到更新包"。
    /// </summary>
    public static string PackageNameFor(string version) =>
        "HensieyeQuant-" + version.Trim() + "-win-x64.zip";

    private static string LocalRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppPaths.FolderName);

    /// <summary>
    /// 服务器清单里的一条更新信息。
    /// ★ Version 是唯一"必须"的：Url 由它推导，Notes 只是显示给用户看的一段文字。
    /// </summary>
    public sealed record UpdateInfo(string Version, string Url, string Notes);

    /// <summary>
    /// 一次检查的结果。
    /// ★ 为什么要把"失败"和"没有新版本"分开：
    ///   两者的等待策略完全不同 ——
    ///     没有新版本 = 正常结论，安静等 6 小时再查；
    ///     失败（断网 / 404 / 清单还没传好 / JSON 不合法）= 只是这一下没通，10 秒后就该重试。
    ///   混成一个 null 的话，服务器那边刚出点问题，软件就要干等 6 小时才可能再看一眼。
    /// </summary>
    public readonly record struct CheckResult(UpdateInfo? Info, bool Failed, string Error);

    /// <summary>
    /// 检查有没有新版本（只要结果，不关心"这次是不是失败了"）。
    /// ★ 断网、服务器上没有清单、JSON 不合法 …… 一律返回 null（静默）；
    ///   更新提示绝不该变成"每次开机弹一个错误"。
    /// </summary>
    public static async Task<UpdateInfo?> CheckAsync() =>
        (await CheckDetailedAsync().ConfigureAwait(false)).Info;

    /// <summary>检查有没有新版本，并把"这次是不是失败了"一起报出来（失败要尽快重试，见 CheckResult）。</summary>
    public static async Task<CheckResult> CheckDetailedAsync()
    {
        if (LocalDemoBackend.Enabled)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            return new CheckResult(null, false, "");
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var json = await http.GetStringAsync(ManifestUrl).ConfigureAwait(false);

            // ★ 削掉可能存在的 BOM（U+FEFF）再解析。
            //   JSON 规范不允许开头有字节序标记，JsonDocument.Parse 见到它会直接抛异常；
            //   而这里是"出错就静默跳过"的设计 —— 症状变成"永远收不到更新提示"，
            //   既不报错也不提示，极难排查。写清单的工具（PowerShell 5.1 的
            //   Set-Content -Encoding UTF8 就会写 BOM）不受我们控制，所以在读的一侧兜住。
            json = json.TrimStart('\uFEFF');

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // ★ 清单里只看版本号。其它字段（url / sha256 / size …）一律不读 ——
            //   读得越多，能和包错配的东西就越多；包名由版本号推导，天然对得上。
            var version = root.TryGetProperty("version", out var v) ? v.GetString() : null;

            // 清单在、但没有版本号：算**失败**（多半是清单传了一半/空了），要重试
            if (string.IsNullOrWhiteSpace(version))
            {
                return new CheckResult(null, true, "服务器上的清单里没有 version");
            }

            // 走到这里说明清单是完好的：没有新版本就是**确实**没有，不是失败 —— 不用急着重试
            if (!AppVersion.IsNewer(version)) return new CheckResult(null, false, "");

            version = version.Trim();

            // 说明文字：有就显示，没有就显示"本次更新没有填写说明"，不影响更新本身
            var notes = root.TryGetProperty("notes", out var t) ? (t.GetString() ?? "") : "";

            var url = DownloadBaseUrl + "/" + PackageNameFor(version);

            return new CheckResult(new UpdateInfo(version, url, notes), false, "");
        }
        catch (Exception ex)
        {
            // 断网 / 404 / JSON 解析不了 …… 都归为"这一次失败"
            return new CheckResult(null, true, ex.Message);
        }
    }

    /// <summary>
    /// 下载更新包到 update\package.zip（progress 报 0~1 的进度）。
    /// ★ 不校验 sha256：安全靠"先整包下载、再完整解压，都成功了才动安装目录"
    ///   （解压失败 / 下载中断都会在动安装目录之前停下）。
    /// </summary>
    public static async Task<string> DownloadAsync(
        UpdateInfo info, IProgress<double>? progress, CancellationToken token)
    {
        Directory.CreateDirectory(Root);
        var part = PackagePath + ".part";

        try
        {
            using (var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
            using (var response = await http
                       .GetAsync(info.Url, HttpCompletionOption.ResponseHeadersRead, token))
            {
                // ★ 失败时把**服务器上那个地址**一起报出来，而不是只说 "404 (Not Found)"。
                //   404 几乎只有一个原因：清单里写的文件名，服务器 public\download\ 下没有 ——
                //   没传、名字不一样（Linux 区分大小写）、或者传到了别的目录。
                //   报错里带上 URL，一眼就能看出少的是哪一个文件，不用再靠猜。
                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidDataException(
                        $"下载更新包失败：HTTP {(int)response.StatusCode} —— 服务器上取不到这个文件：{info.Url}");
                }

                var total = response.Content.Headers.ContentLength ?? 0;

                await using var source = await response.Content.ReadAsStreamAsync(token);
                await using (var target = File.Create(part))
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    int read;

                    while ((read = await source.ReadAsync(buffer, token)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), token);
                        done += read;
                        if (total > 0) progress?.Report(Math.Clamp((double)done / total, 0, 1));
                    }
                }
            }

            File.Move(part, PackagePath, overwrite: true);
            progress?.Report(1);
            return PackagePath;
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    /// <summary>把更新包解压成待用的新版本（update\staged），并修正"包里多套了一层目录"的情况。</summary>
    public static Task PrepareAsync(CancellationToken token) => Task.Run(() =>
    {
        if (Directory.Exists(StagedDir)) Directory.Delete(StagedDir, recursive: true);
        Directory.CreateDirectory(StagedDir);

        // ★ 解压失败时给出人话。
        //   这一步的原始异常是 .NET 压缩库抛的（例如
        //   "Number of entries expected in End Of Central Directory …"），
        //   看的人完全无法联想到"服务器上那个 zip 传坏了/根本不是 zip"。
        try
        {
            ZipFile.ExtractToDirectory(PackagePath, StagedDir, overwriteFiles: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new InvalidDataException(
                "更新包解压失败：服务器上那个包可能传坏了、没传完，或者不是 zip（本次更新包必须是 zip）。原始错误："
                + ex.Message, ex);
        }

        FlattenSingleFolder(StagedDir);
    }, token);

    /// <summary>
    /// 解压后如果里面只有一个文件夹、没有文件（打包时多套了一层），就把里面的内容提上来。
    /// ★ 这一层防御很有必要：自己打包时一不留神就会多一层目录，
    ///   到了用户机器上表现就是"更新完程序没了"。
    /// </summary>
    private static void FlattenSingleFolder(string dir)
    {
        try
        {
            var entries = Directory.GetFileSystemEntries(dir);
            if (entries.Length != 1) return;

            var only = entries[0];
            if (!Directory.Exists(only)) return;

            foreach (var item in Directory.GetFileSystemEntries(only))
            {
                var target = Path.Combine(dir, Path.GetFileName(item));
                if (Directory.Exists(item)) Directory.Move(item, target);
                else File.Move(item, target, overwrite: true);
            }

            Directory.Delete(only, recursive: true);
        }
        catch
        {
            // 提不上来就按原样用：UpdateApplier 那边复制的是整个目录，仍然能用
        }
    }

    /// <summary>
    /// 更新完成后的收尾：清掉解压出来的暂存目录，只留最近一份旧版本备份（供回滚）。
    /// ★ 由**新版**在启动时调用 —— 那时候更新器（跑在 staged 里的那一个）已经退出，
    ///   文件不再被占用才删得掉。删不掉就下次再说，不报错。
    /// </summary>
    public static void CleanupAfterUpdate()
    {
        try
        {
            if (Directory.Exists(StagedDir)) Directory.Delete(StagedDir, recursive: true);
        }
        catch
        {
        }

        try
        {
            if (!Directory.Exists(Root)) return;

            var backups = Directory.GetDirectories(Root, "backup-*");
            Array.Sort(backups, StringComparer.OrdinalIgnoreCase);

            // 留最新的一份（万一新版有问题，用户还能回到上一版）
            for (var i = 0; i < backups.Length - 1; i++)
            {
                try { Directory.Delete(backups[i], recursive: true); } catch { }
            }
        }
        catch
        {
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
