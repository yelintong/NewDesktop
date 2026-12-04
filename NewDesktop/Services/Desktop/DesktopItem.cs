using System.IO;

namespace NewDesktop.Services;

/// <summary>
/// 桌面上的一个真实文件/文件夹（只包含图标需要的字段）。
/// </summary>
public sealed record DesktopItem(
    string Path,
    string Name,
    bool IsDirectory,
    long Size,
    DateTime LastWriteUtc,
    string? FileId,
    FileAttributes Attributes,
    bool Exists)
{
    /// <summary>用于判断内容是否变化的轻量标记（修改时间 + 大小）。</summary>
    public string Stamp => $"{LastWriteUtc.Ticks}:{Size}";

    /// <summary>按路径读取当前状态；路径不存在时返回 Exists = false。</summary>
    public static DesktopItem From(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (file.Exists)
            {
                return new DesktopItem(file.FullName, file.Name, false, file.Length,
                    file.LastWriteTimeUtc, NativeFileId.TryGet(file.FullName), file.Attributes, true);
            }

            var dir = new DirectoryInfo(path);
            if (dir.Exists)
            {
                return new DesktopItem(dir.FullName, dir.Name, true, 0,
                    dir.LastWriteTimeUtc, NativeFileId.TryGet(dir.FullName), dir.Attributes, true);
            }
        }
        catch
        {
            // 路径被占用/无权限时按“不存在”处理，调用方会走移除分支。
        }

        return new DesktopItem(path, System.IO.Path.GetFileName(path), false, 0,
            DateTime.MinValue, null, 0, false);
    }
}
