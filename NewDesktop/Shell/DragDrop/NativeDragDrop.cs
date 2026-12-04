using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using NewDesktop.Services;
using NewDesktop.ViewModels;

namespace NewDesktop.Shell.DragDrop;

internal readonly record struct DragResult(DragDropEffects Effect, bool HandledInternally);

/// <summary>
/// 原生拖放总入口：OLE 初始化、自定义拖放目标注册、拖动会话。
/// </summary>
internal static class NativeDragDrop
{
    private static bool _oleInitialized;
    private static readonly Dictionary<IntPtr, DesktopDropTarget> Targets = new();

    /// <summary>当前系统是否还提供 shell32 的原生拖影助手（Win11 26200 起为 false）。</summary>
    public static bool NativeDragImageAvailable { get; private set; }

    public static void EnsureOle()
    {
        if (_oleInitialized) return;
        try { Ole32.OleInitialize(IntPtr.Zero); }
        catch { /* 已经初始化过会返回 S_FALSE，不影响 */ }
        _oleInitialized = true;
    }

    public static void RegisterDropTarget(IntPtr hwnd, MainViewModel viewModel, Window window)
    {
        if (hwnd == IntPtr.Zero || Targets.ContainsKey(hwnd)) return;
        EnsureOle();

        // 防止 WPF 或上一次窗口残留的默认目标抢占。
        try { Ole32.RevokeDragDrop(hwnd); } catch { }

        var target = new DesktopDropTarget(hwnd, viewModel, window);
        var hr = Ole32.RegisterDragDrop(hwnd, target);
        if (hr == Ole32.S_OK)
        {
            Targets[hwnd] = target;
            NativeDragImageAvailable = target.HasNativeHelper;
        }

        Log.Info($"拖放目标注册：hwnd=0x{hwnd:X} hr=0x{hr:X8} native={target.HasNativeHelper}");
    }

    public static void UnregisterDropTarget(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero && Targets.Remove(hwnd, out var target))
        {
            try { target.Dispose(); } catch { }
            try { Ole32.RevokeDragDrop(hwnd); } catch { }
        }
    }

    /// <summary>拖动桌面/盒子里的图标。返回 OLE 最终效果。</summary>
    public static DragResult DoDragDrop(
        ListView listView,
        IReadOnlyList<IconModel> icons,
        IconModel primary,
        Point grabOffsetDip,
        Point screenPoint)
    {
        if (icons.Count == 0) return new DragResult(DragDropEffects.None, false);

        EnsureOle();
        var paths = icons
            .Select(i => i.Path)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (paths.Length == 0) return new DragResult(DragDropEffects.None, false);

        var data = new DesktopDataObject(paths, Ole32.DROPEFFECT_COPY | Ole32.DROPEFFECT_MOVE | Ole32.DROPEFFECT_LINK);

        // 抓的是哪一项，哪一项就放在拖影最上层（和资源管理器一致）。
        var previewIcons = icons[0] == primary
            ? icons
            : new[] { primary }.Concat(icons.Where(i => !ReferenceEquals(i, primary))).ToList();
        var preview = DragPreviewBuilder.BuildForIcons(previewIcons, listView, grabOffsetDip);

        var session = DragSession.Begin(new DragSession
        {
            Icons = icons,
            Primary = primary,
            GrabOffset = grabOffsetDip,
            ScreenStart = screenPoint,
            Preview = preview,
        });

        DragImageResult image = default;
        try
        {
            if (NativeDragImageAvailable)
            {
                image = DragImageBuilder.Build(icons, listView, grabOffsetDip);
                if (image.Bitmap != IntPtr.Zero)
                {
                    try
                    {
                        var helper = (Ole32.IDragSourceHelper)new Ole32.DragDropHelper();
                        var shdi = new Ole32.SHDRAGIMAGE
                        {
                            sizeDragImage = image.Size,
                            ptOffset = image.Offset,
                            hbmpDragImage = image.Bitmap,
                            crColorKey = 0xFFFFFFFF,
                        };
                        helper.InitializeFromBitmap(ref shdi, data);
                    }
                    catch
                    {
                        // 没有原生拖影也要能拖。
                    }
                }
            }

            var source = new DesktopDropSource();
            var hr = Ole32.OleDoDragDrop(
                data,
                source,
                Ole32.DROPEFFECT_COPY | Ole32.DROPEFFECT_MOVE | Ole32.DROPEFFECT_LINK,
                out var effect);

            var result = hr == Ole32.S_OK ? (DragDropEffects)effect : DragDropEffects.None;
            return new DragResult(result, session.HandledInternally);
        }
        finally
        {
            DragSession.End();
            if (image.Bitmap != IntPtr.Zero) Ole32.DeleteObject(image.Bitmap);
        }
    }

    [ComVisible(true)]
    private sealed class DesktopDropSource : Ole32.IDropSource
    {
        public int QueryContinueDrag(bool fEscapePressed, uint grfKeyState)
        {
            if (fEscapePressed) return Ole32.DRAGDROP_S_CANCEL;
            if ((grfKeyState & Ole32.MK_LBUTTON) == 0) return Ole32.DRAGDROP_S_DROP;
            return Ole32.S_OK;
        }

        public int GiveFeedback(uint dwEffect) => Ole32.DRAGDROP_S_USEDEFAULTCURSORS;
    }
}
