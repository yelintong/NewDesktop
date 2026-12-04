using NewDesktop.ViewModels;
using NewDesktop.Shell.DragDrop;
using NewDesktop.Views;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Documents;
using System.Windows.Shapes;

namespace NewDesktop.Behaviors;

/// <summary>
/// 提供ListView图标的拖放功能行为
/// 通过附加属性控制拖放功能的启用/禁用，并绑定拖放操作的处理命令
/// </summary>
public static class IconDragDropBehavior
{
    // private static IconModel[]? _selectedItems;

    private static bool _isBlankSpace;
    private static bool _isDragging;
    private static IconModel? _pressedIcon;
    
    #region IsEnabled 附加属性

    /// <summary>
    /// 控制是否启用拖放行为的附加属性
    /// 注册为附加属性，可应用于任何DependencyObject（通常用于ListView）
    /// </summary>
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(IconDragDropBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged) // 默认值false，属性变化回调
        );
    
    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    #endregion

    #region NewBox 附加属性

    /// <summary>
    /// 绑定拖放操作处理命令的附加属性
    /// 当拖放操作完成时，会执行此命令
    /// </summary>
    public static readonly DependencyProperty NewBoxProperty =
        DependencyProperty.RegisterAttached(
            "NewBox",
            typeof(ICommand),
            typeof(IconDragDropBehavior) // 无默认值，无属性变化回调
        );
    
    public static ICommand GetNewBox(DependencyObject obj) => (ICommand)obj.GetValue(NewBoxProperty);

    public static void SetNewBox(DependencyObject obj, ICommand value) => obj.SetValue(NewBoxProperty, value);

    #endregion
    
// region 内部使用的附加属性（仅限本行为类内部访问）

    /// <summary>
    /// 用于存储当前 ListView 关联的拖拽选择装饰器实例
    /// </summary>
    private static readonly DependencyProperty AdornerProperty =
        DependencyProperty.RegisterAttached(
            "Adorner",
            typeof(DragSelectAdorner),
            typeof(IconDragDropBehavior));

    /// <summary>
    /// 用于存储选择矩形（Rectangle）的引用
    /// </summary>
    private static readonly DependencyProperty SelectionRectProperty =
        DependencyProperty.RegisterAttached(
            "SelectionRect",
            typeof(Rectangle),
            typeof(IconDragDropBehavior));

    /// <summary>
    /// 记录拖拽操作的起始坐标点
    /// </summary>
    private static readonly DependencyProperty DragStartProperty =
        DependencyProperty.RegisterAttached(
            "DragStart",
            typeof(Point?),
            typeof(IconDragDropBehavior));

// endregion
    
    #region 事件处理

    /// <summary>
    /// IsEnabled属性变化回调方法
    /// </summary>
    /// <param name="d">目标对象（预期为ListView）</param>
    /// <param name="e">属性变化事件参数</param>
    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // 仅处理ListView控件
        if (d is not ListView listView) return;

        // 移除旧的订阅防止重复
        listView.Loaded -= OnListViewLoaded;
        listView.Unloaded -= OnListViewUnloaded;

        // 根据新值启用/禁用拖放功能
        if ((bool)e.NewValue)
        {
            // 订阅加载/卸载事件
            listView.Loaded += OnListViewLoaded;
            listView.Unloaded += OnListViewUnloaded;
            // 如果已经加载，立即初始化
            if (listView.IsLoaded)
            {
                InitializeBehavior(listView);
            }

            // 注册鼠标移动事件（用于启动拖拽操作）
            listView.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
            listView.PreviewMouseLeftButtonUp += OnPreviewMouseLeftButtonUp;
            listView.PreviewMouseMove += OnPreviewMouseMove;
            listView.MouseLeave += ListViewOnMouseLeave;

            // 拖放目标由 NativeDragDrop 在主窗口统一注册；WPF 不再注册自己的目标。
            listView.AllowDrop = false;
        }

        else
        {
            CleanupBehavior(listView);

            // 移除事件监听
            listView.PreviewMouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
            listView.PreviewMouseLeftButtonUp -= OnPreviewMouseLeftButtonUp;
            listView.PreviewMouseMove -= OnPreviewMouseMove;
            listView.MouseLeave -= ListViewOnMouseLeave;
            listView.AllowDrop = false;
        }
    }

    


    #region 核心方法

    // 初始化拖拽选择行为
    private static void InitializeBehavior(ListView listView)
    {
        // 创建半透明选择矩形
        var selectionRect = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromArgb(255, 0, 120, 215)),// Brushes.DodgerBlue, // 边框颜色
            StrokeThickness = 0.5, // 边框粗细
            Fill = new SolidColorBrush(Color.FromArgb(70, 0, 102, 204)), // 半透明填充
            Visibility = Visibility.Collapsed, // 初始隐藏
            IsHitTestVisible = false // 不阻挡鼠标事件
        };

        // 获取装饰层并添加自定义装饰器
        if (AdornerLayer.GetAdornerLayer(listView) is not {} adornerLayer) return;
        
        var adorner = new DragSelectAdorner(listView, selectionRect);
        adornerLayer.Add(adorner);

        // 存储引用供后续使用
        listView.SetValue(AdornerProperty, adorner);
        listView.SetValue(SelectionRectProperty, selectionRect);

    }

    // 清理行为相关资源
    private static void CleanupBehavior(ListView listView)
    {
        // 移除装饰器
        if (listView.GetValue(AdornerProperty) is DragSelectAdorner adorner)
        {
            var adornerLayer = AdornerLayer.GetAdornerLayer(listView);
            adornerLayer?.Remove(adorner);
            listView.ClearValue(AdornerProperty);
        }

        // 清除附加属性

        listView.ClearValue(DragStartProperty);
        listView.ClearValue(SelectionRectProperty);
    }

    #endregion


    // ListView加载完成时初始化行为
    private static void OnListViewLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ListView listView) InitializeBehavior(listView);
    }

    // ListView卸载时清理资源
    private static void OnListViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ListView listView) CleanupBehavior(listView);
    }


    private static void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // var listView = sender as ListView;
        // if (listView == null) return;
        if (sender is ListView listView && listView.GetValue(SelectionRectProperty) is Rectangle selectionRect)
        {
            // 记录鼠标按下位置
            var mouseDownPos = e.GetPosition(null);

            // 记录拖拽起始点（相对于装饰层）
            listView.SetValue(DragStartProperty, mouseDownPos);
            
            // 命中结果
            if (VisualTreeHelper.HitTest(listView, e.GetPosition(listView)) is not { } hitResult) return;
            var hitObject = hitResult.VisualHit;// 命中对象
            
            //     hitObject不为空    且  hitObject是不属于ListViewItem类型 就继续循环 查找命中对象父项
            while (hitObject != null && hitObject is not ListViewItem) hitObject = VisualTreeHelper.GetParent(hitObject);

            if (hitObject is ListViewItem listViewItem)// 点击的是列表项
            {
                _pressedIcon = listViewItem.DataContext as IconModel;
                _isDragging = true;
                _isBlankSpace = false;

                // ListView 的选择偶发没有落到按下项（合成鼠标/焦点切换时），这里兜底，
                // 保证“按下哪一项就拖哪一项”，不会出现按下了却拖不动。
                if (!listViewItem.IsSelected &&
                    (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
                {
                    listView.SelectedItems.Clear();
                    listViewItem.IsSelected = true;
                }

                // 点在“已选中的多选组”上时保留整组选择，直接拖动整组；
                // 其余情况交给 ListView 自己的选择逻辑（Ctrl/Shift/单选都正确）。
                var keepGroup = listViewItem.IsSelected
                                && listView.SelectedItems.Count > 1
                                && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0;

                if (keepGroup) e.Handled = true;
            }
            else// 点击的不是列表项
            {
                _pressedIcon = null;
                _isDragging = false;

                if (AdornerLayer.GetAdornerLayer(listView) is not { } adornerLayer) return;

                var dragStart = e.GetPosition(adornerLayer);
                listView.SetValue(DragStartProperty, dragStart);
                
                // 初始化选择矩形位置
                Canvas.SetLeft(selectionRect, dragStart.X);
                Canvas.SetTop(selectionRect, dragStart.Y);
                selectionRect.Width = 0;
                selectionRect.Height = 0;
                selectionRect.Visibility = Visibility.Visible;

                // 如果没有按住Ctrl/Shift键，清空原有选择
                if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0) listView.SelectedItems.Clear();
                
                _isBlankSpace = true;// 是空白区域
                e.Handled = true;
            }
        }
    }

    private static void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // _isBlankSpace = false;
        _isDragging = false;
        _pressedIcon = null;
        
        if (sender is not ListView listView) return;

        if (_isBlankSpace)
        {
            _isBlankSpace = false;
            
            if (listView.GetValue(SelectionRectProperty) is Rectangle selectionRect)
            {
                if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
                {
                    var newBoxCoordinates = new NewBoxData
                    {
                        Size = new Point(selectionRect.Height, selectionRect.Width),
                        Position = new Point(Canvas.GetLeft(selectionRect), Canvas.GetTop(selectionRect)),
                    };

                    ICommand newBoxCommand = GetNewBox(listView);


                    // todo
                    if (newBoxCommand.CanExecute(newBoxCoordinates))
                    {
                        newBoxCommand.Execute(newBoxCoordinates);
                        
                    }
                }
                
                selectionRect.Visibility = Visibility.Collapsed;
                listView.ClearValue(DragStartProperty);
                listView.ReleaseMouseCapture();
            }
            return;
        }
    }

    private static void ListViewOnMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is ListView listView &&
            listView.GetValue(SelectionRectProperty) is Rectangle selectionRect)
        {
            selectionRect.Visibility = Visibility.Collapsed;
            listView.ClearValue(DragStartProperty);
            listView.ReleaseMouseCapture();
            // listView.SelectedItems.Clear();
            // e.Handled = true;
        }
    }
    
    /// <summary>
    /// 鼠标移动事件处理（待实现）
    /// 计划在此处处理拖拽操作的初始化
    /// </summary>
    private static void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && sender is ListView listView && listView.GetValue(DragStartProperty) is Point dragStart)
        {
            if (_isBlankSpace && listView.GetValue(SelectionRectProperty) is Rectangle selectionRect )// 是空白区域且从ListView的依赖属性中获取的选择对象类型是矩形。
            {
                if (AdornerLayer.GetAdornerLayer(listView) is not {} adornerLayer) return;
                
                // 获取当前鼠标位置（相对装饰层）
                var pos = e.GetPosition(adornerLayer);

                // 计算矩形区域（确保正数宽高）
                var x = Math.Min(pos.X, dragStart.X);
                var y = Math.Min(pos.Y, dragStart.Y);
                var width = Math.Abs(pos.X - dragStart.X);
                var height = Math.Abs(pos.Y - dragStart.Y);

                // 更新选择矩形位置和尺寸
                Canvas.SetLeft(selectionRect, x);
                Canvas.SetTop(selectionRect, y);
                selectionRect.Width = width;
                selectionRect.Height = height;

                // 查找滚动视图并计算实际选择区域
                if (FindVisualChild<ScrollViewer>(listView) is not { } scrollViewer) return;

                // 调整选择区域坐标（考虑滚动偏移）
                var selectionArea = new Rect(
                    x - scrollViewer.HorizontalOffset,
                    y - scrollViewer.VerticalOffset,
                    width,
                    height);

                // 根据区域选择列表项
                SelectItemsInArea(listView, selectionArea);
                // e.Handled = true;
            }
            // if (e.LeftButton == MouseButtonState.Pressed )
            else if (_isDragging)
            {
                // 原生拖动阈值：超过系统拖拽矩形才真正开始，避免手抖误拖。
                var current = e.GetPosition(null);
                if (Math.Abs(current.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(current.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
                {
                    return;
                }

                var selectedItems = listView.SelectedItems
                    .OfType<IconModel>()
                    .Where(item => !string.IsNullOrEmpty(item.Path))
                    .ToArray();

                // 选择没同步上时至少拖按下项，避免“按下了却拖不动”。
                if (selectedItems.Length == 0 && _pressedIcon is { } pressed)
                {
                    selectedItems = new[] { pressed };
                }

                var primary = _pressedIcon;
                if (primary == null || selectedItems.Length == 0 || !selectedItems.Contains(primary))
                {
                    primary ??= selectedItems.FirstOrDefault();
                }

                if (primary == null || selectedItems.Length == 0) return;

                _isDragging = false;

                // 抓取点相对图标左上角：拖影/落点都用同一个偏移，松手时图标不会跳。
                var grabOffset = new Point(primary.CellWidth / 2, primary.CellHeight / 2);
                if (listView.ItemContainerGenerator.ContainerFromItem(primary) is ListViewItem container &&
                    FindVisualChild<IconView>(container) is { } iconView)
                {
                    grabOffset = e.GetPosition(iconView);
                }

                var screenPoint = listView.PointToScreen(e.GetPosition(listView));
                Services.Log.Info($"开始拖动：{selectedItems.Length} 项，抓取点={grabOffset.X:F0},{grabOffset.Y:F0}");
                var result = NativeDragDrop.DoDragDrop(listView, selectedItems, primary, grabOffset, screenPoint);
                Services.Log.Info($"拖动结束：effect={result.Effect} handled={result.HandledInternally}");

                // 拖到外部（资源管理器等）且效果是移动：文件已经不在了，源图标要同步移除。
                if (result.Effect == DragDropEffects.Move && !result.HandledInternally)
                {
                    var gone = selectedItems
                        .Where(item => !File.Exists(item.Path) && !Directory.Exists(item.Path))
                        .Select(item => item.Path)
                        .ToArray();

                    if (gone.Length > 0)
                    {
                        var owner = listView.DataContext;
                        var vm = owner as MainViewModel ?? (owner as BoxModel)?.Parent;
                        vm?.RemoveIconsByPaths(gone);
                    }
                }

                e.Handled = true;
            }
        }
    }

    #endregion

    // todo
    public record DropCommandData
    {
        public object sender { get; set; }
        public DragEventArgs e { get; set; }
    }

    public record NewBoxData
    {
        public Point Size { get; set; }
        public Point Position { get; set; }
        public string[]? Path { get; set; }
    }
    
    #region 辅助方法
    
    // 根据选择区域更新列表项选中状态
    private static void SelectItemsInArea(ListView listView, Rect area)
    {
        var scrollViewer = FindVisualChild<ScrollViewer>(listView);
        if (scrollViewer == null) return;

        // 检查是否处于多选模式
        bool isModifying = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;

        foreach (var item in listView.Items)
        {
            if (listView.ItemContainerGenerator.ContainerFromItem(item) is ListViewItem container)
            {
                // 计算列表项在滚动视图中的位置
                var itemTopLeft = container.TranslatePoint(new Point(0, 0), scrollViewer);
                var itemRect = new Rect(
                    itemTopLeft.X,
                    itemTopLeft.Y,
                    container.ActualWidth,
                    container.ActualHeight);

                // 判断是否与选择区域相交
                if (area.IntersectsWith(itemRect))
                {
                    container.IsSelected = true; // 选中
                }
                else if (!isModifying) // 非多选模式时取消选中
                {
                    container.IsSelected = false;
                }
            }
        }
    }

    // 在视觉树中查找指定类型的子元素
    private static T FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent == null) return null;

        // 深度优先搜索
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T result) return result;
            var descendant = FindVisualChild<T>(child);
            if (descendant != null) return descendant;
        }

        return null;
    }

    #endregion

    #region 装饰器类（实现选择框可视化）

    /// <summary>
    /// 自定义装饰器，用于在目标控件上绘制拖拽选择矩形
    /// 继承自Adorner以实现视觉层叠加效果
    /// </summary>
    private class DragSelectAdorner : Adorner
    {
        private readonly Canvas _canvas = new();// 容器
        private readonly Rectangle _selectionRect;// 选择矩形

        public DragSelectAdorner(UIElement adornedElement, Rectangle selectionRect) : base(adornedElement)
        {
            _selectionRect = selectionRect;         // 存储外部传入的选择矩形引用
            _canvas.Children.Add(_selectionRect);   // 将选择矩形添加到Canvas容器
            AddVisualChild(_canvas);                // 将Canvas加入视觉树，使其参与渲染
        }
        
        protected override int VisualChildrenCount => 1;                // 视觉子元素数量重写
        protected override Visual GetVisualChild(int index) => _canvas; // 获取指定索引的视觉子元素重写

        // 布局方法重写
        protected override Size ArrangeOverride(Size finalSize)
        {
            _canvas.Arrange(new Rect(finalSize));   // 让 _canvas 填充整个装饰器区域。
            return finalSize;                       // 维持原始尺寸不变，返回给布局系统
        }
    }

    #endregion
}