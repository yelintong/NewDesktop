using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NewDesktop.Models;

/// <summary>
/// 图标数据模型
/// </summary>
public partial class Icon : PositionedObject
{
    [ObservableProperty]
    //[NotifyPropertyChangedFor(nameof(DisplayName))] // 当名称变化时通知显示名称
    private string _name = "未命名商品";

    [ObservableProperty]
    private int _stock = 200;
    
    [ObservableProperty]
    //[NotifyPropertyChangedFor(nameof(DisplayName))] // 当名称变化时通知显示名称
    private string _path = "";

    /// <summary>NTFS 文件 ID（卷序列号:文件索引），用于跨重启识别重命名。</summary>
    [ObservableProperty]
    private string? _fileId;

    /// <summary>内容标记（修改时间 + 大小），用于判断缩略图是否需要失效。</summary>
    [ObservableProperty]
    private string _stamp = "";

    /// <summary>
    /// 是否被用户拖到了自由位置：为 true 时网格布局不再把它吸附回格子，
    /// 只有资源管理器勾选「自动排列图标」时才会清掉并重新补位。
    /// </summary>
    [ObservableProperty]
    private bool _freelyPlaced;

    /// <summary>所在网格列（-1 = 还没分配，布局时补进第一个空格）</summary>
    [ObservableProperty]
    private int _cellColumn = -1;

    /// <summary>所在网格行（-1 = 还没分配）</summary>
    [ObservableProperty]
    private int _cellRow = -1;
}