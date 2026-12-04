using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Xaml.Behaviors;
using BoxModel = NewDesktop.ViewModels.BoxModel;

namespace NewDesktop.Behaviors;

/// <summary>
/// 实现拖放功能的交互行为：在 Canvas 内拖动盒子，并在真正靠近时吸附
/// （只吸附已经靠到一起的盒子，不做全屏范围的强制对齐）
/// </summary>
public class DragBehavior : Behavior<FrameworkElement>
{
    private Point _startPoint;
    private bool _isDragging;
    private const double SnapThreshold = 10.0; // 吸附阈值
    
    #region 事件绑定
    protected override void OnAttached()
    {
        AssociatedObject.MouseLeftButtonDown += OnMouseDown;
        AssociatedObject.MouseMove += OnMouseMove;
        AssociatedObject.MouseLeftButtonUp += OnMouseUp;
    }

    protected override void OnDetaching()
    {
        AssociatedObject.MouseLeftButtonDown -= OnMouseDown;
        AssociatedObject.MouseMove -= OnMouseMove;
        AssociatedObject.MouseLeftButtonUp -= OnMouseUp;
    }
    #endregion

    #region 拖拽处理
    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (FindParentCanvas() is not { } canvas) return;
        
        _isDragging = true;
        _startPoint = e.GetPosition(canvas);
        AssociatedObject.CaptureMouse();
        e.Handled = true;
    }
    
    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging || FindParentCanvas() is not { } canvas) return;

        var currentPoint = e.GetPosition(canvas);
        var delta = currentPoint - _startPoint;

        if (AssociatedObject.DataContext is BoxModel item)
        {
            double originalX = item.X;
            double originalY = item.Y;

            // 应用位移
            item.X += delta.X;
            item.Y += delta.Y;

            // 执行边缘吸附
            SnapToEdges(item, canvas);

            // 计算吸附导致的位移补偿
            var adjustedDelta = new Point(
                item.X - (originalX + delta.X),
                item.Y - (originalY + delta.Y));

            // 调整起始点以保持拖动连贯性
            _startPoint = currentPoint + (Vector)adjustedDelta;
        }
        else
        {
            _startPoint = currentPoint;
        }
        
        e.Handled = true;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        _isDragging = false;
        AssociatedObject.ReleaseMouseCapture();
    }
    #endregion
    
    #region 工具
    /// <summary>
    /// 边缘吸附：画布边界 + 真正“靠到一起”的其他盒子。
    /// 只有两个盒子在另一条轴上已经重叠或几乎贴住（间隙不超过吸附阈值）才参与吸附，
    /// 避免隔着半个屏幕的盒子也把拖动中的盒子拽过去。
    /// </summary>
    private void SnapToEdges(BoxModel currentItem, Canvas canvas)
    {
        // 标题栏只是盒子的一部分，尺寸要取 BoxView 本体，垂直吸附才不会算错
        FrameworkElement dragElement = GetDragElement();
        double elementWidth = dragElement.ActualWidth > 0 ? dragElement.ActualWidth : currentItem.Width;
        double elementHeight = dragElement.ActualHeight > 0 ? dragElement.ActualHeight : currentItem.Height;

        var currentBounds = new Rect(currentItem.X, currentItem.Y, elementWidth, elementHeight);

        double offsetX = 0, offsetY = 0;
        double nearestX = double.MaxValue, nearestY = double.MaxValue;

        foreach (var child in canvas.Children)
        {
            if (!TryGetOtherBox(child, currentItem, out var otherItem, out double otherWidth, out double otherHeight))
                continue;

            var otherBounds = new Rect(otherItem.X, otherItem.Y, otherWidth, otherHeight);

            // 上下已经靠在一起，才允许左右吸附
            if (IsAdjacentOnAxis(currentBounds.Top, currentBounds.Bottom, otherBounds.Top, otherBounds.Bottom))
            {
                ConsiderSnap(otherBounds.Left - currentBounds.Right, ref nearestX, ref offsetX);    // 右边贴左边
                ConsiderSnap(otherBounds.Right - currentBounds.Left, ref nearestX, ref offsetX);   // 左边贴右边
                ConsiderSnap(otherBounds.Left - currentBounds.Left, ref nearestX, ref offsetX);    // 左边对齐
                ConsiderSnap(otherBounds.Right - currentBounds.Right, ref nearestX, ref offsetX);  // 右边对齐
            }

            // 左右已经靠在一起，才允许上下吸附
            if (IsAdjacentOnAxis(currentBounds.Left, currentBounds.Right, otherBounds.Left, otherBounds.Right))
            {
                ConsiderSnap(otherBounds.Top - currentBounds.Bottom, ref nearestY, ref offsetY);     // 下边贴上边
                ConsiderSnap(otherBounds.Bottom - currentBounds.Top, ref nearestY, ref offsetY);    // 上边贴下边
                ConsiderSnap(otherBounds.Top - currentBounds.Top, ref nearestY, ref offsetY);       // 上边对齐
                ConsiderSnap(otherBounds.Bottom - currentBounds.Bottom, ref nearestY, ref offsetY); // 下边对齐
            }
        }

        currentItem.X += offsetX;
        currentItem.Y += offsetY;

        // 画布边界吸附放在最后，优先保证盒子不跑出桌面
        SnapToCanvas(currentItem, canvas, elementWidth, elementHeight);
    }

    /// <summary>记录更近的吸附偏移，距离最小者胜出</summary>
    private static void ConsiderSnap(double delta, ref double nearest, ref double offset)
    {
        double distance = Math.Abs(delta);
        if (distance > SnapThreshold || distance >= nearest) return;
        nearest = distance;
        offset = delta;
    }

    /// <summary>两个区间是否重叠，或间隙不超过吸附阈值</summary>
    private static bool IsAdjacentOnAxis(double aStart, double aEnd, double bStart, double bEnd)
        => aStart <= bEnd + SnapThreshold && bStart <= aEnd + SnapThreshold;

    /// <summary>
    /// 画布边界吸附判断
    /// </summary>
    private void SnapToCanvas(BoxModel item, Canvas canvas, double width, double height)
    {
        // 左边界
        if (item.X < SnapThreshold) item.X = 0;
        // 右边界
        else if (item.X + width > canvas.ActualWidth - SnapThreshold) 
            item.X = canvas.ActualWidth - width;

        // 上边界
        if (item.Y < SnapThreshold) item.Y = 0;
        // 下边界
        else if (item.Y + height > canvas.ActualHeight - SnapThreshold) 
            item.Y = canvas.ActualHeight - height;
    }

    /// <summary>
    /// 判断是否为可吸附的其他盒子
    /// </summary>
    private static bool TryGetOtherBox(object child, BoxModel currentItem, out BoxModel otherItem, out double otherWidth, out double otherHeight)
    {
        otherItem = null!;
        otherWidth = otherHeight = 0;

        if (child is not FrameworkElement element || !element.IsVisible) return false;
        if (element.DataContext is not BoxModel item || ReferenceEquals(item, currentItem)) return false;
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;

        otherItem = item;
        otherWidth = element.ActualWidth;
        otherHeight = element.ActualHeight;
        return true;
    }

    /// <summary>
    /// 取被拖动的盒子本体（BoxView）。标题栏只是盒子的一部分，
    /// 用它的高度做垂直吸附会算错位置。
    /// </summary>
    private FrameworkElement GetDragElement()
    {
        DependencyObject? current = AssociatedObject;
        while (current != null)
        {
            if (current is UserControl control) return control;
            current = VisualTreeHelper.GetParent(current);
        }
        return AssociatedObject;
    }

    /// <summary>
    /// 查找父级Canvas容器
    /// </summary>
    private Canvas? FindParentCanvas(DependencyObject? current = null)
    {
        current ??= AssociatedObject;
        while (current != null)
        {
            if (current is Canvas canvas) return canvas;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }


    // /// <summary>查找控件（ItemsControl或Canvas）</summary>
    // /// <param name="startObject">查找起点</param>
    // /// <param name="typeObject">查找目标</param>
    // /// <returns>查找到的目标，没有时为空</returns>
    // private FrameworkElement? FindContainer(DependencyObject? startObject, List<Type> typeObject)
    // {
    //     while (startObject != null)
    //     {
    //         if (typeObject.Any(t => t.IsInstanceOfType(startObject)))
    //         {
    //             return (FrameworkElement)startObject;
    //         }
    //         startObject = VisualTreeHelper.GetParent(startObject);
    //     }
    //     return null;
    // }
    #endregion
}