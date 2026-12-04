using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using NewDesktop.Services;
using NewDesktop.ViewModels;

namespace NewDesktop.Shell.DragDrop;

/// <summary>拖动开始时抓拍的静态预览（含白边卡片、阴影、数量角标）。</summary>
internal sealed record DragPreview(
    BitmapSource Image,
    double WidthDip,
    double HeightDip,
    Point GrabOffsetDip,
    int Count,
    double CardBottomDip);

/// <summary>
/// 用桌面图标本身生成拖影快照：与资源管理器一样，只在拖动开始抓一次，
/// 拖动过程中只平移，不重绘内容。
/// </summary>
internal static class DragPreviewBuilder
{
    private const double ShadowMargin = 14;
    private const double CardPadding = 8;
    private const double StackOffset = 10;
    private const int MaxCards = 3;

    public static DragPreview? BuildForIcons(
        IReadOnlyList<IconModel> icons,
        ListView listView,
        Point grabOffsetDip)
    {
        if (icons.Count == 0) return null;

        var dpi = VisualTreeHelper.GetDpi(listView);
        var images = new List<BitmapSource>(Math.Min(icons.Count, MaxCards));
        for (var i = 0; i < icons.Count && i < MaxCards; i++)
        {
            images.Add(DragImageBuilder.RenderIcon(icons[i], listView, dpi));
        }

        if (images.Count == 0) return null;

        var widthDip = images.Max(b => b.PixelWidth / dpi.DpiScaleX);
        var heightDip = images.Max(b => b.PixelHeight / dpi.DpiScaleY);

        // 拖影只画图标本身；把“相对单元格”的抓取点换算成“相对图标图形”的抓取点，
        // 否则从文字/卡片边缘抓起时拖影会整体偏出光标。
        var primary = icons[0];
        var visualSize = primary.IconVisualSize > 0 ? primary.IconVisualSize : widthDip;
        var visualLeft = (primary.CellWidth - visualSize) / 2;
        var visualTop = primary.IconVisualSize > 0 ? primary.IconVisualTop : 0;
        var contentGrab = new Point(
            Math.Clamp(grabOffsetDip.X - visualLeft, 0, visualSize),
            Math.Clamp(grabOffsetDip.Y - visualTop, 0, visualSize));

        return Compose(
            images,
            widthDip + CardPadding * 2,
            heightDip + CardPadding * 2,
            icons.Count,
            new Point(contentGrab.X + CardPadding, contentGrab.Y + CardPadding),
            dpi);
    }

    /// <summary>从资源管理器拖进来的文件：没有源拖影，用首项的 Shell 缩略图补一张。</summary>
    public static DragPreview? BuildForPaths(IReadOnlyList<string> paths, Visual owner)
    {
        if (paths.Count == 0) return null;

        var dpi = VisualTreeHelper.GetDpi(owner);
        ImageSource? picture = null;

        try
        {
            picture = IconGet.GetThumbnail(paths[0], IconGet.ShellIconSize.ExtraLarge);
        }
        catch
        {
            // 缩略图失败就用类型图标。
        }

        picture ??= IconExtractor.GetIcon(paths[0]) as ImageSource;

        if (picture == null)
        {
            var glyph = new TextBlock
            {
                Text = "\uE7C3",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 56,
                Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 90)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            return ComposeElement(glyph, 112, 112, paths.Count, new Point(56, 56), dpi);
        }

        return Compose(new object?[] { picture }, 112, 112, paths.Count, new Point(56, 56), dpi);
    }

    private static DragPreview? ComposeElement(
        FrameworkElement element,
        double cardWidth,
        double cardHeight,
        int count,
        Point grabOffset,
        DpiScale dpi)
    {
        return Compose(new object?[] { element }, cardWidth, cardHeight, count, grabOffset, dpi);
    }

    private static DragPreview Compose(
        IReadOnlyList<object?> content,
        double cardWidth,
        double cardHeight,
        int count,
        Point grabOffset,
        DpiScale dpi)
    {
        var cards = content.Count;
        var width = ShadowMargin * 2 + cardWidth + StackOffset * (cards - 1);
        var height = ShadowMargin * 2 + cardHeight + StackOffset * (cards - 1);

        var canvas = new Canvas
        {
            Width = width,
            Height = height,
            Background = Brushes.Transparent,
        };

        // 后添加的在上层：主卡片最后画。
        for (var i = cards - 1; i >= 0; i--)
        {
            var card = new Border
            {
                Width = cardWidth,
                Height = cardHeight,
                CornerRadius = new CornerRadius(5),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)),
                BorderThickness = new Thickness(1),
                Effect = new DropShadowEffect
                {
                    BlurRadius = 16,
                    ShadowDepth = 2,
                    Direction = 270,
                    Opacity = 0.26,
                    Color = Colors.Black,
                },
                Opacity = i == 0 ? 1 : 0.9,
            };

            if (content[i] is ImageSource picture)
            {
                var image = new Image
                {
                    Source = picture,
                    Stretch = Stretch.Uniform,
                    Width = Math.Max(1, cardWidth - CardPadding * 2),
                    Height = Math.Max(1, cardHeight - CardPadding * 2),
                };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                card.Child = image;
            }
            else if (content[i] is FrameworkElement element)
            {
                element.Width = Math.Max(1, cardWidth - CardPadding * 2);
                element.Height = Math.Max(1, cardHeight - CardPadding * 2);
                card.Child = element;
            }

            Canvas.SetLeft(card, ShadowMargin + i * StackOffset);
            Canvas.SetTop(card, ShadowMargin + i * StackOffset);
            canvas.Children.Add(card);
        }

        if (count > 1)
        {
            var badge = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(Color.FromArgb(244, 250, 250, 250)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(90, 60, 60, 60)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = count > 99 ? "99+" : count.ToString(),
                    FontFamily = new FontFamily("Segoe UI"),
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(Color.FromRgb(32, 32, 32)),
                },
            };

            Canvas.SetLeft(badge, width - ShadowMargin - 14);
            Canvas.SetTop(badge, height - ShadowMargin - 14);
            canvas.Children.Add(badge);
        }

        canvas.Measure(new Size(width, height));
        canvas.Arrange(new Rect(0, 0, width, height));
        canvas.UpdateLayout();

        var pixelWidth = Math.Max(1, (int)Math.Ceiling(width * dpi.DpiScaleX));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(height * dpi.DpiScaleY));

        var bitmap = new RenderTargetBitmap(
            pixelWidth,
            pixelHeight,
            96 * dpi.DpiScaleX,
            96 * dpi.DpiScaleY,
            PixelFormats.Pbgra32);
        bitmap.Render(canvas);
        bitmap.Freeze();

        return new DragPreview(
            bitmap,
            width,
            height,
            new Point(grabOffset.X + ShadowMargin, grabOffset.Y + ShadowMargin),
            count,
            ShadowMargin + cardHeight);
    }

    private static DragPreview Compose(
        IReadOnlyList<BitmapSource> images,
        double cardWidth,
        double cardHeight,
        int count,
        Point grabOffset,
        DpiScale dpi)
        => Compose(images.Cast<object?>().ToArray(), cardWidth, cardHeight, count, grabOffset, dpi);
}
