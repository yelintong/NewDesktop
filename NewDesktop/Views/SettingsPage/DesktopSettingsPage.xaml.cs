using System.Windows.Controls;

namespace NewDesktop.Views.SettingsPage;

/// <summary>
/// 桌面图标网格设置页
/// </summary>
public partial class DesktopSettingsPage : Page
{
    public DesktopSettingsPage()
    {
        InitializeComponent();

        // 文字行数：1 / 2 / 3 行
        LabelLinesBox.ItemsSource = new[] { 1, 2, 3 };
    }
}
