using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NewDesktop.ViewModels;
using NewDesktop.Views;

namespace NewDesktop.Shell.DragDrop;

internal readonly record struct DragImageResult(IntPtr Bitmap, Ole32.SIZE Size, Ole32.POINT Offset);

/// <summary>
/// 拖动开始时抓一张静态位图，交给 IDragSourceHelper。
/// 之后由系统拖影窗口绘制，不随鼠标重绘 —— 与资源管理器一致。
/// </summary>
internal static class DragImageBuilder
{
    private const double Margin = 8;
    private const double StackOffset = 12;
    private const int MaxCards = 3;

    public static DragImageResult Build(IReadOnlyList<IconModel> icons, ListView listView, Point grabOffsetDip)
    {
        if (icons.Count == 0) return default;

        var dpi = VisualTreeHelper.GetDpi(listView);
        var rendered = new List<BitmapSource>(Math.Min(icons.Count, MaxCards));
        for (var i = 0; i < icons.Count && i < MaxCards; i++)
        {
            rendered.Add(RenderIcon(icons[i], listView, dpi));
        }

        if (rendered.Count == 0) return default;

        var cards = rendered.Count;
        var maxW = rendered.Max(b => b.PixelWidth);
        var maxH = rendered.Max(b => b.PixelHeight);

        var width = (int)Math.Ceiling(maxW + StackOffset * (cards - 1) + Margin * 2);
        var height = (int)Math.Ceiling(maxH + StackOffset * (cards - 1) + Margin * 2);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // 后画的在上面：卡片 0 最上，其余向左上错开
            for (var i = cards - 1; i >= 0; i--)
            {
                var image = rendered[i];
                var rect = new Rect(
                    Margin + i * StackOffset,
                    Margin + i * StackOffset,
                    image.PixelWidth,
                    image.PixelHeight);

                dc.PushOpacity(i == 0 ? 0.86 : 0.55);
                dc.DrawImage(image, rect);
                dc.Pop();

                var border = new Pen(new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), 1);
                dc.DrawRectangle(null, border, rect);
            }

            if (icons.Count > 1)
            {
                DrawCountBadge(dc, width - Margin - 14, height - Margin - 14, icons.Count);
            }
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var stride = width * 4;
        var pixels = new byte[stride * height];
        bitmap.CopyPixels(pixels, stride, 0);

        var hbmp = Ole32.CreateHBitmap(width, height, pixels);
        if (hbmp == IntPtr.Zero) return default;

        var offset = new Ole32.POINT(
            (int)Math.Round(grabOffsetDip.X * dpi.DpiScaleX + Margin),
            (int)Math.Round(grabOffsetDip.Y * dpi.DpiScaleY + Margin));

        return new DragImageResult(hbmp, new Ole32.SIZE { cx = width, cy = height }, offset);
    }

    internal static BitmapSource RenderIcon(IconModel icon, ListView listView, DpiScale dpi)
    {
        var element = ResolveIconVisual(icon, listView);

        var widthDip = Math.Max(1, element.ActualWidth > 0 ? element.ActualWidth : icon.CellWidth);
        var heightDip = Math.Max(1, element.ActualHeight > 0 ? element.ActualHeight : icon.CellHeight);

        var pixelWidth = Math.Max(1, (int)Math.Ceiling(widthDip * dpi.DpiScaleX));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(heightDip * dpi.DpiScaleY));

        var target = new RenderTargetBitmap(
            pixelWidth,
            pixelHeight,
            96 * dpi.DpiScaleX,
            96 * dpi.DpiScaleY,
            PixelFormats.Pbgra32);
        target.Render(element);
        target.Freeze();
        return target;
    }

    private static FrameworkElement ResolveIconVisual(IconModel icon, ListView listView)
    {
        if (listView.ItemContainerGenerator.ContainerFromItem(icon) is ListViewItem container)
        {
            var child = FindChild<IconView>(container);
            if (child is { ActualWidth: > 0, ActualHeight: > 0 }) return child;
        }

        // 容器还没生成（例如盒子刚拖出）时，临时搭一个同尺寸的图标视图。
        var temp = new IconView
        {
            DataContext = icon,
            Width = Math.Max(1, icon.CellWidth),
            Height = Math.Max(1, icon.CellHeight),
        };
        temp.Measure(new Size(temp.Width, temp.Height));
        temp.Arrange(new Rect(0, 0, temp.Width, temp.Height));
        temp.UpdateLayout();
        return temp;
    }

    private static void DrawCountBadge(DrawingContext dc, double cx, double cy, int count)
    {
        var background = new SolidColorBrush(Color.FromArgb(240, 250, 250, 250));
        var border = new Pen(new SolidColorBrush(Color.FromArgb(120, 60, 60, 60)), 1);
        dc.DrawEllipse(background, border, new Point(cx, cy), 13, 13);

        var text = new FormattedText(
            count > 99 ? "99+" : count.ToString(),
            System.Globalization.CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            12,
            new SolidColorBrush(Color.FromArgb(255, 32, 32, 32)),
            1.0);
        dc.DrawText(text, new Point(cx - text.Width / 2, cy - text.Height / 2));
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            var found = FindChild<T>(child);
            if (found != null) return found;
        }
        return null;
    }
}
