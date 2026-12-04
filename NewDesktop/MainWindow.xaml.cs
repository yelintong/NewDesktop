using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using NewDesktop.Shell;
using NewDesktop.Shell.DragDrop;
using NewDesktop.ViewModels;

namespace NewDesktop;

public partial class MainWindow
{
    private IntPtr _dropTargetHandle;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // 挂到桌面层，并交给 DesktopSurface 持续看护（资源管理器重建视图后会自动恢复）
        DesktopSurface.Start(this);
        DesktopSurface.MetricsChanged -= DesktopSurface_MetricsChanged;
        DesktopSurface.MetricsChanged += DesktopSurface_MetricsChanged;

        try
        {
            if (DataContext is MainViewModel vm)
            {
                // 原生 OLE 投放目标：拖影/提示条/效果/落点都由它统一处理。
                _dropTargetHandle = new WindowInteropHelper(this).Handle;
                NativeDragDrop.RegisterDropTarget(_dropTargetHandle, vm, this);

                // 先出缓存布局，再后台对账；窗口重建时这里会直接返回。
                await vm.InitializeAsync();

                // 预热原生菜单的隐藏视图，右键时不用等窗口创建
                NativeMenuClient.Preload(vm.Icons.Select(i => i.Path));
                vm.ApplyDesktopLayout();
            }
        }
        catch (Exception ex)
        {
            // async void 事件里的异常不能让它把进程带崩。
            Services.Log.Error("主窗口初始化失败", ex);
        }
    }

    private void MainWindow_Closed(object sender, EventArgs e)
    {
        NativeDragDrop.UnregisterDropTarget(_dropTargetHandle);

        DesktopSurface.MetricsChanged -= DesktopSurface_MetricsChanged;
        DesktopSurface.Stop(this);

        // 被看护逻辑重建时不能退出进程，其余情况（用户关闭）正常退出
        if (!DesktopSurface.IsRebuilding && Application.Current != null)
            Application.Current.Shutdown();
    }

    private void DesktopSurface_MetricsChanged()
    {
        if (DataContext is MainViewModel vm) vm.ApplyDesktopLayout();
    }

    /// <summary>网格模式下拖完图标后重新吸附回网格（自由摆放模式不受影响）。</summary>
    private void IconsView_PreviewMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is not MainViewModel vm || vm.Settings.IsFreeMode) return;

        Dispatcher.BeginInvoke(new Action(() => vm.ApplyDesktopLayout()),
            System.Windows.Threading.DispatcherPriority.Background);
    }
}