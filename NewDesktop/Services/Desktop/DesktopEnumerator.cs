using System.IO;

namespace NewDesktop.Services;

/// <summary>
/// 桌面目录快照。枚举只做一次目录遍历，属性随枚举返回；
/// FileId 只用于识别重命名，读不到（非 NTFS/无权限）时降级为 null。
/// </summary>
public static class DesktopEnumerator
{
    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    public static List<DesktopItem> Enumerate(CancellationToken cancellationToken = default)
    {
        var map = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in DesktopPaths.GetRoots())
        {
            DirectoryInfo directory;
            try
            {
                directory = new DirectoryInfo(root);
                if (!directory.Exists) continue;
            }
            catch
            {
                continue;
            }

            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = directory.EnumerateFileSystemInfos("*", Options);
            }
            catch
            {
                continue;
            }

            foreach (var info in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (DesktopPaths.IsIgnoredName(info.Name)) continue;
                    if (!DesktopPaths.IsVisible(info.Attributes)) continue;

                    var path = info.FullName;
                    if (map.ContainsKey(path)) continue; // 用户桌面优先于公共桌面

                    map[path] = new DesktopItem(
                        path,
                        info.Name,
                        info is DirectoryInfo,
                        (info as FileInfo)?.Length ?? 0,
                        info.LastWriteTimeUtc,
                        NativeFileId.TryGet(path),
                        info.Attributes,
                        true);
                }
                catch
                {
                    // 单个项在枚举过程中被删除/无权限：跳过，不影响整批。
                }
            }
        }

        var items = map.Values.ToList();
        items.Sort(Compare);
        return items;
    }

    private static int Compare(DesktopItem a, DesktopItem b)
    {
        if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
        return NaturalComparer.Instance.Compare(a.Name, b.Name);
    }
}
