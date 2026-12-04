using CommunityToolkit.Mvvm.ComponentModel;
using Newtonsoft.Json;

namespace NewDesktop.Models;

/// <summary>桌面图标的排布方式</summary>
public enum DesktopIconLayoutMode
{
    /// <summary>自由拖动（像素级随便放，对应系统关掉「将图标与网格对齐」）</summary>
    Free = 0,

    /// <summary>按图标宽度排布：宽度定死，由宽度和间距推算每行每列放几个</summary>
    ByWidth = 1,

    /// <summary>按行列数排布：先定列数、行数，再排图标</summary>
    ByRowsColumns = 2,
}

/// <summary>间距的取值方式</summary>
public enum GridSizeMode
{
    /// <summary>自动：把可用区域的剩余空间摊进间距，网格正好铺满</summary>
    Auto = 0,

    /// <summary>固定：间距是设定值，网格可能小于可用区域</summary>
    Fixed = 1,
}

/// <summary>网格整体矩形在可用区域内的对齐方式</summary>
public enum GridAlignment
{
    TopLeft = 0,
    TopRight = 1,
    BottomLeft = 2,
    BottomRight = 3,
    Center = 4,
}

/// <summary>
/// 桌面图标网格布局设置。
/// 可用区域 = 主屏工作区（已排除任务栏）。
///
/// 两个大模式：按图标宽度 / 按行列数；
/// 每个模式下间距都可以是「自动」或「固定」：
///   自动 → 网格矩形铺满可用区域（间距吸收剩余空间）；
///   固定 → 网格可能小于可用区域，用五种对齐方式定位。
/// </summary>
public partial class DesktopLayoutSettings : ObservableObject
{
    [ObservableProperty]
    private DesktopIconLayoutMode _mode = DesktopIconLayoutMode.ByWidth;

    /// <summary>单元宽度（图标本体宽度，永远 1:1）</summary>
    [ObservableProperty]
    private double _cellWidth = 80;

    /// <summary>图标文字占几行（1~3）；单元高度 = 宽度 + 行数 × 行高</summary>
    [ObservableProperty]
    private int _labelLines = 2;

    /// <summary>单元间距取值方式</summary>
    [ObservableProperty]
    private GridSizeMode _gapMode = GridSizeMode.Fixed;

    /// <summary>单元间距（行、列共用；自动模式下由排布算法计算）</summary>
    [ObservableProperty]
    private double _gap = 16;

    /// <summary>按行列模式下的列数</summary>
    [ObservableProperty]
    private int _columns = 16;

    /// <summary>按行列模式下的行数</summary>
    [ObservableProperty]
    private int _rows = 8;

    /// <summary>网格矩形在可用区域内的对齐方式</summary>
    [ObservableProperty]
    private GridAlignment _alignment = GridAlignment.TopLeft;

    /// <summary>是否在图标下面显示名称</summary>
    [ObservableProperty]
    private bool _showIconLabels = true;

    #region 供界面绑定的派生属性

    [JsonIgnore] public bool IsFreeMode => Mode == DesktopIconLayoutMode.Free;
    [JsonIgnore] public bool IsGridMode => Mode != DesktopIconLayoutMode.Free;
    [JsonIgnore] public bool IsByWidthMode => Mode == DesktopIconLayoutMode.ByWidth;
    [JsonIgnore] public bool IsByCountMode => Mode == DesktopIconLayoutMode.ByRowsColumns;

    // ---- 界面可见性：只显示当前模式真正会用到的选项 ----

    /// <summary>间距：自由拖动不排布，用不到</summary>
    [JsonIgnore] public bool ShowGapSettings => Mode != DesktopIconLayoutMode.Free;

    /// <summary>列数 / 行数：只有按行列数模式用得到</summary>
    [JsonIgnore] public bool ShowRowsColumnsSettings => Mode == DesktopIconLayoutMode.ByRowsColumns;

    /// <summary>对齐方式：自动间距会把网格铺满，只有固定间距且不是自由拖动时才有效</summary>
    [JsonIgnore] public bool ShowAlignmentSettings =>
        Mode != DesktopIconLayoutMode.Free && GapMode == GridSizeMode.Fixed;

    [JsonIgnore]
    public bool GapAuto
    {
        get => GapMode == GridSizeMode.Auto;
        set
        {
            var mode = value ? GridSizeMode.Auto : GridSizeMode.Fixed;
            if (GapMode == mode) return;
            GapMode = mode;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public bool GapFixed => GapMode == GridSizeMode.Fixed;

    partial void OnModeChanged(DesktopIconLayoutMode value)
    {
        OnPropertyChanged(nameof(IsFreeMode));
        OnPropertyChanged(nameof(IsGridMode));
        OnPropertyChanged(nameof(IsByWidthMode));
        OnPropertyChanged(nameof(IsByCountMode));
        OnPropertyChanged(nameof(ShowGapSettings));
        OnPropertyChanged(nameof(ShowRowsColumnsSettings));
        OnPropertyChanged(nameof(ShowAlignmentSettings));
    }

    partial void OnGapModeChanged(GridSizeMode value)
    {
        OnPropertyChanged(nameof(GapAuto));
        OnPropertyChanged(nameof(GapFixed));
        OnPropertyChanged(nameof(ShowAlignmentSettings));
    }

    #endregion

    /// <summary>把另一份设置的值拷贝过来（加载布局时用，保持对象引用不变）。</summary>
    public void CopyFrom(DesktopLayoutSettings? other)
    {
        if (other == null) return;

        Mode = other.Mode;
        CellWidth = other.CellWidth;
        LabelLines = Math.Clamp(other.LabelLines, 1, 3);
        GapMode = other.GapMode;
        Gap = other.Gap;
        Columns = other.Columns;
        Rows = other.Rows;
        Alignment = other.Alignment;
        ShowIconLabels = other.ShowIconLabels;
    }

    public DesktopLayoutSettings Clone() => new()
    {
        Mode = Mode,
        CellWidth = CellWidth,
        LabelLines = LabelLines,
        GapMode = GapMode,
        Gap = Gap,
        Columns = Columns,
        Rows = Rows,
        Alignment = Alignment,
        ShowIconLabels = ShowIconLabels,
    };
}

