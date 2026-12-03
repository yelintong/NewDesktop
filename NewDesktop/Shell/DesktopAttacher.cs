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

    private const int SwHide = 0;

    public static void AttachToDesktop(Window targetWindow)
    {
        // 先找 Progman 下的 DefView；没有就找 WorkerW 里的
        IntPtr progman = FindWindow("Progman", "Program Manager");
        IntPtr defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);

        if (defView == IntPtr.Zero)
        {
            IntPtr workerW = IntPtr.Zero;
            EnumWindows((hWnd, _) =>
            {
                if (FindWindowEx(hWnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                {
                    workerW = hWnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            defView = FindWindowEx(workerW, IntPtr.Zero, "SHELLDLL_DefView", null);
        }

        if (defView == IntPtr.Zero) return;

        // 只隐藏原桌面的“图标显示层”，保留 DefView 的背景层和右键菜单层
        IntPtr iconView = FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
        if (iconView != IntPtr.Zero)
            ShowWindow(iconView, SwHide);

        IntPtr hWnd = new WindowInteropHelper(targetWindow).EnsureHandle();

        // 作为 DefView 的子窗口铺满客户区；不置顶，任务栏始终压在它上面
        SetParent(hWnd, defView);
        SetWindowLong(hWnd, GwlStyle,
            WsChild | WsVisible | WsClipSiblings | WsClipChildren);

        GetClientRect(defView, out RECT rect);
        SetWindowPos(hWnd, IntPtr.Zero,
            0, 0,
            rect.Right - rect.Left,
            rect.Bottom - rect.Top,
            SwpShowwindow | SwpFramechanged);
    }
}
