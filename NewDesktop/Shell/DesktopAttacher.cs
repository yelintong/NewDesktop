using System.Text;
using System.Windows;
using System.Windows.Interop;
using static NewDesktop.Shell.Interop.User32;

namespace NewDesktop.Shell;

public static partial class DesktopAttacher
{
    public const int GwlStyle = -16;

    public const int WsChild = 0x40000000;
    public const int WsVisible = 0x10000000;
    public const int WsClipSiblings = 0x04000000;
    public const int WsClipChildren = 0x02000000;

    public const uint SwpShowwindow = 0x0040;
    public const uint SwpNozorder = 0x0004;
    public const uint SwpFramechanged = 0x0020;
    public const uint SwpNoactivate = 0x0010;
    public const uint SwpNomove = 0x0002;
    public const uint SwpNosize = 0x0001;

    private const int SwHide = 0;
    private const int SwShowNormal = 1;

    private const uint GwChild = 5;
    private const uint GwHwndNext = 2;

    /// <summary>
    /// 找到桌面图标层（SHELLDLL_DefView）。Progman 下没有时到各个 WorkerW 里找。
    /// 资源管理器重建桌面视图后句柄会变化，所以每次都要重新取。
    /// </summary>
    public static IntPtr FindDesktopView()
    {
        IntPtr progman = FindWindow("Progman", "Program Manager");
        IntPtr defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (defView != IntPtr.Zero) return defView;

        IntPtr found = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            IntPtr view = FindWindowEx(hWnd, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (view == IntPtr.Zero) return true;
            found = view;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>按 z 序列出 DefView 的直接子窗口（第一个在最上层）。</summary>
    public static List<IntPtr> EnumDirectChildren(IntPtr parent)
    {
        var children = new List<IntPtr>();
        IntPtr child = GetWindow(parent, GwChild);
        while (child != IntPtr.Zero)
        {
            children.Add(child);
            child = GetWindow(child, GwHwndNext);
        }
        return children;
    }

    /// <summary>找到资源管理器自己的图标列表（SysListView32）。</summary>
    public static IntPtr FindNativeIconView(IntPtr defView)
    {
        foreach (var child in EnumDirectChildren(defView))
        {
            var cls = new StringBuilder(64);
            GetClassName(child, cls, cls.Capacity);
            if (string.Equals(cls.ToString(), "SysListView32", StringComparison.OrdinalIgnoreCase))
                return child;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 资源管理器是否勾选了「自动排列图标」（桌面列表视图的 LVS_AUTOARRANGE）。
    /// 勾选时图标只能按格子自动补位，关掉才能自由拖动。
    /// </summary>
    public static bool IsAutoArrangeEnabled()
    {
        IntPtr defView = FindDesktopView();
        if (defView == IntPtr.Zero) return false;

        IntPtr iconView = FindNativeIconView(defView);
        if (iconView == IntPtr.Zero) return false;

        const int LvsAutoArrange = 0x0100;
        int style = GetWindowLong(iconView, GwlStyle);
        return (style & LvsAutoArrange) != 0;
    }

    /// <summary>
    /// 隐藏资源管理器自己的图标层，只保留 DefView 的背景与右键菜单。
    /// 变换图标大小、自动排列等会让资源管理器重新显示该窗口，所以需要反复调用。
    /// </summary>
    public static bool HideNativeIconView(IntPtr defView)
    {
        IntPtr iconView = FindNativeIconView(defView);
        if (iconView == IntPtr.Zero) return false;
        if (IsWindowVisible(iconView)) ShowWindow(iconView, SwHide);
        return true;
    }

    /// <summary>退出时把资源管理器的图标层还回去。</summary>
    public static void ShowNativeIconView(IntPtr defView)
    {
        if (defView == IntPtr.Zero) return;
        IntPtr iconView = FindNativeIconView(defView);
        if (iconView != IntPtr.Zero) ShowWindow(iconView, SwShowNormal);
    }

    /// <summary>把窗口挂到桌面视图下并铺满，返回窗口句柄。</summary>
    public static IntPtr AttachToDesktop(Window targetWindow)
    {
        IntPtr defView = FindDesktopView();
        if (defView == IntPtr.Zero) return IntPtr.Zero;

        IntPtr hWnd = new WindowInteropHelper(targetWindow).EnsureHandle();
        HideNativeIconView(defView);
        AttachHandle(hWnd, defView);
        return hWnd;
    }

    /// <summary>把已存在的窗口重新设为 DefView 的子窗口。</summary>
    public static void AttachHandle(IntPtr hWnd, IntPtr defView)
    {
        SetParent(hWnd, defView);
        SetWindowLong(hWnd, GwlStyle, WsChild | WsVisible | WsClipSiblings | WsClipChildren);
        FitToParent(hWnd, defView);
        EnsureFront(hWnd, defView);
    }

    /// <summary>让窗口铺满 DefView 客户区（不改变 z 序）。</summary>
    public static void FitToParent(IntPtr hWnd, IntPtr defView)
    {
        if (!GetClientRect(defView, out RECT rect)) return;
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return;

        // 尺寸没变就不要反复 SetWindowPos，避免每拍都触发一次重排/重绘
        if (GetWindowRect(hWnd, out RECT current) &&
            current.Right - current.Left == width &&
            current.Bottom - current.Top == height)
            return;

        SetWindowPos(hWnd, IntPtr.Zero, 0, 0, width, height,
            SwpShowwindow | SwpFramechanged | SwpNozorder | SwpNoactivate);
    }

    /// <summary>
    /// 保证窗口在 DefView 子窗口里处于最上层。
    /// 资源管理器重建 SysListView32 时会把它插到最前面，从盖住我们，这里把它压回去。
    /// </summary>
    public static void EnsureFront(IntPtr hWnd, IntPtr defView)
    {
        if (GetWindow(defView, GwChild) == hWnd) return;
        SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
            SwpNomove | SwpNosize | SwpNoactivate | SwpShowwindow);
    }

    public static bool IsAttached(IntPtr hWnd, IntPtr defView) => GetParent(hWnd) == defView;
}
