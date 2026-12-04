using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NewDesktop.Models;
using NewDesktop.Services;
using NewDesktop.Shell;
using NewDesktop.Shell.DragDrop;
using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using static NewDesktop.Behaviors.IconDragDropBehavior;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace NewDesktop.ViewModels;

/// <summary>
/// 主视图模型 - 管理系统所有实体。
/// 文件读取链路：缓存布局先渲染 → 后台枚举快照 → 增量对账 → watcher 实时更新。
/// </summary>
public partial class MainViewModel : ObservableObject, IDisposable
{
    [ObservableProperty]
    private ObservableCollection<BoxModel> _entities = new();

    [ObservableProperty]
    private BoxModel? _selectedEntity;

    [ObservableProperty]
    private ObservableCollection<IconModel> _icons = new();

    /// <summary>桌面图标网格布局设置</summary>
    [ObservableProperty]
    private DesktopLayoutSettings _settings = new();

    /// <summary>当前选中的桌面图标（用于单独设置宽度）</summary>
    [ObservableProperty]
    private IconModel? _selectedIcon;

    /// <summary>当前网格排布结果摘要</summary>
    [ObservableProperty]
    private string _gridSummary = "";

    private readonly string _defaultLayoutPath = LayoutStore.DefaultPath;
    private readonly LayoutStore _layoutStore = new();
    private readonly Dictionary<string, IconModel> _iconIndex = new(StringComparer.OrdinalIgnoreCase);

    private ThumbnailService? _thumbnails;
    private DesktopFileService? _desktopFiles;
    private DispatcherTimer? _saveDebounce;
    private readonly SemaphoreSlim _batchGate = new(1, 1);

    /// <summary>加载布局时暂时屏蔽“设置变化 → 立即重排/保存”</summary>
    private bool _suspendAutoApply;

    private bool _initialized;
    private int _rescanGate;
    private int _disposed;

    public MainViewModel()
    {
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        // 磁盘读取放到 InitializeAsync：先让窗口出来，再后台对账。
    }

    /// <summary>是否已经完成初始化（窗口重建时复用同一个 VM，不重复扫描）。</summary>
    public bool IsInitialized => _initialized;

    partial void OnSettingsChanged(DesktopLayoutSettings value)
    {
        if (value != null) value.PropertyChanged += OnSettingsPropertyChanged;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suspendAutoApply) return;

        // 换布局模式：旧格子作废，按新网格重新排
        if (e.PropertyName == nameof(DesktopLayoutSettings.Mode))
        {
            foreach (var icon in Icons)
            {
                icon.Model.CellColumn = -1;
                icon.Model.CellRow = -1;
            }
        }

        ApplyDesktopLayout();
        ScheduleSave();
    }

    // ------------------------------------------------------------------
    // 初始化与实时同步
    // ------------------------------------------------------------------

    /// <summary>
    /// 窗口 Loaded 后调用：先加载缓存布局并渲染，再后台枚举 + 对账。
    /// 幂等，资源管理器重启导致的窗口重建不会重复初始化。
    /// </summary>
    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        _thumbnails = new ThumbnailService(dispatcher);
        _thumbnails.ThumbnailReady += OnThumbnailReady;
        _thumbnails.Start();

        _suspendAutoApply = true;
        try
        {
            _layoutStore.LoadInto(Entities, Icons, this, Settings);
        }
        catch (Exception ex)
        {
            Log.Error("加载默认布局失败", ex);
        }
        finally
        {
            _suspendAutoApply = false;
        }

        RebuildIndex();
        ApplyDesktopLayout();

        // 缓存布局先出图：不用等枚举和 watcher，窗口第一帧就有图标。
        PrimeThumbnails();

        _desktopFiles = new DesktopFileService();
        _desktopFiles.BatchReady += OnDesktopBatch;
        _desktopFiles.RescanRequired += OnRescanRequired;
        _desktopFiles.Start();

        // 枚举与 FileId 读取都在后台；UI 线程只做集合增量。
        await RescanAsync();

        Log.Info($"初始化完成：{Icons.Count} 项，{watch.ElapsedMilliseconds} ms");
    }

    private async Task RescanAsync()
    {
        // 和 watcher 批次共用一把锁：枚举期间发生的新建/删除不会因为
        // “快照比事件旧”而把刚加进来的图标又删掉。
        await _batchGate.WaitAsync();
        try
        {
            List<DesktopItem> snapshot;
            try
            {
                snapshot = await Task.Run(() => DesktopEnumerator.Enumerate());
            }
            catch (Exception ex)
            {
                Log.Error("枚举桌面失败", ex);
                return;
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;

            await dispatcher.InvokeAsync(() => ApplySnapshot(snapshot), DispatcherPriority.Background);
        }
        finally
        {
            _batchGate.Release();
        }
    }

    private void OnRescanRequired()
    {
        if (Interlocked.Exchange(ref _rescanGate, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500); // watcher 溢出/目录刚变化时，给文件系统一点稳定时间
                await RescanAsync();
            }
            catch (Exception ex)
            {
                Log.Error("重新对账失败", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _rescanGate, 0);
            }
        });
    }

    /// <summary>全量快照对账：只动差异项，并且优先用文件 ID 识别重命名。</summary>
    /// <returns>是否产生了需要重排/落盘的差异。</returns>
    private bool ApplySnapshot(List<DesktopItem> snapshot)
    {
        var disk = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in snapshot) disk[item.Path] = item;

        var diskById = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in snapshot)
        {
            if (string.IsNullOrEmpty(item.FileId)) continue;
            diskById.TryAdd(item.FileId!, item);
        }

        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var availableRoots = new HashSet<string>(DesktopPaths.GetRoots(), StringComparer.OrdinalIgnoreCase);
        var changed = false;

        // 1) 跨重启重命名：旧路径不在了，但同一个文件 ID 出现在新路径上。
        foreach (var icon in AllIcons().ToList())
        {
            if (string.IsNullOrEmpty(icon.Path)) continue;
            if (disk.ContainsKey(icon.Path)) continue;
            if (!DesktopPaths.IsDesktopPath(icon.Path)) continue;
            if (string.IsNullOrEmpty(icon.Model.FileId)) continue;
            if (!diskById.TryGetValue(icon.Model.FileId!, out var item)) continue;
            if (claimed.Contains(item.Path)) continue;

            // 目标路径可能已经先被当成“新增”加进来了：优先保留老图标的位置。
            if (FindByPath(item.Path) is { } collision && !ReferenceEquals(collision, icon))
            {
                RemoveIcon(collision);
                changed = true;
            }

            MoveIcon(icon, item);
            claimed.Add(item.Path);
            changed = true;
        }

        // 2) 删除：桌面项以快照为准；外部项以路径是否还存在为准。
        foreach (var icon in AllIcons().ToList())
        {
            if (string.IsNullOrEmpty(icon.Path))
            {
                RemoveIcon(icon);
                changed = true;
                continue;
            }

            var root = DesktopPaths.FindRoot(icon.Path);
            if (root != null)
            {
                // 桌面根目录当前离线（网络盘/虚拟盘未挂载）：快照里没有它不代表文件被删了，
                // 此时保留布局，等目录恢复后再对账。
                if (!availableRoots.Contains(root)) continue;

                if (!disk.ContainsKey(icon.Path))
                {
                    RemoveIcon(icon);
                    changed = true;
                }
            }
            else if (!File.Exists(icon.Path) && !Directory.Exists(icon.Path))
            {
                RemoveIcon(icon);
                changed = true;
            }
        }

        // 3) 去重：同一个路径只保留第一份。
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var icon in AllIcons().ToList())
        {
            if (string.IsNullOrEmpty(icon.Path)) continue;
            if (!seen.Add(icon.Path))
            {
                RemoveIcon(icon);
                changed = true;
            }
        }

        // 4) 新增。
        foreach (var item in snapshot)
        {
            if (FindByPath(item.Path) is not null) continue;
            if (AddIcon(item) is not null) changed = true;
        }

        // 5) 刷新已有项的文件 ID / 时间戳 / 显示名。
        foreach (var icon in AllIcons().ToList())
        {
            if (string.IsNullOrEmpty(icon.Path)) continue;
            if (!disk.TryGetValue(icon.Path, out var item)) continue;

            if (!string.IsNullOrEmpty(item.FileId) &&
                !string.Equals(icon.Model.FileId, item.FileId, StringComparison.OrdinalIgnoreCase))
            {
                icon.Model.FileId = item.FileId;
                changed = true;
            }

            if (!string.Equals(icon.Model.Stamp, item.Stamp, StringComparison.Ordinal))
            {
                icon.Model.Stamp = item.Stamp;
                _thumbnails?.Invalidate(icon.Path);
                changed = true;
            }

            var displayName = DesktopPaths.GetDisplayName(icon.Path);
            if (!string.Equals(icon.Name, displayName, StringComparison.Ordinal))
            {
                icon.Name = displayName;
                changed = true;
            }
        }

        // 60 秒兜底/3 秒轮询在“没有差异”时不能反复重排和写盘。
        if (!changed) return false;

        ApplyDesktopLayout();
        ScheduleSave();
        PrimeThumbnails();
        return true;
    }

    /// <summary>watcher 的增量批次：元数据读取在后台线程，UI 线程只做集合增量。</summary>
    private async void OnDesktopBatch(DesktopBatch batch)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;

        try
        {
            // 串行处理，避免两批新增/删除交错导致索引和界面不一致。
            await _batchGate.WaitAsync();
            try
            {
                var prepared = await Task.Run(() => PrepareBatch(batch));
                if (Volatile.Read(ref _disposed) != 0) return;
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

                await dispatcher.InvokeAsync(() => ApplyBatch(prepared), DispatcherPriority.Background);
            }
            finally
            {
                _batchGate.Release();
            }
        }
        catch (Exception ex)
        {
            Log.Error("应用桌面变更失败", ex);
        }
    }

    private sealed record PreparedChange(DesktopChange Change, DesktopItem? Item);

    private sealed record PreparedRename(DesktopRename Rename, DesktopItem? Item);

    private sealed record PreparedBatch(IReadOnlyList<PreparedRename> Renames, IReadOnlyList<PreparedChange> Changes);

    private static PreparedBatch PrepareBatch(DesktopBatch batch)
    {
        var renames = new List<PreparedRename>(batch.Renames.Count);
        foreach (var rename in batch.Renames)
        {
            renames.Add(new PreparedRename(rename, DesktopItem.From(rename.NewPath)));
        }

        var changes = new List<PreparedChange>(batch.Changes.Count);
        foreach (var change in batch.Changes)
        {
            changes.Add(new PreparedChange(change,
                change.Kind == DesktopChangeKind.Deleted ? null : DesktopItem.From(change.Path)));
        }

        return new PreparedBatch(renames, changes);
    }

    private void ApplyBatch(PreparedBatch prepared)
    {
        var changed = false;

        foreach (var (rename, item) in prepared.Renames)
        {
            if (FindByPath(rename.OldPath) is not { } icon)
            {
                // 漏掉了 Created（例如从别的目录直接移入）：把新路径补上。
                if (item is { Exists: true } &&
                    DesktopPaths.IsDesktopPath(item.Path) &&
                    !DesktopPaths.IsIgnored(item.Path) &&
                    DesktopPaths.IsVisible(item.Attributes) &&
                    FindByPath(item.Path) is null &&
                    AddIcon(item) is not null)
                {
                    changed = true;
                }

                continue;
            }

            if (item is not { Exists: true } ||
                DesktopPaths.IsIgnored(item.Path) ||
                !DesktopPaths.IsVisible(item.Attributes))
            {
                RemoveIcon(icon);
                changed = true;
                continue;
            }

            // 目标路径上已有别的图标（覆盖式重命名）：撤掉旧的，保留当前图标的位置。
            if (FindByPath(item.Path) is { } collision && !ReferenceEquals(collision, icon))
            {
                RemoveIcon(collision);
            }

            MoveIcon(icon, item);
            changed = true;
        }

        foreach (var (change, item) in prepared.Changes)
        {
            switch (change.Kind)
            {
                case DesktopChangeKind.Deleted:
                    if (FindByPath(change.Path) is { } deleted)
                    {
                        RemoveIcon(deleted);
                        changed = true;
                    }

                    break;

                case DesktopChangeKind.Created:
                    if (FindByPath(change.Path) is not null) break;
                    if (item is not { Exists: true }) break;
                    if (!DesktopPaths.IsDesktopPath(item.Path)) break;
                    if (DesktopPaths.IsIgnored(item.Path)) break;
                    if (!DesktopPaths.IsVisible(item.Attributes)) break;
                    if (AddIcon(item) is not null) changed = true;
                    break;

                case DesktopChangeKind.Changed:
                    if (FindByPath(change.Path) is not { } changedIcon)
                    {
                        // 漏掉 Created 时，Changed 也可以把项补回来。
                        if (item is { Exists: true } &&
                            DesktopPaths.IsDesktopPath(item.Path) &&
                            !DesktopPaths.IsIgnored(item.Path) &&
                            DesktopPaths.IsVisible(item.Attributes) &&
                            AddIcon(item) is not null)
                        {
                            changed = true;
                        }

                        break;
                    }

                    if (item is not { Exists: true } ||
                        DesktopPaths.IsIgnored(item.Path) ||
                        !DesktopPaths.IsVisible(item.Attributes))
                    {
                        // 变成隐藏/系统项或已删除：Explorer 不显示，这里也移除。
                        RemoveIcon(changedIcon);
                        changed = true;
                        break;
                    }

                    if (!string.IsNullOrEmpty(item.FileId) &&
                        !string.Equals(changedIcon.Model.FileId, item.FileId, StringComparison.OrdinalIgnoreCase))
                    {
                        changedIcon.Model.FileId = item.FileId;
                        changed = true;
                    }

                    if (string.Equals(changedIcon.Model.Stamp, item.Stamp, StringComparison.Ordinal)) break;

                    changedIcon.Model.Stamp = item.Stamp;
                    _thumbnails?.Invalidate(changedIcon.Path);
                    _thumbnails?.Request(changedIcon.Path, item.Stamp, highPriority: true);
                    changed = true;
                    break;
            }
        }

        if (!changed) return;

        ApplyDesktopLayout();
        ScheduleSave();
        PrimeThumbnails();
    }

    private void MoveIcon(IconModel icon, DesktopItem item)
    {
        if (!string.IsNullOrEmpty(icon.Path)) _iconIndex.Remove(icon.Path);

        icon.Path = item.Path;
        icon.Name = DesktopPaths.GetDisplayName(item.Path);
        icon.Model.FileId = item.FileId;
        icon.Model.Stamp = item.Stamp;

        _iconIndex[item.Path] = icon;
        _thumbnails?.Request(item.Path, item.Stamp, highPriority: true);
    }

    private IconModel? AddIcon(DesktopItem item)
    {
        if (string.IsNullOrEmpty(item.Path)) return null;
        if (FindByPath(item.Path) is not null) return null;

        var (x, y) = InitialPosition();
        var icon = new Icon
        {
            Path = item.Path,
            Name = DesktopPaths.GetDisplayName(item.Path),
            FileId = item.FileId,
            Stamp = item.Stamp,
            X = x,
            Y = y,
            Stock = 1,
        };

        var model = new IconModel(icon);
        Icons.Add(model);
        _iconIndex[item.Path] = model;
        _thumbnails?.Request(item.Path, item.Stamp, highPriority: true);
        return model;
    }

    private void RemoveIcon(IconModel icon)
    {
        Icons.Remove(icon);
        foreach (var box in Entities)
        {
            box.IconModels.Remove(icon);
        }

        if (!string.IsNullOrEmpty(icon.Path)) _iconIndex.Remove(icon.Path);
    }

    private void RebuildIndex()
    {
        _iconIndex.Clear();
        foreach (var icon in AllIcons())
        {
            if (string.IsNullOrEmpty(icon.Path)) continue;
            _iconIndex.TryAdd(icon.Path, icon);
        }
    }

    private IEnumerable<IconModel> AllIcons()
        => Icons.Concat(Entities.SelectMany(box => box.IconModels));

    private IconModel? FindByPath(string? path)
        => !string.IsNullOrEmpty(path) && _iconIndex.TryGetValue(path!, out var icon) ? icon : null;

    private (double X, double Y) InitialPosition()
    {
        // 网格模式：位置由布局引擎统一计算。
        if (Settings.Mode != DesktopIconLayoutMode.Free) return (0, 0);

        var area = SystemParameters.WorkArea;
        var occupied = AllIcons().Select(i => (i.X, i.Y)).ToList();

        for (var y = 24d; y < area.Height - 72; y += 96)
        {
            for (var x = 24d; x < area.Width - 72; x += 80)
            {
                if (occupied.Any(p => Math.Abs(p.X - x) < 40 && Math.Abs(p.Y - y) < 48)) continue;
                return (x, y);
            }
        }

        var offset = 24 + Icons.Count % 8 * 16;
        return (offset, offset);
    }

    private void PrimeThumbnails()
    {
        foreach (var icon in AllIcons())
        {
            if (string.IsNullOrEmpty(icon.Path)) continue;
            _thumbnails?.Request(icon.Path, icon.Model.Stamp);
        }
    }

    private void OnThumbnailReady(string path, ImageSource image, bool final)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!_iconIndex.TryGetValue(path, out var icon)) return;
        if (final || icon.JumboIcon == null) icon.JumboIcon = image;
    }

    // ------------------------------------------------------------------
    // 保存
    // ------------------------------------------------------------------

    private void ScheduleSave()
    {
        if (_suspendAutoApply) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;

        if (_saveDebounce == null)
        {
            _saveDebounce = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(800),
            };
            _saveDebounce.Tick += (_, _) =>
            {
                _saveDebounce?.Stop();
                SaveLayout(_defaultLayoutPath);
            };
        }

        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    /// <summary>退出/窗口关闭时立即落盘。</summary>
    public void FlushSave()
    {
        _saveDebounce?.Stop();
        SaveLayout(_defaultLayoutPath);
    }

    [RelayCommand]
    private void SaveLayout(string path)
        => SaveLoadService.SaveLayout(path, Entities, Icons, Settings, showErrors: false);

    private void LoadLayoutFrom(string path, bool showErrors)
    {
        _suspendAutoApply = true;
        try
        {
            SaveLoadService.LoadLayout(path, Entities, Icons, this, Settings, showErrors);
            RebuildIndex();
            ApplyDesktopLayout();
            PrimeThumbnails();
        }
        finally
        {
            _suspendAutoApply = false;
        }

        ScheduleSave();
    }

    // ------------------------------------------------------------------
    // 布局
    // ------------------------------------------------------------------

    /// <summary>按当前设置重新计算所有桌面图标的网格位置</summary>
    [RelayCommand]
    public void ApplyDesktopLayout()
    {
        if (Icons.Count == 0)
        {
            GridSummary = "暂无图标";
            return;
        }

        var workArea = SystemParameters.WorkArea;

        // 系统勾了「自动排列图标」：网格一律紧凑排列，不留空位
        if (!Settings.IsFreeMode && DesktopAttacher.IsAutoArrangeEnabled())
        {
            foreach (var icon in Icons)
            {
                icon.Model.CellColumn = -1;
                icon.Model.CellRow = -1;
            }
        }

        var plan = GridLayoutEngine.Apply(Icons, Settings, new Size(workArea.Width, workArea.Height));

        if (!plan.IsValid)
        {
            GridSummary = $"自由拖动 ｜ 单元 {plan.CellWidth:0.#} × {plan.CellHeight:0.#}";
            return;
        }

        var modeName = Settings.Mode == DesktopIconLayoutMode.ByWidth ? "按宽度" : "按行列数";
        var gapName = Settings.GapMode == GridSizeMode.Auto ? "自动" : "固定";
        var summary = $"{modeName} ｜ {plan.Columns} 列 × {plan.Rows} 行 ｜ 单元 {plan.CellWidth:0.#} × {plan.CellHeight:0.#} ｜ 间距 {gapName} {plan.GapX:0.#} / {plan.GapY:0.#} ｜ 起点 ({plan.OffsetX:0.#}, {plan.OffsetY:0.#})";

        if (plan.Shrunk)
        {
            summary += $" ｜ 宽度按可用区域收缩（设定 {plan.RequestedCellWidth:0.#}）";
        }

        if (plan.Overflowed)
        {
            summary += " ｜ 图标超过一屏容量，已往下补行";
        }

        GridSummary = summary;
    }

    // ------------------------------------------------------------------
    // 命令
    // ------------------------------------------------------------------

    [RelayCommand]
    private void NewBox(NewBoxData selectedItems)
    {
        var shelf = new Box
        {
            X = selectedItems.Position.X,
            Y = selectedItems.Position.Y,
            Height = selectedItems.Size.X,
            Width = selectedItems.Size.Y,
            Name = $"盒子{Enumerable.OfType<BoxModel>(Entities).Count() + 1}",
        };
        Entities.Add(new BoxModel(shelf, this));
        ScheduleSave();
    }

    [RelayCommand]
    private void RightClick(IList selectedItems)
    {
        if (selectedItems == null) return;

        var items = selectedItems
            .Cast<IconModel>()
            .Where(icon => !string.IsNullOrEmpty(icon.Path) && (File.Exists(icon.Path) || Directory.Exists(icon.Path)))
            .Select(i => i.Path)
            .ToArray();

        if (items.Length == 0) return;

        var mousePosition = System.Windows.Forms.Control.MousePosition;
        var mousePoint = new Point(mousePosition.X, mousePosition.Y);

        var mainWindow = Application.Current.MainWindow;
        var handle = new WindowInteropHelper(mainWindow).Handle;

        DesktopAttacher.ShowContextMenu(items, mousePoint, handle);
    }

    [RelayCommand]
    private void AddShelf()
    {
        var shelf = new Box
        {
            X = Random.Shared.Next(0, 800),
            Y = Random.Shared.Next(0, 600),
            Name = $"盒子{Enumerable.OfType<BoxModel>(Entities).Count() + 1}",
        };
        Entities.Add(new BoxModel(shelf, this));
        ScheduleSave();
    }

    [RelayCommand]
    private void RemoveShelf(BoxModel? Selected)
    {
        Selected ??= SelectedEntity;
        if (Selected != null) Entities.Remove(Selected);
        ScheduleSave();
    }

    [RelayCommand]
    private void AddProduct()
    {
        var product = new Icon
        {
            X = Random.Shared.Next(0, 800),
            Y = Random.Shared.Next(0, 600),
            Name = $"控件{Enumerable.OfType<IconModel>(Icons).Count() + 1}",
            Stock = Random.Shared.Next(0, 600),
        };
        Icons.Add(new IconModel(product));
        ScheduleSave();
    }

    [RelayCommand]
    private void OpenBoxSettings()
    {
        var settingsWindow = new SettingsWindow(this);
        settingsWindow.ShowDialog();
    }

    [RelayCommand]
    private void ExportLayout()
    {
        var saveFileDialog = new SaveFileDialog
        {
            Filter = "JSON 文件 (*.json)|*.json",
            DefaultExt = ".json",
            FileName = "桌面布局.json",
        };

        if (saveFileDialog.ShowDialog() == true) SaveLayout(saveFileDialog.FileName);
    }

    [RelayCommand]
    private void ImportLayout()
    {
        var openFileDialog = new OpenFileDialog
        {
            Filter = "JSON 文件 (*.json)|*.json",
            DefaultExt = ".json",
        };

        if (openFileDialog.ShowDialog() == true)
        {
            LoadLayoutFrom(openFileDialog.FileName, showErrors: true);
        }
    }

    [RelayCommand]
    private void LoadLayout(string path) => LoadLayoutFrom(path, showErrors: true);

    [RelayCommand]
    private void HandleDrop(DropCommandData dropData)
    {
        if (dropData.sender is not ListView targetListView) return;
        if (!dropData.e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        var canvas = FindVisualChild<Canvas>(targetListView);
        if (canvas == null) return;

        var dropPosition = dropData.e.GetPosition(canvas);
        var dropX = Math.Round((dropPosition.X - 32) / 64) * 64;
        var dropY = Math.Round((dropPosition.Y - 40) / 80) * 80;

        if (dropData.e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;

        for (var index = 0; index < files.Length; index++)
        {
            var file = files[index];
            if (FindByPath(file) is not null) continue;

            var item = DesktopItem.From(file);
            if (!item.Exists) continue;

            var icon = new Icon
            {
                X = dropX + index * 16,
                Y = dropY + index * 16,
                Name = DesktopPaths.GetDisplayName(file),
                Path = item.Path,
                FileId = item.FileId,
                Stamp = item.Stamp,
                Stock = 1,
            };

            var model = new IconModel(icon);
            Icons.Add(model);
            _iconIndex[item.Path] = model;
            _thumbnails?.Request(item.Path, item.Stamp, highPriority: true);
        }

        ApplyDesktopLayout();
        ScheduleSave();
    }

    // ------------------------------------------------------------------
    // 原生拖放落点
    // ------------------------------------------------------------------

    /// <summary>
    /// 桌面内部拖动。
    /// 网格模式（按宽度 / 按行列）：图标一律吸附到格子，落到已占用的格子就与对方互换位置；
    /// 只有在系统勾了「自动排列图标」时，才按落点补位、整体重排。
    /// 自由拖动模式：不套网格，像素级随便放（对应系统关掉「将图标与网格对齐」）。
    /// </summary>
    internal void PlaceIcons(DragSession session, Point dropPoint)
    {
        var icons = session.Icons.Where(Icons.Contains).ToList();
        if (icons.Count == 0) return;

        var area = SystemParameters.WorkArea;
        var areaSize = new Size(area.Width, area.Height);

        // ---- 自由拖动：像素级定位，不吸附 ----
        if (Settings.IsFreeMode)
        {
            var primary = session.Primary;
            var dx = dropPoint.X - session.GrabOffset.X - primary.X;
            var dy = dropPoint.Y - session.GrabOffset.Y - primary.Y;

            foreach (var icon in icons)
            {
                var maxX = Math.Max(0, area.Width - icon.CellWidth);
                var maxY = Math.Max(0, area.Height - icon.CellHeight);

                icon.X = Math.Clamp(icon.X + dx, 0, maxX);
                icon.Y = Math.Clamp(icon.Y + dy, 0, maxY);
            }

            ScheduleSave();
            return;
        }

        // ---- 网格模式：先拿到网格几何（不改坐标） ----
        var plan = GridLayoutEngine.Apply(Icons, Settings, areaSize, applyPositions: false);
        if (!plan.IsValid)
        {
            ApplyDesktopLayout();
            return;
        }

        // 自动排列图标：先清空格子记录，按落点插入列表，再整体紧凑重排
        if (DesktopAttacher.IsAutoArrangeEnabled())
        {
            foreach (var icon in Icons)
            {
                icon.Model.CellColumn = -1;
                icon.Model.CellRow = -1;
            }

            var insertAt = IndexFromPoint(plan, dropPoint, Math.Max(0, Icons.Count - icons.Count));
            foreach (var icon in icons.OrderBy(i => Icons.IndexOf(i)).ToList())
            {
                var oldIndex = Icons.IndexOf(icon);
                if (oldIndex < 0) continue;

                var newIndex = Math.Clamp(insertAt, 0, Icons.Count - 1);
                Icons.Move(oldIndex, newIndex);
                insertAt = Math.Min(insertAt + 1, Icons.Count - 1);
            }

            ApplyDesktopLayout();
            ScheduleSave();
            return;
        }

        // 没有自动排列：占住落点那一格；那格有别的图标就互换，别的图标不动
        SnapToCell(plan, session, icons, dropPoint);

        ApplyDesktopLayout();
        ScheduleSave();
    }

    /// <summary>把拖动的图标按中心点吸附到最近的格子；目标格被占时与之交换位置。</summary>
    private void SnapToCell(DesktopGridPlan plan, DragSession session, List<IconModel> icons, Point dropPoint)
    {
        var (column, row) = CellFromPoint(plan, dropPoint, session.GrabOffset);

        if (icons.Count == 1)
        {
            var icon = icons[0];
            var oldColumn = icon.Model.CellColumn;
            var oldRow = icon.Model.CellRow;

            if (oldColumn == column && oldRow == row) return;

            var occupant = Icons.FirstOrDefault(o =>
                !ReferenceEquals(o, icon) && o.Model.CellColumn == column && o.Model.CellRow == row);

            if (occupant != null && oldColumn >= 0 && oldRow >= 0)
            {
                occupant.Model.CellColumn = oldColumn;
                occupant.Model.CellRow = oldRow;
            }

            icon.Model.CellColumn = column;
            icon.Model.CellRow = row;
            return;
        }

        // 多选拖动：整组按格子平移，撞上别的图标就让对方占自己的旧格
        var group = new HashSet<IconModel>(icons);
        var oldCells = icons.ToDictionary(i => i, i => (Column: i.Model.CellColumn, Row: i.Model.CellRow));

        var deltaColumn = column - session.Primary.Model.CellColumn;
        var deltaRow = row - session.Primary.Model.CellRow;

        foreach (var icon in icons)
        {
            var old = oldCells[icon];
            var newColumn = Math.Clamp(old.Column + deltaColumn, 0, Math.Max(0, plan.Columns - 1));
            var newRow = Math.Clamp(old.Row + deltaRow, 0, Math.Max(0, plan.Rows - 1));

            var blocker = Icons.FirstOrDefault(o =>
                !group.Contains(o) && o.Model.CellColumn == newColumn && o.Model.CellRow == newRow);

            if (blocker != null && old.Column >= 0 && old.Row >= 0)
            {
                blocker.Model.CellColumn = old.Column;
                blocker.Model.CellRow = old.Row;
            }

            icon.Model.CellColumn = newColumn;
            icon.Model.CellRow = newRow;
        }
    }

    /// <summary>落点（图标中心）落在哪一格。</summary>
    private static (int Column, int Row) CellFromPoint(DesktopGridPlan plan, Point dropPoint, Point grabOffset = default)
    {
        var cellW = Math.Max(1, plan.CellWidth + plan.GapX);
        var cellH = Math.Max(1, plan.CellHeight + plan.GapY);

        // 落点减去抓取偏移 = 图标左上角；再挪半个格子就是图标中心
        var centerX = dropPoint.X - grabOffset.X + plan.CellWidth / 2;
        var centerY = dropPoint.Y - grabOffset.Y + plan.CellHeight / 2;

        var column = (int)Math.Floor((centerX - plan.OffsetX) / cellW);
        var row = (int)Math.Floor((centerY - plan.OffsetY) / cellH);

        return (Math.Clamp(column, 0, Math.Max(0, plan.Columns - 1)),
                Math.Clamp(row, 0, Math.Max(0, plan.Rows - 1)));
    }

    /// <summary>拖进来的新图标从落点那一格开始找空位。</summary>
    private void PlaceNewIconsAt(DesktopGridPlan plan, List<IconModel> added, Point dropPoint)
    {
        var occupied = new HashSet<(int Column, int Row)>();
        foreach (var icon in Icons)
        {
            if (icon.Model.CellColumn >= 0 && icon.Model.CellRow >= 0)
                occupied.Add((icon.Model.CellColumn, icon.Model.CellRow));
        }

        var (column, row) = CellFromPoint(plan, dropPoint);
        var cursor = column * Math.Max(1, plan.Rows) + row;
        var capacity = Math.Max(1, plan.Columns * plan.Rows);

        foreach (var icon in added)
        {
            while (cursor < capacity && occupied.Contains((cursor / Math.Max(1, plan.Rows), cursor % Math.Max(1, plan.Rows))))
                cursor++;

            if (cursor >= capacity)
            {
                icon.Model.CellColumn = -1;
                icon.Model.CellRow = -1;
                continue;
            }

            var cellColumn = cursor / Math.Max(1, plan.Rows);
            var cellRow = cursor % Math.Max(1, plan.Rows);
            icon.Model.CellColumn = cellColumn;
            icon.Model.CellRow = cellRow;
            occupied.Add((cellColumn, cellRow));
            cursor++;
        }
    }

    /// <summary>文件被移走后，同步移除对应图标（包括盒子里的引用）。</summary>
    public void RemoveIconsByPaths(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (FindByPath(path) is { } icon) RemoveIcon(icon);
        }

        ScheduleSave();
    }

    /// <summary>外部拖入桌面：在落点附近补图标。</summary>
    public void AddDroppedPathsAt(IEnumerable<string> paths, Point dropPoint)
    {
        var added = new List<IconModel>();
        var offset = 0;

        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path) && !Directory.Exists(path)) continue;

            if (FindByPath(path) is { } existing)
            {
                if (Settings.IsFreeMode)
                {
                    existing.X = dropPoint.X + offset * 16;
                    existing.Y = dropPoint.Y + offset * 16;
                }

                offset++;
                continue;
            }

            var item = DesktopItem.From(path);
            if (!item.Exists) continue;
            if (DesktopPaths.IsIgnored(item.Path)) continue;

            var model = AddIconAt(item, dropPoint.X + offset * 16, dropPoint.Y + offset * 16);
            if (model == null) continue;

            added.Add(model);
            offset++;
        }

        if (added.Count > 0)
        {
            if (Settings.IsFreeMode)
            {
                var area = SystemParameters.WorkArea;
                foreach (var icon in added)
                {
                    icon.X = Math.Clamp(icon.X, 0, Math.Max(0, area.Width - icon.CellWidth));
                    icon.Y = Math.Clamp(icon.Y, 0, Math.Max(0, area.Height - icon.CellHeight));
                }
            }
            else
            {
                var plan = GridLayoutEngine.Apply(Icons, Settings,
                    new Size(SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height), applyPositions: false);

                if (plan.IsValid) PlaceNewIconsAt(plan, added, dropPoint);
            }
        }

        ApplyDesktopLayout();
        ScheduleSave();
    }

    public void MoveIconToBox(BoxModel box, IconModel icon)
    {
        if (box == null || icon == null) return;
        if (box.IconModels.Contains(icon)) return;

        if (Icons.Remove(icon))
        {
            // 从桌面移入盒子：图标对象换到盒子的集合里。
        }
        else
        {
            // 从一个盒子移到另一个盒子：先从原盒子摘掉，否则会同时存在于两个盒子。
            var owner = Entities.FirstOrDefault(b => !ReferenceEquals(b, box) && b.IconModels.Contains(icon));
            if (owner == null) return;
            owner.IconModels.Remove(icon);
        }

        // 关键：盒子里图标仍然要留在路径索引里。
        // 否则下一次全量对账时 FindByPath 找不到它，会把它当成“桌面上新出现的文件”
        // 再 AddIcon 一份，表现就是桌面上多出一个和盒子里完全相同的图标。
        if (!string.IsNullOrEmpty(icon.Path)) _iconIndex[icon.Path] = icon;

        box.IconModels.Add(icon);
        ScheduleSave();
    }

    public void CopyIconToBox(BoxModel box, IconModel icon)
    {
        var copy = new Icon
        {
            Name = icon.Name,
            Path = icon.Path,
            FileId = icon.Model.FileId,
            Stamp = icon.Model.Stamp,
            Stock = icon.Stock,
            X = 0,
            Y = 0,
        };

        var model = new IconModel(copy) { JumboIcon = icon.JumboIcon };
        box.IconModels.Add(model);
        ScheduleSave();
    }

    public void AddPathsToBox(BoxModel box, IEnumerable<string> paths)
    {
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path) && !Directory.Exists(path)) continue;

            var icon = new Icon
            {
                Name = DesktopPaths.GetDisplayName(path),
                Path = path,
                X = 0,
                Y = 0,
                Stock = 1,
            };

            var model = new IconModel(icon) { JumboIcon = IconGet.GetThumbnail(path) };
            box.IconModels.Add(model);
        }

        ScheduleSave();
    }

    public void MarkDesktopChanged() => ScheduleSave();

    private IconModel? AddIconAt(DesktopItem item, double x, double y)
    {
        if (FindByPath(item.Path) is not null) return null;

        var icon = new Icon
        {
            Path = item.Path,
            Name = DesktopPaths.GetDisplayName(item.Path),
            FileId = item.FileId,
            Stamp = item.Stamp,
            X = x,
            Y = y,
            Stock = 1,
        };

        var model = new IconModel(icon);
        Icons.Add(model);
        _iconIndex[item.Path] = model;
        _thumbnails?.Request(item.Path, item.Stamp, highPriority: true);
        return model;
    }

    private static int IndexFromPoint(DesktopGridPlan plan, Point point, int maxIndex)
    {
        var cellW = Math.Max(1, plan.CellWidth + plan.GapX);
        var cellH = Math.Max(1, plan.CellHeight + plan.GapY);

        var column = (int)Math.Floor((point.X - plan.OffsetX) / cellW);
        var row = (int)Math.Floor((point.Y - plan.OffsetY) / cellH);

        column = Math.Clamp(column, 0, Math.Max(0, plan.Columns - 1));
        row = Math.Clamp(row, 0, Math.Max(0, plan.Rows - 1));

        var index = column * Math.Max(1, plan.Rows) + row;
        return Math.Clamp(index, 0, Math.Max(0, maxIndex));
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T result) return result;

            var descendant = FindVisualChild<T>(child);
            if (descendant != null) return descendant;
        }

        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _saveDebounce?.Stop();
        _desktopFiles?.Dispose();
        _thumbnails?.Dispose();
    }
}

