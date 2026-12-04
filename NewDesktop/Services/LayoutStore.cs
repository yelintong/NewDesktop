using System.Collections.ObjectModel;
using System.IO;
using NewDesktop.Models;
using NewDesktop.ViewModels;

namespace NewDesktop.Services;

/// <summary>
/// 布局文件位置与迁移：默认放 %LocalAppData%\NewDesktop\layout.json，
/// 首次启动时兼容旧的“桌面布局.json”。
/// </summary>
public sealed class LayoutStore
{
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NewDesktop", "layout.json");

    /// <summary>加载默认布局；返回 true 表示从旧位置迁移并已写入新位置。</summary>
    public bool LoadInto(
        ObservableCollection<BoxModel> boxes,
        ObservableCollection<IconModel> icons,
        MainViewModel owner,
        DesktopLayoutSettings settings)
    {
        var path = Resolve();
        if (path == null) return false;

        SaveLoadService.LoadLayout(path, boxes, icons, owner, settings, showErrors: false);

        if (string.Equals(path, DefaultPath, StringComparison.OrdinalIgnoreCase)) return false;

        try
        {
            SaveLoadService.SaveLayout(DefaultPath, boxes, icons, settings, showErrors: false);
            Log.Info($"布局已从旧位置迁移：{path} -> {DefaultPath}");
        }
        catch (Exception ex)
        {
            Log.Error("迁移布局失败", ex);
        }

        return true;
    }

    private static string? Resolve()
    {
        if (File.Exists(DefaultPath)) return DefaultPath;

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "桌面布局.json"),
            Path.Combine(Environment.CurrentDirectory, "桌面布局.json"),
        };

        return candidates.FirstOrDefault(File.Exists);
    }
}
