using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace NewDesktop.Services;

/// <summary>
/// 两级缩略图：
///   1) 类型图标（SHGetFileInfo，便宜，先让格子有东西）
///   2) 真实缩略图（IShellItemImageFactory，后台 STA + 超时 + 磁盘缓存）
/// 所有回调用 Dispatcher 切回 UI 线程；BitmapSource 一律 Freeze。
/// </summary>
public sealed class ThumbnailService : IDisposable
{
    private const int ThumbnailSize = 256;
    private const int MaxMemoryEntries = 512;

    private readonly Dispatcher _dispatcher;
    private readonly ConcurrentQueue<ThumbnailRequest> _highPriority = new();
    private readonly BlockingCollection<ThumbnailRequest> _normalPriority = new(new ConcurrentQueue<ThumbnailRequest>(), 2048);
    private readonly ConcurrentDictionary<string, BitmapSource> _memory = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BitmapSource> _typeIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly string _cacheDirectory;

    private int _started;
    private int _disposed;

    public ThumbnailService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _cacheDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NewDesktop", "ThumbCache");
        Directory.CreateDirectory(_cacheDirectory);
    }

    /// <summary>图片就绪；final = false 表示只是类型图标占位。</summary>
    public event Action<string, ImageSource, bool>? ThumbnailReady;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;

        for (var i = 0; i < 2; i++)
        {
            _ = Task.Run(ProcessLoop);
        }

        _ = Task.Run(CleanupDiskCache);
    }

    public void Request(string? path, string? stamp, bool highPriority = false)
    {
        if (string.IsNullOrWhiteSpace(path) || Volatile.Read(ref _disposed) != 0) return;

        var key = BuildMemoryKey(path!, stamp);
        if (_memory.TryGetValue(key, out var cached))
        {
            Raise(path!, cached, true);
            return;
        }

        if (!_queued.TryAdd(key, 0)) return;

        var request = new ThumbnailRequest(path!, stamp, key, BuildDiskKey(path!, stamp));
        if (highPriority)
        {
            _highPriority.Enqueue(request);
        }
        else if (!_normalPriority.TryAdd(request))
        {
            _queued.TryRemove(key, out _);
        }
    }

    public void Invalidate(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        var prefix = path.ToLowerInvariant() + "|";
        foreach (var key in _memory.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                _memory.TryRemove(key, out _);
            }
        }

        // 旧请求可能还在队列里：一并撤销，否则新请求会被 _queued 去重掉，
        // 结果就是界面一直显示旧图。
        foreach (var key in _queued.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                _queued.TryRemove(key, out _);
            }
        }

        _typeIcons.TryRemove(path, out _);
    }

    private void ProcessLoop()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            ThumbnailRequest request;
            if (_highPriority.TryDequeue(out var hot))
            {
                request = hot;
            }
            else
            {
                try
                {
                    if (!_normalPriority.TryTake(out var normal, 250, _cancellation.Token)) continue;
                    request = normal;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (InvalidOperationException)
                {
                    // CompleteAdding 之后集合不再接受/提供元素。
                    return;
                }
            }

            try
            {
                Process(request);
            }
            catch (Exception ex)
            {
                Log.Error($"缩略图处理失败：{request.Path}", ex);
            }
            finally
            {
                _queued.TryRemove(request.MemoryKey, out _);
            }
        }
    }

    private void Process(ThumbnailRequest request)
    {
        // 1) 磁盘缓存：上次启动已经提取过的图，直接读，不再碰 Shell。
        var cacheFile = Path.Combine(_cacheDirectory, request.DiskKey + ".png");
        if (File.Exists(cacheFile))
        {
            var cached = TryLoad(cacheFile);
            if (cached != null)
            {
                Remember(request.MemoryKey, cached);
                Raise(request.Path, cached, true);
                return;
            }
        }

        // 2) 类型图标：先出便宜的结果，避免空格子。
        if (_typeIcons.TryGetValue(request.Path, out var typeIcon))
        {
            Raise(request.Path, typeIcon, false);
        }
        else
        {
            var icon = ExtractTypeIcon(request.Path);
            if (icon != null)
            {
                _typeIcons[request.Path] = icon;
                Raise(request.Path, icon, false);
            }
        }

        // 3) 真实缩略图：独立 STA 线程 + 3 秒超时，坏文件不拖死队列。
        var (thumbnail, timedOut) = ExtractOnSta(request.Path, ThumbnailSize);
        if (timedOut)
        {
            Log.Info($"缩略图超时（已跳过）：{request.Path}");
            return;
        }

        if (thumbnail == null) return;

        Remember(request.MemoryKey, thumbnail);
        TrySave(cacheFile, thumbnail);
        Raise(request.Path, thumbnail, true);
    }

    private void Remember(string key, BitmapSource image)
    {
        _memory[key] = image;

        if (_memory.Count <= MaxMemoryEntries) return;

        foreach (var stale in _memory.Keys.Take(128).ToList())
        {
            _memory.TryRemove(stale, out _);
        }
    }

    private void Raise(string path, ImageSource image, bool final)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;

        _dispatcher.BeginInvoke(new Action(() => ThumbnailReady?.Invoke(path, image, final)),
            DispatcherPriority.Background);
    }

    private static string BuildMemoryKey(string path, string? stamp)
        => $"{path.ToLowerInvariant()}|{stamp}|{ThumbnailSize}";

    private static string BuildDiskKey(string path, string? stamp)
    {
        var raw = BuildMemoryKey(path, stamp);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private static BitmapSource? TryLoad(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch
        {
            return null;
        }
    }

    private static void TrySave(string file, BitmapSource image)
    {
        try
        {
            var temporary = file + ".tmp";
            using (var stream = File.Create(temporary))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                encoder.Save(stream);
            }

            File.Move(temporary, file, true);
        }
        catch
        {
            // 缓存写失败不影响显示。
        }
    }

    private static BitmapSource? ExtractTypeIcon(string path)
    {
        var info = new ShellFileInfo();
        try
        {
            var result = SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(),
                ShellFileInfoFlags.Icon | ShellFileInfoFlags.LargeIcon);

            if (result == IntPtr.Zero || info.Icon == IntPtr.Zero) return null;

            var source = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (info.Icon != IntPtr.Zero) DestroyIcon(info.Icon);
        }
    }

    private static (BitmapSource? Image, bool TimedOut) ExtractOnSta(string path, int size)
    {
        BitmapSource? image = null;

        var thread = new Thread(() =>
        {
            var initialized = false;
            try
            {
                var hr = CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);
                initialized = hr >= 0;
                image = ExtractThumbnail(path, size);
            }
            catch
            {
                // 缩略图提供程序失败时静默降级为类型图标。
            }
            finally
            {
                if (initialized) CoUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "NewDesktop.Thumbnail",
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!thread.Join(TimeSpan.FromSeconds(3)))
        {
            return (null, true); // 线程留在后台，结果丢弃
        }

        return (image, false);
    }

    private static BitmapSource? ExtractThumbnail(string path, int size)
    {
        object? shellItem = null;
        var bitmap = IntPtr.Zero;

        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            var hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out shellItem);
            if (hr != 0 || shellItem is not IShellItemImageFactory factory) return null;

            hr = factory.GetImage(new NativeSize(size, size),
                ShellItemImageFlags.ThumbnailOnly | ShellItemImageFlags.BiggerSizeOk,
                out bitmap);

            // 没有缩略图提供程序（exe/dll、虚拟盘、缓存未生成）时退回 256px 图标，
            // 保证每项最终都有图，而不是永远停在 32px 类型图标上。
            if (hr != 0 || bitmap == IntPtr.Zero)
            {
                hr = factory.GetImage(new NativeSize(size, size),
                    ShellItemImageFlags.BiggerSizeOk,
                    out bitmap);
            }

            if (hr != 0 || bitmap == IntPtr.Zero) return null;

            var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero,
                Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (shellItem is not null && Marshal.IsComObject(shellItem)) Marshal.ReleaseComObject(shellItem);
        }
    }

    private void CleanupDiskCache()
    {
        try
        {
            var files = new DirectoryInfo(_cacheDirectory).GetFiles("*.png");
            if (files.Length <= 5000)
            {
                var cutoff = DateTime.UtcNow.AddDays(-30);
                foreach (var file in files.Where(f => f.LastWriteTimeUtc < cutoff))
                {
                    try { file.Delete(); } catch { }
                }
                return;
            }

            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc).Take(files.Length - 4000))
            {
                try { file.Delete(); } catch { }
            }
        }
        catch
        {
            // 缓存清理失败不影响主流程。
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _cancellation.Cancel();
        _normalPriority.CompleteAdding();
        // 不主动 Dispose CTS / 集合：消费线程可能还停在 Take 上，交给进程退出回收。
    }

    private readonly record struct ThumbnailRequest(string Path, string? Stamp, string MemoryKey, string DiskKey);

    // ---------------- Win32 / COM ----------------

    private const uint CoInitApartmentThreaded = 0x2;

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string path,
        IntPtr bindContext,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object? shellItem);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(
        string path,
        uint fileAttributes,
        ref ShellFileInfo fileInfo,
        uint fileInfoSize,
        ShellFileInfoFlags flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    [Flags]
    private enum ShellFileInfoFlags : uint
    {
        Icon = 0x000000100,
        LargeIcon = 0x000000000,
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeSize
    {
        public NativeSize(int width, int height)
        {
            Width = width;
            Height = height;
        }

        public readonly int Width;
        public readonly int Height;
    }

    [Flags]
    private enum ShellItemImageFlags : uint
    {
        ResizeToFit = 0x00000000,
        BiggerSizeOk = 0x00000001,
        MemoryOnly = 0x00000002,
        IconOnly = 0x00000004,
        ThumbnailOnly = 0x00000008,
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, ShellItemImageFlags flags, out IntPtr bitmap);
    }
}
