using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace NewDesktop.Controls;

/// <summary>
/// 桌面图标标题：严格跟随系统“图标”字体，行数由 <see cref="Lines"/> 决定，超出只在最后一行末尾加省略号。
/// 本机实测：Microsoft YaHei UI 9pt = 12 DIP，行高 16 DIP。
/// 白色文字 + 独立 DropShadowEffect 阴影层（depth 1.0 / blur 1.5 / opacity 0.9），主文字不挂 Effect，避免破坏 ClearType。
/// </summary>
public class IconLabel : Grid
{
    private const double LineHeightRatio = 4.0 / 3.0;
    private const double ShadowDepth = 1.0;
    private const string Ellipsis = "…";

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(IconLabel),
        new PropertyMetadata(string.Empty, OnTextChanged));

    /// <summary>最多显示几行（1~4），同时决定控件高度 = 行数 × 行高</summary>
    public static readonly DependencyProperty LinesProperty = DependencyProperty.Register(
        nameof(Lines), typeof(int), typeof(IconLabel),
        new PropertyMetadata(2, OnLinesChanged));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public int Lines
    {
        get => (int)GetValue(LinesProperty);
        set => SetValue(LinesProperty, value);
    }

    private readonly TextBlock _shadow;
    private readonly TextBlock _foreground;
    private readonly TextBlock _measure;

    private string _lastSource = string.Empty;
    private double _lastWidth = -1;
    private bool _updating;

    public IconLabel()
    {
        _shadow = CreateTextBlock();
        _shadow.Foreground = Brushes.Black;
        _shadow.Effect = new DropShadowEffect
        {
            ShadowDepth = ShadowDepth,
            Direction = 315,
            BlurRadius = 1.5,
            Opacity = 0.90,
            Color = Colors.Black,
            RenderingBias = RenderingBias.Performance,
        };
        TextOptions.SetTextRenderingMode(_shadow, TextRenderingMode.Grayscale);

        _foreground = CreateTextBlock();
        _foreground.Foreground = Brushes.White;

        _measure = CreateTextBlock();
        _measure.MinHeight = 0;
        _measure.MaxHeight = double.PositiveInfinity;
        _measure.TextTrimming = TextTrimming.None;
        _measure.Width = 0;

        Children.Add(_shadow);
        Children.Add(_foreground);

        ApplyLineCount();

        SizeChanged += (_, _) => UpdateDisplayText();
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((IconLabel)d).UpdateDisplayText();
    }

    private static void OnLinesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var label = (IconLabel)d;
        label.ApplyLineCount();
        label._lastSource = string.Empty;
        label.UpdateDisplayText();
    }

    /// <summary>控件高度 = 行数 × 行高；文字块高度固定，不随 Grid 剩余空间变化</summary>
    private void ApplyLineCount()
    {
        int lines = Math.Clamp(Lines, 1, 4);
        double lineHeight = Math.Round(_foreground.FontSize * LineHeightRatio);
        double height = lineHeight * lines;

        _foreground.LineHeight = lineHeight;
        _shadow.LineHeight = lineHeight;
        _measure.LineHeight = lineHeight;
        _foreground.MinHeight = height;
        _foreground.MaxHeight = height;
        _shadow.MinHeight = height;
        _shadow.MaxHeight = height;

        MinHeight = height;
        MaxHeight = height;
    }

    private void UpdateDisplayText()
    {
        if (_updating) return;

        var text = Text ?? string.Empty;
        var width = ActualWidth;
        if (width <= 0) return;
        if (text == _lastSource && Math.Abs(width - _lastWidth) < 0.1) return;

        _updating = true;
        try
        {
            var display = TrimToLines(text, width);
            _foreground.Text = display;
            _shadow.Text = display;
            _lastSource = text;
            _lastWidth = width;
        }
        finally
        {
            _updating = false;
        }
    }

    private string TrimToLines(string text, double width)
    {
        int maxLines = Math.Clamp(Lines, 1, 4);
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (CountLines(text, width) <= maxLines) return text;

        var lo = 0;
        var hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (CountLines(text.Substring(0, mid), width) <= maxLines) lo = mid;
            else hi = mid - 1;
        }

        var prefix = text.Substring(0, lo).TrimEnd();
        while (prefix.Length > 0 && char.IsHighSurrogate(prefix[^1]))
            prefix = prefix[..^1];

        while (prefix.Length > 0 && CountLines(prefix + Ellipsis, width) > maxLines)
            prefix = prefix[..^1].TrimEnd();

        return prefix.Length == 0 ? Ellipsis : prefix + Ellipsis;
    }

    private int CountLines(string text, double width)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        _measure.Width = width;
        _measure.Text = text;
        _measure.Measure(new Size(width, double.PositiveInfinity));
        return (int)Math.Round(_measure.DesiredSize.Height / _measure.LineHeight);
    }

    private static TextBlock CreateTextBlock()
    {
        var text = new TextBlock
        {
            FontFamily = SystemFonts.IconFontFamily,
            FontSize = SystemFonts.IconFontSize,
            FontWeight = SystemFonts.IconFontWeight,
            FontStyle = SystemFonts.IconFontStyle,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
        };

        text.LineHeight = Math.Round(text.FontSize * LineHeightRatio);

        TextOptions.SetTextFormattingMode(text, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(text, TextRenderingMode.ClearType);
        return text;
    }
}
