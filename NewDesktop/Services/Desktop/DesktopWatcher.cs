using System.IO;

namespace NewDesktop.Services;

public enum DesktopChangeKind
{
    Created,
    Deleted,
    Changed,
}

public readonly record struct DesktopChange(string Path, DesktopChangeKind Kind);

public readonly record struct DesktopRename(string OldPath, string NewPath);

/// <summary>一批合并后的桌面变更。</summary>
public sealed class DesktopBatch
{
    public DesktopBatch(IReadOnlyList<DesktopChange> changes, IReadOnlyList<DesktopRename> renames)
    {
        Changes = changes;
        Renames = renames;
    }

    public IReadOnlyList<DesktopChange> Changes { get; }
    public IReadOnlyList<DesktopRename> Renames { get; }
}

/// <summary>
/// 监听用户桌面 + 公共桌面。事件先进入待处理表，250ms 静默后合并成一批，
/// 避免一次大文件拷贝触发几十次全量对账。
/// </summary>
public sealed class DesktopWatcher : IDisposable
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(250);

    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, DesktopChangeKind> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DesktopRename> _renames = new();
    private readonly System.Threading.Timer _debounce;
    private readonly Action<DesktopBatch> _onBatch;
    private readonly Action _onOverflow;
    private bool _disposed;

    public DesktopWatcher(Action<DesktopBatch> onBatch, Action onOverflow)
    {
        _onBatch = onBatch;
        _onOverflow = onOverflow;
        _debounce = new System.Threading.Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>实际挂上的 watcher 数量；为 0 说明目录不支持变更通知，调用方需要退化为轮询。</summary>
    public int WatcherCount => _watchers.Count;

    public void Start()
    {
        foreach (var root in DesktopPaths.GetRoots())
        {
            try
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName
                                   | NotifyFilters.DirectoryName
                                   | NotifyFilters.LastWrite
                                   | NotifyFilters.Size
                                   | NotifyFilters.CreationTime
                                   | NotifyFilters.Attributes,
                    InternalBufferSize = 64 * 1024,
                    EnableRaisingEvents = true,
                };

                watcher.Created += (_, e) => Enqueue(e.FullPath, DesktopChangeKind.Created);
                watcher.Deleted += (_, e) => Enqueue(e.FullPath, DesktopChangeKind.Deleted);
                watcher.Changed += (_, e) => Enqueue(e.FullPath, DesktopChangeKind.Changed);
                watcher.Renamed += (_, e) =>
                {
                    lock (_gate)
                    {
                        _renames.Add(new DesktopRename(e.OldFullPath, e.FullPath));
                    }
                    Debounce();
                };
                watcher.Error += (_, e) =>
                {
                    Log.Error($"桌面监听出错（{root}）", e.GetException());
                    _onOverflow();
                };

                _watchers.Add(watcher);
            }
            catch (Exception ex)
            {
                Log.Error($"无法监听桌面目录（{root}）", ex);
            }
        }
    }

    private void Enqueue(string path, DesktopChangeKind kind)
    {
        if (_disposed) return;
        if (DesktopPaths.IsIgnored(path)) return;

        lock (_gate)
        {
            if (_pending.TryGetValue(path, out var existing))
            {
                // 新建后马上收到 Changed：保留 Created，否则新图标会丢。
                if (existing == DesktopChangeKind.Created && kind == DesktopChangeKind.Changed) return;
            }

            _pending[path] = kind;
        }

        Debounce();
    }

    private void Debounce()
    {
        if (_disposed) return;
        try
        {
            _debounce.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // 退出过程中计时器已释放。
        }
    }

    private void Flush()
    {
        if (_disposed) return;

        List<DesktopChange> changes;
        List<DesktopRename> renames;

        lock (_gate)
        {
            if (_pending.Count == 0 && _renames.Count == 0) return;

            changes = _pending.Select(pair => new DesktopChange(pair.Key, pair.Value)).ToList();
            renames = _renames.ToList();
            _pending.Clear();
            _renames.Clear();
        }

        try
        {
            _onBatch(new DesktopBatch(changes, renames));
        }
        catch (Exception ex)
        {
            Log.Error("处理桌面变更失败", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
                // 忽略退出时的释放异常。
            }
        }

        _watchers.Clear();
        _debounce.Dispose();
    }
}
