using System.Windows;
using NewDesktop.Shell;
using NewDesktop.ViewModels;

namespace NewDesktop;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App
{
    /// <summary>
    /// 整个进程共用一个 ViewModel：资源管理器重启导致窗口重建时，
    /// 图标集合、缩略图缓存和文件监听都可以直接复用，不再全量重扫。
    /// </summary>
    public static MainViewModel ViewModel { get; } = new();

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        // 调试用：直接打开设置窗口
        if (e.Args.Contains("--settings"))
        {
            Dispatcher.BeginInvoke(new System.Action(() =>
            {
                if (MainWindow?.DataContext is MainViewModel vm)
                    new SettingsWindow(vm).Show();
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        try
        {
            ViewModel.FlushSave();
            ViewModel.Dispose();
        }
        catch
        {
            // 退出时保存/释放失败不阻塞资源管理器桌面恢复。
        }

        // 退出时把资源管理器自己的桌面图标层还回去，避免桌面一直空着
        DesktopAttacher.ShowNativeIconView(DesktopAttacher.FindDesktopView());
        base.OnExit(e);
    }
}
