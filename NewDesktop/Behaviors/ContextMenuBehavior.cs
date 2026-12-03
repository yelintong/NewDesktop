using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Xaml.Behaviors;
using NewDesktop.Shell;
using NewDesktop.ViewModels;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;

namespace NewDesktop.Behaviors;

public class ContextMenuBehavior : Behavior<ListView>
{
    protected override void OnAttached()
    {
        base.OnAttached();
        AssociatedObject.MouseRightButtonUp += OnRightClick;
    }

    protected override void OnDetaching()
    {
        base.OnDetaching();
        AssociatedObject.MouseRightButtonUp -= OnRightClick;
    }

    private async void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        // 获取点击位置相对于AssociatedObject的坐标
        var position = e.GetPosition(AssociatedObject);
    
        // 使用HitTest找到被点击的元素
        var hitResult = VisualTreeHelper.HitTest(AssociatedObject, position);
        if (hitResult == null) return;

        // 查找被点击的ListBoxItem（项容器）
        DependencyObject hitObject = hitResult.VisualHit;
        while (hitObject != null && !(hitObject is ListBoxItem))
        {
            hitObject = VisualTreeHelper.GetParent(hitObject);
        }
        
        if (hitObject == null) return; // 未点击在项上

        // 获取对应的数据项
        var itemContainer = (ListBoxItem)hitObject;
        var dataItem = AssociatedObject.ItemContainerGenerator.ItemFromContainer(itemContainer);
    
        // 右键即选中（和资源管理器一致）
        if (!AssociatedObject.SelectedItems.Contains(dataItem))
        {
            AssociatedObject.SelectedItems.Clear();
            AssociatedObject.SelectedItems.Add(dataItem);
        }

        // 筛选有效路径（原有逻辑）
        var items = AssociatedObject.SelectedItems
            .Cast<IconModel>()
            .Where(icon => !string.IsNullOrEmpty(icon.Path) && (File.Exists(icon.Path) || Directory.Exists(icon.Path)))
            .Select(i => i.Path)
            .ToArray();
        if (items.Length == 0) return;

        var clicked = dataItem as IconModel;
        if (clicked == null || string.IsNullOrEmpty(clicked.Path)) return;

        // 先标记已处理，避免 WPF 自己再弹默认菜单
        e.Handled = true;

        var (x, y) = NativeMenuClient.CursorPosition();
        var mainWindow = Application.Current.MainWindow;
        var handle = new WindowInteropHelper(mainWindow).Handle;

        // 被点中的项放第一个，其余保持多选顺序
        var ordered = items
            .OrderBy(p => string.Equals(p, clicked.Path, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToArray();

        // 优先用 explorer 里的系统新菜单；失败时回退老的 IContextMenu3 菜单
        var result = await NativeMenuClient.ShowAsync(ordered, x, y, handle);
        if (!result.Opened)
        {
            DesktopAttacher.ShowContextMenu(items, new Point(x, y), handle);
        }
    }
}