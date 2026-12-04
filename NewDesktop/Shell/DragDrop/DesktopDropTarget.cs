using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using System.Windows.Media;
using NewDesktop.Services;
using NewDesktop.ViewModels;
using IDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace NewDesktop.Shell.DragDrop;

internal enum DropTargetKind
{
    None,
    Desktop,
    Folder,
    File,
    Box,
}

internal sealed class DropTargetInfo
{
    public DropTargetKind Kind { get; init; }
    public IconModel? Icon { get; init; }
    public BoxModel? Box { get; init; }
    public string Name { get; init; } = string.Empty;
    public string FolderPath { get; init; } = string.Empty;
    public bool IsValid => Kind is DropTargetKind.Desktop or DropTargetKind.Folder or DropTargetKind.Box;
}

/// <summary>
/// 桌面窗口的原生 OLE 投放目标。
/// 拖影、提示条、光标全部交给 IDropTargetHelper + DropDescription，
/// 落点/文件操作在这里完成。
/// </summary>
[ComVisible(true)]
internal sealed class DesktopDropTarget : Ole32.IDropTarget
{
    private readonly IntPtr _hwnd;
    private readonly MainViewModel _vm;
    private readonly Window _window;
    private readonly Ole32.IDropTargetHelper? _helper;
    private readonly DragVisualWindow? _visual;

    private IDataObject? _data;
    private uint _allowed = Ole32.DROPEFFECT_COPY | Ole32.DROPEFFECT_MOVE | Ole32.DROPEFFECT_LINK;
    private IconModel? _highlight;
    private string _descriptionKey = string.Empty;
    private string? _hint;
    private DragPreview? _foreignPreview;

    public DesktopDropTarget(IntPtr hwnd, MainViewModel vm, Window window)
    {
        _hwnd = hwnd;
        _vm = vm;
        _window = window;

        try
        {
            _helper = (Ole32.IDropTargetHelper)new Ole32.DragDropHelper();
        }
        catch
        {
            // Windows 11 26200 起 shell32 不再暴露这个接口，退回自绘拖影。
            _helper = null;
            _visual = new DragVisualWindow(window);
        }
    }

    public bool HasNativeHelper => _helper != null;

    public void Dispose()
    {
        _visual?.Close();
    }

    public int DragEnter(IDataObject dataObject, uint keyState, Ole32.POINTL pt, ref uint effect)
    {
        _data = dataObject;
        _foreignPreview = null;
        _descriptionKey = string.Empty;
        _allowed = effect == 0
            ? Ole32.DROPEFFECT_COPY | Ole32.DROPEFFECT_MOVE | Ole32.DROPEFFECT_LINK
            : effect;

        var info = Resolve(pt);
        var current = ComputeEffect(info, keyState);
        UpdateDescription(info, current);
        UpdateHighlight(info);

        if (_helper != null)
        {
            var screen = new Ole32.POINT(pt.x, pt.y);
            _helper.DragEnter(_hwnd, dataObject, ref screen, current);
        }
        else
        {
            ShowCustomVisual(pt, current);
        }

        effect = current;
        return Ole32.S_OK;
    }

    public int DragOver(uint keyState, Ole32.POINTL pt, ref uint effect)
    {
        var info = Resolve(pt);
        var current = ComputeEffect(info, keyState);
        UpdateDescription(info, current);
        UpdateHighlight(info);

        if (_helper != null)
        {
            var screen = new Ole32.POINT(pt.x, pt.y);
            _helper.DragOver(ref screen, current);
        }
        else
        {
            ShowCustomVisual(pt, current);
        }

        effect = current;
        return Ole32.S_OK;
    }

    public int DragLeave()
    {
        ClearDescription();
        UpdateHighlight(new DropTargetInfo { Kind = DropTargetKind.None });
        _helper?.DragLeave();
        _visual?.HideVisual();
        _hint = null;
        _data = null;
        return Ole32.S_OK;
    }

    public int Drop(IDataObject dataObject, uint keyState, Ole32.POINTL pt, ref uint effect)
    {
        var info = Resolve(pt);
        var current = ComputeEffect(info, keyState);
        if (current == Ole32.DROPEFFECT_NONE)
        {
            ClearDescription();
            UpdateHighlight(new DropTargetInfo { Kind = DropTargetKind.None });
            _helper?.DragLeave();
            _visual?.HideVisual();
            _hint = null;
            _data = null;
            effect = Ole32.DROPEFFECT_NONE;
            return Ole32.S_OK;
        }

        var screen = new Ole32.POINT(pt.x, pt.y);
        _helper?.Drop(dataObject, ref screen, current);
        _visual?.HideVisual();

        try
        {
            PerformDrop(info, current, ToClient(pt));
        }
        catch (Exception ex)
        {
            Log.Error("拖放落点处理失败", ex);
        }
        finally
        {
            ClearDescription();
            UpdateHighlight(new DropTargetInfo { Kind = DropTargetKind.None });
            _visual?.HideVisual();
            _hint = null;
            _data = null;
        }

        effect = current;
        return Ole32.S_OK;
    }

    // ------------------------------------------------------------------
    // 目标解析
    // ------------------------------------------------------------------

    private DropTargetInfo Resolve(Ole32.POINTL pt)
    {
        var point = ToClient(pt);

        // 盒子浮在图标上方，先判盒子内容区。
        for (var i = _vm.Entities.Count - 1; i >= 0; i--)
        {
            var box = _vm.Entities[i];
            var height = box.Height1 > 0 ? box.Height1 : box.Height;
            if (height <= box.HeadHeight) continue;

            var left = box.X;
            var top = box.Y + box.HeadHeight;
            var right = box.X + box.Width;
            var bottom = box.Y + height;

            if (point.X >= left && point.X <= right && point.Y >= top && point.Y <= bottom)
            {
                return new DropTargetInfo { Kind = DropTargetKind.Box, Box = box, Name = box.Name };
            }
        }

        for (var i = _vm.Icons.Count - 1; i >= 0; i--)
        {
            var icon = _vm.Icons[i];

            // 命中的是图标图形本身，不是整个网格单元格；否则满屏文件夹会把空白处都吃掉。
            var size = icon.IconVisualSize > 0
                ? icon.IconVisualSize
                : Math.Min(icon.CellWidth, icon.CellHeight) * 0.5;
            var left = icon.X + (icon.CellWidth - size) / 2;
            var top = icon.Y + (icon.IconVisualSize > 0 ? icon.IconVisualTop : 0);
            var rect = new Rect(left, top, Math.Max(1, size), Math.Max(1, size));
            if (!rect.Contains(point)) continue;

            if (DragSession.Current?.Icons.Contains(icon) == true)
            {
                return new DropTargetInfo { Kind = DropTargetKind.None };
            }

            // 桌面内部拖动只挪图标位置，绝不搬文件：
            // 落到文件夹图标上也按空白桌面处理，避免把图标塞进别的文件夹里。
            if (DragSession.Current != null)
            {
                return new DropTargetInfo { Kind = DropTargetKind.Desktop, Name = "桌面" };
            }

            if (IsFolder(icon.Path, out var folder))
            {
                return new DropTargetInfo
                {
                    Kind = DropTargetKind.Folder,
                    Icon = icon,
                    FolderPath = folder,
                    Name = icon.Name,
                };
            }

            // 文件图标不是投放目标：落到它身上等同落到桌面空白处（和资源管理器一致，
            // 同一个桌面文件夹内不会真的移动文件，只挪图标位置）。
            return new DropTargetInfo { Kind = DropTargetKind.Desktop, Name = "桌面" };
        }

        return new DropTargetInfo { Kind = DropTargetKind.Desktop, Name = "桌面" };
    }

    private uint ComputeEffect(DropTargetInfo info, uint keyState)
    {
        if (!info.IsValid) return Ole32.DROPEFFECT_NONE;

        var ctrl = (keyState & Ole32.MK_CONTROL) != 0;
        var shift = (keyState & Ole32.MK_SHIFT) != 0;

        var wanted = ctrl && shift
            ? Ole32.DROPEFFECT_LINK
            : ctrl
                ? Ole32.DROPEFFECT_COPY
                : Ole32.DROPEFFECT_MOVE;

        if ((_allowed & wanted) != 0) return wanted;

        if ((_allowed & Ole32.DROPEFFECT_MOVE) != 0) return Ole32.DROPEFFECT_MOVE;
        if ((_allowed & Ole32.DROPEFFECT_COPY) != 0) return Ole32.DROPEFFECT_COPY;
        if ((_allowed & Ole32.DROPEFFECT_LINK) != 0) return Ole32.DROPEFFECT_LINK;
        return Ole32.DROPEFFECT_NONE;
    }

    private static bool IsFolder(string path, out string folder)
    {
        folder = path;
        if (string.IsNullOrWhiteSpace(path)) return false;

        try
        {
            if (Directory.Exists(path))
            {
                folder = path;
                return true;
            }

            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                var target = ShellShortcut.Resolve(path);
                if (!string.IsNullOrEmpty(target) && Directory.Exists(target))
                {
                    folder = target;
                    return true;
                }
            }
        }
        catch
        {
            // 路径不可访问按普通文件处理。
        }

        return false;
    }

    // ------------------------------------------------------------------
    // 提示条
    // ------------------------------------------------------------------

    private void UpdateDescription(DropTargetInfo info, uint effect)
    {
        if (_data == null) return;

        var (type, message, insert, hint) = Describe(info, effect);
        _hint = hint;

        var key = $"{(int)type}|{message}|{insert}";
        if (key == _descriptionKey) return;
        _descriptionKey = key;

        var description = new Ole32.DROPDESCRIPTION
        {
            type = type,
            szMessage = message,
            szInsert = insert,
        };

        var format = new FORMATETC
        {
            cfFormat = DesktopDataObject.FormatDropDescription,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED.TYMED_HGLOBAL,
        };

        var medium = CreateDescriptionMedium(description);
        try
        {
            _data.SetData(ref format, ref medium, true);
        }
        catch
        {
            Ole32.ReleaseStgMedium(ref medium);
        }
    }

    private (Ole32.DROPIMAGETYPE Type, string Message, string Insert, string? Hint) Describe(
        DropTargetInfo info,
        uint effect)
    {
        if (!info.IsValid || effect == Ole32.DROPEFFECT_NONE || string.IsNullOrEmpty(info.Name))
            return (Ole32.DROPIMAGETYPE.NONE, string.Empty, string.Empty, null);

        // 桌面内部拖动（同一个桌面文件夹）不显示“移动到 桌面”，和原生一致。
        if (info.Kind == DropTargetKind.Desktop && DragSession.Current != null)
            return (Ole32.DROPIMAGETYPE.NONE, string.Empty, string.Empty, null);

        var type = effect switch
        {
            Ole32.DROPEFFECT_COPY => Ole32.DROPIMAGETYPE.COPY,
            Ole32.DROPEFFECT_LINK => Ole32.DROPIMAGETYPE.LINK,
            _ => Ole32.DROPIMAGETYPE.MOVE,
        };

        var message = type switch
        {
            Ole32.DROPIMAGETYPE.COPY => "复制到 %1",
            Ole32.DROPIMAGETYPE.LINK => "在 %1 创建链接",
            _ => "移动到 %1",
        };

        var hint = type switch
        {
            Ole32.DROPIMAGETYPE.COPY => $"复制到 {info.Name}",
            Ole32.DROPIMAGETYPE.LINK => $"在 {info.Name} 创建链接",
            _ => $"移动到 {info.Name}",
        };

        return (type, message, info.Name, hint);
    }

    private void ShowCustomVisual(Ole32.POINTL pt, uint effect)
    {
        if (_visual == null) return;

        var preview = DragSession.Current?.Preview;
        if (preview == null)
        {
            preview = _foreignPreview ??= DragPreviewBuilder.BuildForPaths(GetPaths(_data), _window);
        }

        if (preview == null) return;

        try
        {
            _visual.ShowState(preview, _hint, effect, new Point(pt.x, pt.y));
        }
        catch (Exception ex)
        {
            Services.Log.Error("显示自绘拖影失败", ex);
        }
    }

    private void ClearDescription()
    {
        if (_data == null) return;
        _descriptionKey = string.Empty;
        var description = new Ole32.DROPDESCRIPTION
        {
            type = Ole32.DROPIMAGETYPE.NONE,
            szMessage = string.Empty,
            szInsert = string.Empty,
        };

        var format = new FORMATETC
        {
            cfFormat = DesktopDataObject.FormatDropDescription,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED.TYMED_HGLOBAL,
        };

        var medium = CreateDescriptionMedium(description);
        try
        {
            _data.SetData(ref format, ref medium, true);
        }
        catch
        {
            Ole32.ReleaseStgMedium(ref medium);
        }
    }

    private static STGMEDIUM CreateDescriptionMedium(Ole32.DROPDESCRIPTION description)
    {
        var size = Marshal.SizeOf<Ole32.DROPDESCRIPTION>();
        var handle = Ole32.AllocHGlobal(size);
        var ptr = Ole32.GlobalLock(handle);
        try { Marshal.StructureToPtr(description, ptr, false); }
        finally { Ole32.GlobalUnlock(handle); }
        return Ole32.CreateHGlobalMedium(handle);
    }

    private void UpdateHighlight(DropTargetInfo info)
    {
        var wanted = info.Kind == DropTargetKind.Folder ? info.Icon : null;
        if (ReferenceEquals(wanted, _highlight)) return;

        if (_highlight != null) _highlight.IsDropHighlighted = false;
        _highlight = wanted;
        if (_highlight != null) _highlight.IsDropHighlighted = true;
    }

    // ------------------------------------------------------------------
    // 落点执行
    // ------------------------------------------------------------------

    private void PerformDrop(DropTargetInfo info, uint effect, Point clientPoint)
    {
        var paths = GetPaths(_data);
        if (paths.Length == 0) return;

        switch (info.Kind)
        {
            case DropTargetKind.Folder:
                DropIntoFolder(info, effect, paths);
                break;

            case DropTargetKind.Box:
                DropIntoBox(info.Box!, effect, paths);
                break;

            case DropTargetKind.Desktop:
                DropOnDesktop(effect, clientPoint, paths);
                break;
        }
    }

    private void DropIntoFolder(DropTargetInfo info, uint effect, string[] paths)
    {
        var moved = new List<string>();
        foreach (var path in paths)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) continue;
            if (string.Equals(Path.GetDirectoryName(path), info.FolderPath, StringComparison.OrdinalIgnoreCase)) continue;

            var destination = DragDropFileOperations.Transfer(path, info.FolderPath, effect);
            if (destination != null && effect == Ole32.DROPEFFECT_MOVE)
            {
                moved.Add(path);
            }
        }

        if (moved.Count > 0) _vm.RemoveIconsByPaths(moved);

        if (DragSession.Current != null) DragSession.Current.HandledInternally = true;
        _vm.MarkDesktopChanged();
    }

    private void DropOnDesktop(uint effect, Point clientPoint, string[] paths)
    {
        if (DragSession.Current is { } session)
        {
            _vm.PlaceIcons(session, clientPoint);
            session.HandledInternally = true;
            return;
        }

        var root = DesktopPaths.GetRoots().FirstOrDefault();
        if (string.IsNullOrEmpty(root)) return;

        var added = new List<string>();
        foreach (var path in paths)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) continue;

            if (string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase))
            {
                added.Add(path);
                continue;
            }

            var destination = DragDropFileOperations.Transfer(path, root, effect);
            if (!string.IsNullOrEmpty(destination)) added.Add(destination);
        }

        _vm.AddDroppedPathsAt(added, clientPoint);
    }

    private void DropIntoBox(BoxModel box, uint effect, string[] paths)
    {
        if (DragSession.Current is { } session)
        {
            if (effect == Ole32.DROPEFFECT_COPY)
            {
                foreach (var icon in session.Icons) _vm.CopyIconToBox(box, icon);
            }
            else
            {
                foreach (var icon in session.Icons.ToArray()) _vm.MoveIconToBox(box, icon);
            }

            session.HandledInternally = true;
            _vm.MarkDesktopChanged();
            return;
        }

        _vm.AddPathsToBox(box, paths);
    }

    // ------------------------------------------------------------------
    // 数据与坐标
    // ------------------------------------------------------------------

    private Point ToClient(Ole32.POINTL pt)
    {
        var p = new Ole32.POINT(pt.x, pt.y);
        Ole32.ScreenToClient(_hwnd, ref p);
        var dpi = VisualTreeHelper.GetDpi(_window);
        return new Point(p.x / dpi.DpiScaleX, p.y / dpi.DpiScaleY);
    }

    private static string[] GetPaths(IDataObject? data)
    {
        if (data == null) return Array.Empty<string>();

        var format = new FORMATETC
        {
            cfFormat = DesktopDataObject.FormatFileDrop,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED.TYMED_HGLOBAL,
        };

        if (data.QueryGetData(ref format) != Ole32.S_OK) return Array.Empty<string>();

        data.GetData(ref format, out var medium);
        try
        {
            if (medium.unionmember == IntPtr.Zero) return Array.Empty<string>();

            var ptr = Ole32.GlobalLock(medium.unionmember);
            if (ptr == IntPtr.Zero) return Array.Empty<string>();

            try
            {
                var header = Marshal.PtrToStructure<Ole32.DROPFILES>(ptr);
                var cursor = IntPtr.Add(ptr, (int)header.pFiles);
                var list = new List<string>();

                while (true)
                {
                    var text = header.fWide != 0
                        ? Marshal.PtrToStringUni(cursor)
                        : Marshal.PtrToStringAnsi(cursor);

                    if (string.IsNullOrEmpty(text)) break;
                    list.Add(text);

                    cursor = IntPtr.Add(cursor, header.fWide != 0 ? (text.Length + 1) * 2 : text.Length + 1);
                }

                return list.ToArray();
            }
            finally
            {
                Ole32.GlobalUnlock(medium.unionmember);
            }
        }
        finally
        {
            Ole32.ReleaseStgMedium(ref medium);
        }
    }
}

/// <summary>文件 / 目录 / 快捷方式的落点操作，重名自动加序号。</summary>
internal static class DragDropFileOperations
{
    public static string? Transfer(string source, string targetDirectory, uint effect)
    {
        try
        {
            if (effect == Ole32.DROPEFFECT_LINK)
            {
                var shortcut = Path.Combine(
                    targetDirectory,
                    Path.GetFileNameWithoutExtension(source) + " - 快捷方式.lnk");

                shortcut = UniquePath(shortcut);
                ShellShortcut.Create(source, shortcut);
                return shortcut;
            }

            var destination = UniquePath(Path.Combine(targetDirectory, Path.GetFileName(source)));

            if (effect == Ole32.DROPEFFECT_COPY)
            {
                CopyPath(source, destination);
            }
            else
            {
                MovePath(source, destination);
            }

            return destination;
        }
        catch (Exception ex)
        {
            Log.Error($"拖放转移失败：{source} -> {targetDirectory}", ex);
            return null;
        }
    }

    public static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;

        var directory = Path.GetDirectoryName(path) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(directory, $"{name} ({i}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }

        return Path.Combine(directory, $"{name} ({Guid.NewGuid():N}){extension}");
    }

    private static void MovePath(string source, string destination)
    {
        if (Directory.Exists(source))
        {
            try
            {
                Directory.Move(source, destination);
            }
            catch (IOException)
            {
                CopyDirectory(source, destination);
                Directory.Delete(source, recursive: true);
            }

            return;
        }

        File.Move(source, destination);
    }

    private static void CopyPath(string source, string destination)
    {
        if (Directory.Exists(source))
        {
            CopyDirectory(source, destination);
            return;
        }

        File.Copy(source, destination);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}

/// <summary>创建 / 解析 .lnk。</summary>
internal static class ShellShortcut
{
    public static void Create(string targetPath, string shortcutPath)
    {
        var link = (IShellLinkW)new ShellLinkObject();
        link.SetPath(targetPath);
        link.SetWorkingDirectory(Path.GetDirectoryName(targetPath) ?? string.Empty);

        if (Directory.Exists(targetPath))
        {
            link.SetIconLocation(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "shell32.dll"), 3);
        }

        ((IPersistFile)link).Save(shortcutPath, true);
    }

    public static string? Resolve(string shortcutPath)
    {
        try
        {
            var link = (IShellLinkW)new ShellLinkObject();
            ((IPersistFile)link).Load(shortcutPath, 0);

            var buffer = new StringBuilder(1024);
            link.GetPath(buffer, buffer.Capacity, IntPtr.Zero, 0);
            return buffer.ToString();
        }
        catch
        {
            return null;
        }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkObject
    {
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}

