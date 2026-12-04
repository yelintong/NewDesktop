using System.Windows;
using NewDesktop.Models;
using NewDesktop.ViewModels;

namespace NewDesktop.Services;

/// <summary>一次网格排布的计算结果，用于界面展示与调试</summary>
public sealed class DesktopGridPlan
{
    public bool IsValid { get; init; }
    public int Columns { get; init; }
    public int Rows { get; init; }
    public double CellWidth { get; init; }
    public double CellHeight { get; init; }
    public double GapX { get; init; }
    public double GapY { get; init; }
    public double BlockWidth { get; init; }
    public double BlockHeight { get; init; }
    public double OffsetX { get; init; }
    public double OffsetY { get; init; }

    /// <summary>用户设定的宽度（可能与实际使用值不同：按行列模式下放不下会收缩）</summary>
    public double RequestedCellWidth { get; init; }

    /// <summary>实际宽度被收缩过</summary>
    public bool Shrunk { get; init; }

    /// <summary>网格能容纳的图标数量</summary>
    public int Capacity => Columns * Rows;

    /// <summary>图标数量超过一屏容量（会有图标排到屏幕外）</summary>
    public bool Overflowed { get; init; }
}

/// <summary>
/// 桌面图标网格布局引擎。可用区域由调用方传入（主屏工作区，已排除任务栏）。
///
/// 两个大模式，每个模式都有「自动 / 固定」两种间距：
///
/// A. 按图标宽度（宽度是指定值，图标 1:1；单元高度 = 宽度 + 文字行数 × 16）
///    - 间距固定：由宽度、间距算出能放几列几行；网格一般小于可用区域 → 五种对齐方式定位
///    - 间距自动：先按约 1/8 单元宽作为基准间距挑出能放几列几行，
///      再把剩余宽度/高度全部摊进间距 → 网格正好铺满可用区域
///
/// B. 按行列数（列数、行数是指定值）
///    - 间距固定：间距定死，单元宽度按可用区域反推（超过用户宽度时收缩）；网格可能小于区域 → 对齐
///    - 间距自动：单元宽度用设定值（放不下才收缩），剩余空间摊进间距 → 网格正好铺满
///
/// 排列顺序为列优先（先竖着排满一列再下一列），与资源管理器桌面一致。
/// </summary>
public static class GridLayoutEngine
{
    public const double MinCellWidth = 24;

    /// <summary>图标文字单行高度（DIP）：字号 12 × 4/3 = 16，与 IconLabel 保持一致</summary>
    public const double LabelLineHeight = 16;

    /// <summary>自动间距时，用单元宽度的 12.5% 作为基准间距来挑选行列数</summary>
    private const double AutoGapRatio = 0.125;

    /// <param name="applyPositions">
    /// false 时只算格子尺寸/行列/间距/起点，不改动图标的 X/Y —— 拖拽时用它先拿到网格块范围。
    /// </param>
    public static DesktopGridPlan Apply(
        IList<IconModel> icons, DesktopLayoutSettings settings, Size area, bool applyPositions = true)
    {
        double areaW = Math.Max(1, area.Width);
        double areaH = Math.Max(1, area.Height);

        // 文字高度按行数算：显示文字时 = 行数 × 行高，关掉文字就是 0
        int labelLines = Math.Clamp(settings.LabelLines, 1, 3);
        double textH = settings.ShowIconLabels ? labelLines * LabelLineHeight : 0;

        double requestedW = Math.Max(MinCellWidth, settings.CellWidth);
        double w = requestedW;
        double h = w + textH;

        if (icons.Count == 0)
        {
            return new DesktopGridPlan { IsValid = false, CellWidth = w, CellHeight = h, RequestedCellWidth = requestedW };
        }

        // 自由摆放：只同步渲染尺寸，不动位置
        if (settings.Mode == DesktopIconLayoutMode.Free)
        {
            if (applyPositions)
            {
                foreach (var icon in icons)
                {
                    icon.CellWidth = w;
                    icon.CellHeight = h;
                    icon.IconSide = w;
                }
            }

            return new DesktopGridPlan
            {
                IsValid = false,
                CellWidth = w,
                CellHeight = h,
                RequestedCellWidth = requestedW,
            };
        }

        int cols;
        int rows;
        double gx;
        double gy;
        bool shrunk = false;

        if (settings.Mode == DesktopIconLayoutMode.ByWidth)
        {
            if (settings.GapMode == GridSizeMode.Fixed)
            {
                // 宽度、间距都固定：算出能放几个，网格小于可用区域
                gx = gy = Math.Max(0, settings.Gap);
                cols = ColumnsThatFit(areaW, w, gx);
                rows = RowsThatFit(areaH, h, gy);
            }
            else
            {
                // 宽度固定、间距自动：先按基准间距挑行列数，再把剩余空间全摊进间距
                cols = ColumnsThatFit(areaW, w, Math.Max(AutoGapRatio * w, 4));
                rows = RowsThatFit(areaH, h, Math.Max(AutoGapRatio * h, 4));
                gx = cols > 1 ? Math.Max(0, (areaW - cols * w) / (cols - 1)) : 0;
                gy = rows > 1 ? Math.Max(0, (areaH - rows * h) / (rows - 1)) : 0;
            }
        }
        else // ByRowsColumns
        {
            cols = Math.Clamp(settings.Columns, 1, 400);
            rows = Math.Clamp(settings.Rows, 1, 400);

            if (settings.GapMode == GridSizeMode.Fixed)
            {
                gx = gy = Math.Max(0, settings.Gap);
                double maxW = MaxCellWidth(areaW, areaH, cols, rows, gx, gy, textH);
                if (maxW >= MinCellWidth && w > maxW + 0.01)
                {
                    w = maxW;
                    h = w + textH;
                    shrunk = true;
                }
            }
            else
            {
                // 行列固定、间距自动：宽度用设定值（放不下才收缩），剩余空间摊进间距
                double maxW = MaxCellWidth(areaW, areaH, cols, rows, 0, 0, textH);
                if (maxW >= MinCellWidth && w > maxW + 0.01)
                {
                    w = maxW;
                    h = w + textH;
                    shrunk = true;
                }

                gx = cols > 1 ? Math.Max(0, (areaW - cols * w) / (cols - 1)) : 0;
                gy = rows > 1 ? Math.Max(0, (areaH - rows * h) / (rows - 1)) : 0;
            }
        }

        // 图标数量超过一屏容量时补行（多出来的会排到屏幕下方）
        bool overflowed = false;
        if (icons.Count > cols * rows)
        {
            rows = (int)Math.Ceiling(icons.Count / (double)cols);
            overflowed = true;
        }

        double blockW = cols * w + Math.Max(0, cols - 1) * gx;
        double blockH = rows * h + Math.Max(0, rows - 1) * gy;

        // 每个图标占哪一格：已记录的格子保留（拖动留下的空格不会被挤掉），新图标补进第一个空格
        var cells = AssignCells(icons, cols, rows);

        // 对齐看的是「图标实际占用的矩形」，不是整个容量（空格子不该把图标推歪）
        int usedCols = 1;
        int usedRows = 1;
        foreach (var (col, row) in cells)
        {
            if (col + 1 > usedCols) usedCols = col + 1;
            if (row + 1 > usedRows) usedRows = row + 1;
        }

        usedCols = Math.Min(usedCols, cols);
        usedRows = Math.Min(usedRows, rows);

        double usedW = usedCols * w + Math.Max(0, usedCols - 1) * gx;
        double usedH = usedRows * h + Math.Max(0, usedRows - 1) * gy;

        // 自动间距已经把网格铺满，没有对齐可言；固定间距才按对齐方式摆
        var (ox, oy) = settings.GapMode == GridSizeMode.Auto
            ? (0, 0)
            : ComputeOffset(settings.Alignment, areaW, areaH, usedW, usedH);

        if (applyPositions)
        {
            for (int i = 0; i < icons.Count; i++)
            {
                var (col, row) = cells[i];

                icons[i].CellWidth = w;
                icons[i].CellHeight = h;
                icons[i].IconSide = w;
                icons[i].Model.CellColumn = col;
                icons[i].Model.CellRow = row;

                icons[i].X = ox + col * (w + gx);
                icons[i].Y = oy + row * (h + gy);
            }
        }

        return new DesktopGridPlan
        {
            IsValid = true,
            Columns = cols,
            Rows = rows,
            CellWidth = w,
            CellHeight = h,
            RequestedCellWidth = requestedW,
            Shrunk = shrunk,
            GapX = gx,
            GapY = gy,
            BlockWidth = blockW,
            BlockHeight = blockH,
            OffsetX = ox,
            OffsetY = oy,
            Overflowed = overflowed,
        };
    }

    /// <summary>
    /// 给每个图标分配格子（列优先）。有格子的保留，没格子的补进第一个空格；
    /// 只要有一个格子超出了当前网格（改了行列/宽度），就整体重排，避免半新半旧的乱局。
    /// </summary>
    private static (int Col, int Row)[] AssignCells(IList<IconModel> icons, int cols, int rows)
    {
        int capacity = Math.Max(1, cols * rows);
        var cells = new (int Col, int Row)[icons.Count];
        var occupied = new bool[capacity];

        bool repack = false;
        for (int i = 0; i < icons.Count; i++)
        {
            int col = icons[i].Model.CellColumn;
            int row = icons[i].Model.CellRow;

            if (col < 0 || row < 0)
            {
                cells[i] = (-1, -1);
                continue;
            }

            int index = col * rows + row;
            if (col >= cols || row >= rows || index >= capacity || occupied[index])
            {
                repack = true;
                break;
            }

            occupied[index] = true;
            cells[i] = (col, row);
        }

        if (repack)
        {
            Array.Clear(occupied);
            for (int i = 0; i < cells.Length; i++) cells[i] = (-1, -1);
        }

        int scan = 0;
        for (int i = 0; i < icons.Count; i++)
        {
            if (cells[i].Col >= 0) continue;

            while (scan < capacity && occupied[scan]) scan++;
            if (scan >= capacity)
            {
                cells[i] = (0, 0);
                continue;
            }

            occupied[scan] = true;
            cells[i] = (scan / rows, scan % rows);
            scan++;
        }

        return cells;
    }

    private static int ColumnsThatFit(double areaW, double cellW, double gap)
    {
        gap = Math.Max(0, gap);
        return Math.Max(1, (int)Math.Floor((areaW + gap) / (cellW + gap)));
    }

    private static int RowsThatFit(double areaH, double cellH, double gap)
    {
        gap = Math.Max(0, gap);
        return Math.Max(1, (int)Math.Floor((areaH + gap) / (cellH + gap)));
    }

    /// <summary>在给定行列与间距下，单元宽度最大能有多大（同时受宽、高两个方向限制）</summary>
    private static double MaxCellWidth(
        double areaW, double areaH, int cols, int rows, double gx, double gy, double textH)
    {
        double byWidth = (areaW - Math.Max(0, cols - 1) * gx) / cols;
        double byHeight = (areaH - Math.Max(0, rows - 1) * gy - rows * textH) / rows;
        return Math.Min(byWidth, byHeight);
    }

    private static (double X, double Y) ComputeOffset(
        GridAlignment alignment, double areaW, double areaH, double blockW, double blockH)
    {
        double x = alignment switch
        {
            GridAlignment.TopRight or GridAlignment.BottomRight => areaW - blockW,
            GridAlignment.Center => (areaW - blockW) / 2,
            _ => 0,
        };

        double y = alignment switch
        {
            GridAlignment.BottomLeft or GridAlignment.BottomRight => areaH - blockH,
            GridAlignment.Center => (areaH - blockH) / 2,
            _ => 0,
        };

        return (Math.Max(0, x), Math.Max(0, y));
    }
}
