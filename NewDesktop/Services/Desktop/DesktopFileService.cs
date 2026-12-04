using System.IO;

namespace NewDesktop.Services;

/// <summary>
/// 把 watcher 的原始事件收成批次，并提供“漏事件兜底”的周期性全量对账。
/// </summary>
public sealed class DesktopFileService : IDisposable
{
    private readonly DesktopWatcher _watcher;
    private System.Threading.Timer? _safetyTimer;
    private bool _disposed;

    public DesktopFileService()
    {
        _watcher = new DesktopWatcher(
            batch => BatchReady?.Invoke(batch),
            () => RescanRequired?.Invoke());
    }

    public event Action<DesktopBatch>? BatchReady;

    /// <summary>需要做一次全量快照对账（watcher 溢出、目录不支持监听、周期性兜底）。</summary>
    public event Action? RescanRequired;

    public void Start()
    {
        _watcher.Start();

        // watcher 不可用（网络盘/虚拟盘）时退化为 3 秒轮询；正常情况 60 秒兜底一次。
        var interval = _watcher.WatcherCount == 0
            ? TimeSpan.FromSeconds(3)
            : TimeSpan.FromSeconds(60);

        _safetyTimer = new System.Threading.Timer(
            _ => RescanRequired?.Invoke(), null, interval, interval);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _safetyTimer?.Dispose();
        _watcher.Dispose();
    }
}
