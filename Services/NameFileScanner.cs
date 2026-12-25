using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HensieyeQuant.Services;

/// <summary>
/// 名单文件扫描引擎：在后台把本机上"可能是学生名单"的文件找出来，**边找边报**。
///
/// ★ 为什么不直接暴力遍历整个硬盘：
///   一个装了东西的 C 盘有几十万到上百万个文件，暴力走一遍要好几分钟、
///   硬盘灯一直亮；而其中绝大多数目录（Windows / Program Files / AppData）
///   跟"学生名单"毫无关系。所以分两级：
///     第 1 级 常用位置：桌面 / 文档 / 下载 / OneDrive —— 名单基本都在这儿，
///                       通常**一秒内**出结果，用户马上有东西可点；
///     第 2 级 其余磁盘：后台接着扫，边扫边往界面追加，随时可以停。
///
/// ★ 实时监测只用 FileSystemWatcher 盯"常用位置"：
///   整个硬盘是盯不住的 —— 那要给每个目录都注册一个监听，
///   句柄和内存会爆掉（Windows 本身也不允许）。
///
/// ★ 线程：所有事件都在**后台线程**触发。界面那边必须自己切回 UI 线程
///   （见 ClassQuantPage.BuildImportPanel 里的 DispatcherQueue）。
/// </summary>
internal sealed class NameFileScanner : IDisposable
{
    /// <summary>一个候选文件。</summary>
    internal sealed record Found(string Path, string Name, long Size, DateTime Modified, bool Likely);

    /// <summary>一批新发现的文件（后台线程；成批上报是为了别把界面刷爆）。</summary>
    public event Action<IReadOnlyList<Found>>? FoundBatch;

    /// <summary>两级都扫完了（被取消时不会触发）。</summary>
    public event Action? Finished;

    /// <summary>名单文件常见的几种格式 —— 与导入功能支持的格式保持一致。</summary>
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xlsx", ".xls", ".docx", ".csv", ".txt",
    };

    /// <summary>
    /// 文件名里带这些词的，几乎可以断定是名单 —— 会被标记为"更像"，
    /// 界面可以据此把它们往前排。
    /// </summary>
    private static readonly string[] Keywords =
    {
        "名单", "学生", "班级", "花名册", "名册", "成绩", "座次", "考勤",
        "roster", "student", "class", "list", "name",
    };

    /// <summary>
    /// 扫到这些目录就不往下钻了：全是系统和程序的窝，跟名单无关，
    /// 光这一条就能省掉大半扫描时间。
    /// </summary>
    private static readonly string[] SkipFolders =
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData",
        "AppData", "$Recycle.Bin", "System Volume Information", "$Windows.~BT",
        "node_modules", ".git", ".nuget", ".vs", ".vscode", ".gradle", ".cache",
        "Recovery", "MSOCache", "PerfLogs", "Intel", "AMD", "NVIDIA",
    };

    /// <summary>往下钻的层数上限：再深的目录基本不可能是名单。</summary>
    private const int MaxDepth = 12;

    /// <summary>成批上报的节奏：攒够一批或过这么久就报一次。</summary>
    private const int FlushMilliseconds = 150;

    private CancellationTokenSource? _cts;
    private readonly List<FileSystemWatcher> _watchers = new();

    private readonly List<Found> _pending = new();
    private readonly object _gate = new();
    private DateTime _lastFlush = DateTime.UtcNow;

    /// <summary>扫过的文件（同一路径只报一次：两级扫描可能重叠）。</summary>
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);

    public bool IsRunning => _cts is not null;

    /// <summary>开始扫描（会先把上一次的扫描与监听全部收掉）。</summary>
    public void Start()
    {
        Stop();

        var cts = new CancellationTokenSource();
        _cts = cts;

        _seen.Clear();

        WatchCommonPlaces();

        _ = Task.Run(() => ScanAsync(cts.Token), cts.Token);
    }

    /// <summary>停止扫描，并撤掉所有实时监听。</summary>
    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }

        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
                // 撤不掉这一个不影响其它
            }
        }
        _watchers.Clear();

        try { _cts?.Dispose(); } catch { }
        _cts = null;
    }

    public void Dispose() => Stop();

    /// <summary>
    /// 扫描主体：先跑常用位置（求快），再跑其余磁盘（求全）。
    /// </summary>
    private async Task ScanAsync(CancellationToken token)
    {
        // ---- 第 1 级：常用位置 ----
        foreach (var root in CommonPlaces())
        {
            if (token.IsCancellationRequested) return;
            ScanTree(root, token, 0);
        }

        // 先把第 1 级的结果送出去，别让用户干等
        Flush(force: true);

        // ---- 第 2 级：其余磁盘 ----
        foreach (var root in OtherDrives())
        {
            if (token.IsCancellationRequested) return;
            ScanTree(root, token, 0);
        }

        Flush(force: true);

        if (!token.IsCancellationRequested) Finished?.Invoke();

        await Task.CompletedTask;
    }

    /// <summary>常用位置：名单文件最可能待的地方（秒级出结果靠的就是它）。</summary>
    private static IEnumerable<string> CommonPlaces()
    {
        var list = new List<string>();

        void Add(string? path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path) && !list.Contains(path))
                {
                    list.Add(path);
                }
            }
            catch
            {
                // 取不到就跳过
            }
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

        try
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile))
            {
                Add(Path.Combine(profile, "Downloads"));
                Add(Path.Combine(profile, "OneDrive"));
                Add(Path.Combine(profile, "OneDrive", "桌面"));
                Add(Path.Combine(profile, "OneDrive", "Desktop"));
                Add(Path.Combine(profile, "OneDrive", "文档"));
                Add(Path.Combine(profile, "OneDrive", "Documents"));
            }
        }
        catch
        {
            // 拼不出来就只用上面那两个
        }

        return list;
    }

    /// <summary>本机所有固定磁盘的根目录（U 盘、光驱不碰）。</summary>
    private static IEnumerable<string> OtherDrives()
    {
        DriveInfo[] drives;

        try { drives = DriveInfo.GetDrives(); }
        catch { yield break; }

        foreach (var drive in drives)
        {
            string root;

            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                root = drive.RootDirectory.FullName;
            }
            catch
            {
                continue;
            }

            yield return root;
        }
    }

    /// <summary>
    /// 递归扫一棵目录树：找到候选文件就按批上报，碰到系统目录就不再往下钻。
    /// ★ 全程不抛异常：权限不足、路径过长、设备被拔，都只是跳过。
    /// </summary>
    private void ScanTree(string dir, CancellationToken token, int depth)
    {
        if (depth > MaxDepth || token.IsCancellationRequested) return;

        // ---- 本层的文件 ----
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (token.IsCancellationRequested) return;

                var name = Path.GetFileName(file);
                if (!Extensions.Contains(Path.GetExtension(name))) continue;
                if (!_seen.Add(file)) continue;

                Report(Make(file, name));
            }
        }
        catch
        {
            // 这一层读不动：跳过，继续看子目录
        }

        // ---- 子目录 ----
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (token.IsCancellationRequested) return;

                var leaf = Path.GetFileName(sub);
                if (SkipFolders.Any(s => string.Equals(s, leaf, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                ScanTree(sub, token, depth + 1);
            }
        }
        catch
        {
            // 同上
        }
    }

    /// <summary>实时监测常用位置：新落进来的名单文件直接进列表。</summary>
    private void WatchCommonPlaces()
    {
        foreach (var root in CommonPlaces())
        {
            try
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                };

                watcher.Created += (_, e) => OnWatched(e.FullPath);
                watcher.Renamed += (_, e) => OnWatched(e.FullPath);

                watcher.EnableRaisingEvents = true;

                _watchers.Add(watcher);
            }
            catch
            {
                // 盯不上就算了：静态扫描照样能把它列出来
            }
        }
    }

    private void OnWatched(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            if (!Extensions.Contains(Path.GetExtension(name))) return;
            if (!File.Exists(path)) return;
            if (!_seen.Add(path)) return;

            Report(Make(path, name));
            Flush(force: true);
        }
        catch
        {
            // 文件刚好被删掉 / 改名，忽略即可
        }
    }

    private static Found Make(string path, string name)
    {
        long size = 0;
        var modified = DateTime.MinValue;

        try
        {
            var info = new FileInfo(path);
            size = info.Length;
            modified = info.LastWriteTime;
        }
        catch
        {
            // 拿不到元信息不影响"列出来"
        }

        return new Found(path, name, size, modified, IsLikely(name));
    }

    /// <summary>文件名里带关键词 → 更像名单，界面可以往前排。</summary>
    private static bool IsLikely(string name) =>
        Keywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));

    /// <summary>攒一批再报：逐个报会把界面刷爆（全盘扫描一秒能有上千个文件）。</summary>
    private void Report(Found found)
    {
        lock (_gate)
        {
            _pending.Add(found);

            if (_pending.Count < 200
                && (DateTime.UtcNow - _lastFlush).TotalMilliseconds < FlushMilliseconds)
            {
                return;
            }
        }

        Flush(force: false);
    }

    private void Flush(bool force)
    {
        List<Found>? batch;

        lock (_gate)
        {
            if (_pending.Count == 0) return;
            if (!force
                && _pending.Count < 200
                && (DateTime.UtcNow - _lastFlush).TotalMilliseconds < FlushMilliseconds)
            {
                return;
            }

            batch = new List<Found>(_pending);
            _pending.Clear();
            _lastFlush = DateTime.UtcNow;
        }

        try { FoundBatch?.Invoke(batch); }
        catch
        {
            // 界面那边出问题不该把扫描带崩
        }
    }
}
