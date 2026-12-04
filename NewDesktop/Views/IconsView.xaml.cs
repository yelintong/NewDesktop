using System.Windows;
using NewDesktop.ViewModels;

namespace NewDesktop.Views;

public partial class IconView
{
    public IconView()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateHitArea();
        DataContextChanged += (_, _) => UpdateHitArea();
    }

    private void IconImage_OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateHitArea();

    /// <summary>把图标图形的真实大小/位置回写给模型，供 OLE 命中测试使用。</summary>
    private void UpdateHitArea()
    {
        if (!IsLoaded || DataContext is not IconModel model || IconImage.ActualWidth <= 0) return;

        try
        {
            model.IconVisualSize = IconImage.ActualWidth;
            model.IconVisualTop = IconImage.TranslatePoint(new Point(0, 0), this).Y;
        }
        catch
        {
            // 视觉树重建的瞬间可能取不到坐标，下一次布局会补上。
        }
    }
}
