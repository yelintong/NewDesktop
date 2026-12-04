using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace NewDesktop.Shell.DragDrop;

/// <summary>
/// OLE 拖放需要的 Win32 结构、接口与入口。
/// 只做“搬运”，具体行为在 DesktopDragSource / DesktopDropTarget 里。
/// </summary>
internal static class Ole32
{
    public const uint MK_LBUTTON = 0x0001;
    public const uint MK_SHIFT = 0x0004;
    public const uint MK_CONTROL = 0x0008;

    public const uint DROPEFFECT_NONE = 0;
    public const uint DROPEFFECT_COPY = 1;
    public const uint DROPEFFECT_MOVE = 2;
    public const uint DROPEFFECT_LINK = 4;

    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_NOTIMPL = unchecked((int)0x80004001);
    public const int E_INVALIDARG = unchecked((int)0x80070057);
    public const int DV_E_FORMATETC = unchecked((int)0x80040064);
    public const int OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003);
    public const int DRAGDROP_S_DROP = 0x00040100;
    public const int DRAGDROP_S_CANCEL = 0x00040101;
    public const int DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;

    public const int DVASPECT_CONTENT = 1;
    public const int TYMED_HGLOBAL = 1;

    public const short CF_HDROP = 15;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int x;
        public int y;
        public POINT(int x, int y) { this.x = x; this.y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTL
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SHDRAGIMAGE
    {
        public SIZE sizeDragImage;
        public POINT ptOffset;
        public IntPtr hbmpDragImage;
        public uint crColorKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DROPFILES
    {
        public uint pFiles;
        public POINT pt;
        public int fNC;
        public int fWide;
    }

    public enum DROPIMAGETYPE
    {
        INVALID = -1,
        NONE = 0,
        COPY = 1,
        MOVE = 2,
        LINK = 3,
        LABEL = 4,
        WARNING = 5,
        NOIMAGE = 6,
    }

    /// <summary>CFSTR_DROPDESCRIPTION：目标写入，系统拖影窗口负责显示提示条。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DROPDESCRIPTION
    {
        public DROPIMAGETYPE type;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szMessage;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szInsert;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public int bmiColors;
    }

    [ComImport]
    [Guid("00000121-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDropSource
    {
        [PreserveSig]
        int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool fEscapePressed, uint grfKeyState);

        [PreserveSig]
        int GiveFeedback(uint dwEffect);
    }

    [ComImport]
    [Guid("00000122-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDropTarget
    {
        [PreserveSig]
        int DragEnter(
            [MarshalAs(UnmanagedType.Interface)] IDataObject pDataObj,
            uint grfKeyState,
            POINTL pt,
            ref uint pdwEffect);

        [PreserveSig]
        int DragOver(uint grfKeyState, POINTL pt, ref uint pdwEffect);

        [PreserveSig]
        int DragLeave();

        [PreserveSig]
        int Drop(
            [MarshalAs(UnmanagedType.Interface)] IDataObject pDataObj,
            uint grfKeyState,
            POINTL pt,
            ref uint pdwEffect);
    }

    [ComImport]
    [Guid("00000127-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDropTargetHelper
    {
        [PreserveSig]
        int DragEnter(
            IntPtr hwndTarget,
            [MarshalAs(UnmanagedType.Interface)] IDataObject dataObject,
            ref POINT ptScreen,
            uint dwEffect);

        [PreserveSig]
        int DragOver(ref POINT ptScreen, uint dwEffect);

        [PreserveSig]
        int DragLeave();

        [PreserveSig]
        int Drop(
            [MarshalAs(UnmanagedType.Interface)] IDataObject dataObject,
            ref POINT ptScreen,
            uint dwEffect);

        [PreserveSig]
        int Show([MarshalAs(UnmanagedType.Bool)] bool fShow);
    }

    [ComImport]
    [Guid("DE5BF786-477A-11D2-8398-00C04FD918D0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDragSourceHelper
    {
        [PreserveSig]
        int InitializeFromBitmap(
            ref SHDRAGIMAGE pshdi,
            [MarshalAs(UnmanagedType.Interface)] IDataObject pDataObject);

        [PreserveSig]
        int InitializeFromWindow(
            IntPtr hwnd,
            ref POINT ppt,
            [MarshalAs(UnmanagedType.Interface)] IDataObject pDataObject);
    }

    [ComImport]
    [Guid("4657278A-411B-11d2-839A-00C04FD918D0")]
    [ClassInterface(ClassInterfaceType.None)]
    public class DragDropHelper
    {
    }

    [DllImport("ole32.dll")]
    public static extern int OleInitialize(IntPtr pvReserved);

    [DllImport("ole32.dll", EntryPoint = "DoDragDrop")]
    public static extern int OleDoDragDrop(
        [MarshalAs(UnmanagedType.Interface)] IDataObject pDataObj,
        [MarshalAs(UnmanagedType.Interface)] IDropSource pDropSource,
        uint dwOKEffects,
        out uint pdwEffect);

    [DllImport("ole32.dll")]
    public static extern int RegisterDragDrop(
        IntPtr hwnd,
        [MarshalAs(UnmanagedType.Interface)] IDropTarget pDropTarget);

    [DllImport("ole32.dll")]
    public static extern int RevokeDragDrop(IntPtr hwnd);

    [DllImport("ole32.dll")]
    public static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("user32.dll")]
    public static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BITMAPINFO pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool DeleteObject(IntPtr hObject);

    public const uint GMEM_MOVEABLE = 0x0002;
    public const uint GMEM_ZEROINIT = 0x0040;

    public static IntPtr AllocHGlobal(int bytes)
    {
        var handle = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (UIntPtr)(uint)bytes);
        if (handle == IntPtr.Zero) throw new OutOfMemoryException("GlobalAlloc failed");
        return handle;
    }

    public static STGMEDIUM CreateHGlobalMedium(IntPtr hGlobal)
    {
        return new STGMEDIUM
        {
            tymed = (TYMED)TYMED_HGLOBAL,
            unionmember = hGlobal,
            pUnkForRelease = IntPtr.Zero,
        };
    }

    public static byte[] CopyFromHGlobal(IntPtr hGlobal, int bytes)
    {
        var ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero) return Array.Empty<byte>();
        try
        {
            var buffer = new byte[bytes];
            Marshal.Copy(ptr, buffer, 0, bytes);
            return buffer;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    public static IntPtr CreateHBitmap(int width, int height, byte[] bgraPixels)
    {
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // 负数 = 自上而下
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            },
        };

        var hbmp = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out var bits, IntPtr.Zero, 0);
        if (hbmp == IntPtr.Zero) return IntPtr.Zero;

        try
        {
            var expected = width * height * 4;
            var count = Math.Min(expected, bgraPixels.Length);
            Marshal.Copy(bgraPixels, 0, bits, count);
            return hbmp;
        }
        catch
        {
            DeleteObject(hbmp);
            return IntPtr.Zero;
        }
    }
}

/// <summary>参与拖动的桌面图标快照。拖影、落点、源移除都从这里取。</summary>
internal sealed class DragSession
{
    public static DragSession? Current { get; private set; }

    public required IReadOnlyList<NewDesktop.ViewModels.IconModel> Icons { get; init; }
    public required NewDesktop.ViewModels.IconModel Primary { get; init; }

    /// <summary>按下点相对主图标左上角的偏移（DIP）</summary>
    public required System.Windows.Point GrabOffset { get; init; }

    /// <summary>拖动开始时的屏幕点（物理像素）</summary>
    public required System.Windows.Point ScreenStart { get; init; }

    /// <summary>目标窗口是否已自行处理落点（内部移动）</summary>
    public bool HandledInternally { get; set; }

    /// <summary>拖动开始时抓取的静态预览（自绘拖影用）</summary>
    public DragPreview? Preview { get; init; }

    public static DragSession Begin(DragSession session)
    {
        Current = session;
        return session;
    }

    public static void End()
    {
        Current = null;
    }
}
