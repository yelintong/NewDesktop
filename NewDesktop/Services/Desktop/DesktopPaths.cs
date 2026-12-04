using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NewDesktop.Services;

/// <summary>
/// 桌面目录、过滤规则、显示名与 Explorer 同款排序。
/// </summary>
public static class DesktopPaths
{
    /// <summary>用户桌面 + 公共桌面；不检查目录当前是否可访问。</summary>
    public static IReadOnlyList<string> GetConfiguredRoots()
    {
        var roots = new List<string>(2);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        return roots;

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (roots.Any(existing => existing.Equals(path, StringComparison.OrdinalIgnoreCase))) return;
            roots.Add(path!);
        }
    }

    /// <summary>当前真实可访问的桌面根目录（网络盘未挂载时可能只剩公共桌面）。</summary>
    public static IReadOnlyList<string> GetRoots()
        => GetConfiguredRoots().Where(Directory.Exists).ToList();

    /// <summary>路径属于哪个桌面根目录；目录当前离线也返回配置路径。</summary>
    public static string? FindRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        foreach (var root in GetConfiguredRoots())
        {
            if (path.Equals(root, StringComparison.OrdinalIgnoreCase)) return root;

            var prefix = root.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
                         + System.IO.Path.DirectorySeparatorChar;
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return root;
        }

        return null;
    }

    /// <summary>路径是否位于某个桌面目录下（包括当前离线的桌面目录）。</summary>
    public static bool IsDesktopPath(string? path) => FindRoot(path) != null;

    /// <summary>Explorer 不显示的临时/配置文件。</summary>
    public static bool IsIgnoredName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return true;
        return name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("~$", StringComparison.Ordinal)
               || name.StartsWith("~WRL", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsIgnored(string path) => IsIgnoredName(System.IO.Path.GetFileName(path));

    /// <summary>隐藏/系统项按 Explorer 默认设置不显示。</summary>
    public static bool IsVisible(FileAttributes attributes)
        => (attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0;

    public static bool IsVisible(string path)
    {
        try
        {
            return IsVisible(File.GetAttributes(path));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>按“隐藏已知文件扩展名”设置生成显示名。</summary>
    public static string GetDisplayName(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        if (string.IsNullOrEmpty(name)) return name;
        if (!HideKnownExtensions) return name;

        var extension = System.IO.Path.GetExtension(name);
        if (string.IsNullOrEmpty(extension) || extension.Length >= name.Length) return name;
        return name[..^extension.Length];
    }

    private static readonly Lazy<bool> HideExtensions = new(() =>
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            var value = key?.GetValue("HideFileExt");
            return value == null || Convert.ToInt32(value) != 0;
        }
        catch
        {
            return true;
        }
    });

    private static bool HideKnownExtensions => HideExtensions.Value;
}

/// <summary>shlwapi!StrCmpLogicalW：Explorer 使用的自然排序（2 排在 10 前面）。</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        try
        {
            return StrCmpLogicalW(x ?? string.Empty, y ?? string.Empty);
        }
        catch
        {
            return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
        }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string psz1, string psz2);
}
