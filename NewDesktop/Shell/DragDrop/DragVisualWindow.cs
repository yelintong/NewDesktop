using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace NewDesktop.Shell.DragDrop;

/// <summary>
/// 跟随光标的拖影 + 提示条。
/// Windows 11 26200 起 shell32 的 DragDropHelper 不再暴露 IDropTargetHelper，
/// 这里按原生观感自绘：拖动开始时抓拍静态预览，拖动中只平移。
/// </summary>
internal sealed class DragVisualWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const int SWP_NOSIZE = 0x0001;
    private const int SWP_NOMOVE = 0x0002;
    private const int SWP_NOACTIVATE = 0x0010;
    private const int SWP_SHOWWINDOW = 0x0040;

    private static readonly IntPtr HwndTopmost = new(-1);

    private readonly Canvas _canvas = new();
    private readonly Image _image = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly Border _bar;
    private readonly TextBlock _glyph;
    private readonly TextBlock _text;
    private readonly DpiScale _dpi;

    private bool _created;
    private string _lastKey = string.Empty;

    public DragVisualWindow(Visual owner)
    {
        _dpi = VisualTreeHelper.GetDpi(owner);

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;

        _canvas.Background = Brushes.Transparent;
        _canvas.IsHitTestVisible = false;
        Content = _canvas;
        _canvas.Children.Add(_image);

        _glyph = new TextBlock
        {
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Foreground = new SolidColorBrush(Color.FromArgb(235, 0, 0, 0)),
        };

        _text = new TextBlock
        {
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromArgb(238, 20, 20, 20)),
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(_glyph);
        panel.Children.Add(_text);

        _bar = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromArgb(248, 250, 250, 250)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(26, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 3, 11, 3),
            Child = panel,
            Visibility = Visibility.Collapsed,
            Effect = new DropShadowEffect
            {
                BlurRadius = 16,
                ShadowDepth = 2,
                Direction = 270,
                Opacity = 0.22,
                Color = Colors.Black,
            },
        };

        _canvas.Children.Add(_bar);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, GWL_EXSTYLE);
        SetWindowLong(handle, GWL_EXSTYLE, style | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
    }

    public void ShowState(DragPreview preview, string? hint, uint effect, Point screenPoint)
    {
        var key = $"{preview.Image.GetHashCode()}|{hint}|{effect}";
        if (key != _lastKey)
        {
            _lastKey = key;

            _image.Source = preview.Image;
            _image.Width = preview.WidthDip;
            _image.Height = preview.HeightDip;

            var showBar = !string.IsNullOrEmpty(hint);
            _bar.Visibility = showBar ? Visibility.Visible : Visibility.Collapsed;

            var barWidth = 0d;
            var barHeight = 0d;
            if (showBar)
            {
                _glyph.Text = effect switch
                {
                    Ole32.DROPEFFECT_COPY => "+",
                    Ole32.DROPEFFECT_LINK => "↗",
                    _ => "→",
                };
                _text.Text = hint;
                _bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                barWidth = _bar.DesiredSize.Width;
                barHeight = _bar.DesiredSize.Height;
            }

            var barX = showBar ? Math.Max(0, preview.GrabOffsetDip.X - 8) : 0;
            var width = Math.Max(preview.WidthDip, showBar ? barX + barWidth : 0);
            var height = preview.HeightDip + (showBar ? 6 + barHeight : 0);

            Width = width;
            Height = height;

            // 拖影保持抓取点不跳；提示条挂在抓取点下方，向右伸展。
            Canvas.SetLeft(_image, 0);
            Canvas.SetTop(_image, 0);

            if (showBar)
            {
                Canvas.SetLeft(_bar, barX);
                // 贴在白色卡片下沿，而不是整张含阴影的位图下沿。
                Canvas.SetTop(_bar, preview.CardBottomDip + 4);
            }
        }

        var left = screenPoint.X / _dpi.DpiScaleX - preview.GrabOffsetDip.X;
        var top = screenPoint.Y / _dpi.DpiScaleY - preview.GrabOffsetDip.Y;

        Left = left;
        Top = top;

        if (!_created)
        {
            Show();
            _created = true;

            var handle = new WindowInteropHelper(this).Handle;
            SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        else if (!IsVisible)
        {
            Show();
        }
    }

    public void HideVisual()
    {
        if (_created && IsVisible) Hide();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}
