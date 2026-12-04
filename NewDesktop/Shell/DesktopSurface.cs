using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using NewDesktop.Shell.Interop;

namespace NewDesktop.Shell;

/// <summary>
/// 维护“桌面层”窗口的存活状态。
/// 资源管理器在切换图标大小、自动排列、对齐网格、显示桌面图标等操作时，
/// 会重建或重新显示自己的 SysListView32，并把它插到 DefView 子窗口最前面，
/// 导致我们挂在 DefView 下的窗口被盖住（看起来就是退回原生桌面）。
/// 这里用一个轻量定时器持续看护：重新隐藏原生图标层、把我们压回最上层、
/// 窗口被销毁（资源管理器重启）时重建窗口。
/// </summary>
public static class DesktopSurface
{
    private static Window? _window;
    private static IntPtr _hwnd;
    private static DispatcherTimer? _timer;
    private static DateTime _lastRebuild = DateTime.MinValue;
    private static bool _rebuilding;
    private static int _lastWidth;
    private static int _lastHeight;

    /// <summary>桌面可用区域（DefView 客户区）尺寸变化时触发，用于重排图标。</summary>
    public static event Action? MetricsChanged;

    public static IntPtr Handle => _hwnd;

    /// <summary>是否正在重建窗口（此时旧窗口关闭不应退出进程）</summary>
    public static bool IsRebuilding => _rebuilding;

    public static void Start(Window window)
    {
        _window = window;
        _hwnd = new WindowInteropHelper(window).EnsureHandle();
        ReattachNow();
        EnsureTimer();
    }

    public static void Stop(Window window)
    {
        if (!ReferenceEquals(_window, window)) return;
        _timer?.Stop();
        DesktopAttacher.ShowNativeIconView(DesktopAttacher.FindDesktopView());
        _hwnd = IntPtr.Zero;
        _window = null;
    }

    private static void EnsureTimer()
    {
        if (_timer != null)
        {
            if (!_timer.IsEnabled) _timer.Start();
            return;
        }

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _timer.Tick += (_, _) => Guard();
        _timer.Start();
    }

    private static void ReattachNow()
    {
        IntPtr defView = DesktopAttacher.FindDesktopView();
        if (defView == IntPtr.Zero || _hwnd == IntPtr.Zero) return;
        DesktopAttacher.HideNativeIconView(defView);
        DesktopAttacher.AttachHandle(_hwnd, defView);
        TrackSize(defView);
    }

    private static void Guard()
    {
        if (_rebuilding || Application.Current == null) return;

        IntPtr defView = DesktopAttacher.FindDesktopView();
        if (defView == IntPtr.Zero) return; // 资源管理器正在重启，下一拍再看

        if (_hwnd == IntPtr.Zero || !User32.IsWindow(_hwnd))
        {
            RebuildWindow();
            return;
        }

        if (!DesktopAttacher.IsAttached(_hwnd, defView))
        {
            DesktopAttacher.HideNativeIconView(defView);
            DesktopAttacher.AttachHandle(_hwnd, defView);
            TrackSize(defView);
            return;
        }

        DesktopAttacher.HideNativeIconView(defView);
        DesktopAttacher.EnsureFront(_hwnd, defView);
        DesktopAttacher.FitToParent(_hwnd, defView);
        TrackSize(defView);
    }

    private static void TrackSize(IntPtr defView)
    {
        if (!User32.GetClientRect(defView, out User32.RECT rect)) return;
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width == _lastWidth && height == _lastHeight) return;

        bool first = _lastWidth == 0 || _lastHeight == 0;
        _lastWidth = width;
        _lastHeight = height;
        if (!first) MetricsChanged?.Invoke();
    }

    private static void RebuildWindow()
    {
        if ((DateTime.UtcNow - _lastRebuild).TotalSeconds < 1.5) return;
        _lastRebuild = DateTime.UtcNow;
        _rebuilding = true;

        var app = Application.Current;
        if (app == null) { _rebuilding = false; return; }

        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                var old = _window;
                _window = null;
                _hwnd = IntPtr.Zero;
                try { old?.Close(); } catch { /* 句柄已失效时 WPF 关闭可能抛异常 */ }

                var window = new MainWindow();
                window.Show();
            }
            catch
            {
                // 重建失败不阻塞后续看护，下一拍继续尝试
            }
            finally
            {
                _rebuilding = false;
            }
        }), DispatcherPriority.Normal);
    }
}
