using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace NewDesktop.Shell;

public sealed class NativeMenuResult
{
    public bool Opened { get; init; }
    public uint Status { get; init; }
    public string AutomationId { get; init; } = "";
    public string Name { get; init; } = "";
}

/// <summary>
/// 调用注入在 explorer.exe 里的 NativeMenuHost.dll，弹系统 Win11 原生文件菜单。
/// 管道协议见 NativeMenuHost.cpp：32 字节头 + UTF-16 路径；响应 524 字节。
/// </summary>
public static class NativeMenuClient
{
    private const uint Magic = 0x314D444E; // 'NDM1'
    private const string PipeName = "NewDesktop.NativeMenu";

    private static readonly object Gate = new();
    private static readonly string DllPath = Path.Combine(AppContext.BaseDirectory, "Native", "NativeMenuHost.dll");
    private static uint _injectedPid;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string? title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr proc, IntPtr addr, UIntPtr size, uint type, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr proc, IntPtr addr, byte[] buf, UIntPtr size, out UIntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr proc, IntPtr attr, UIntPtr stack, IntPtr start, IntPtr param, uint flags, out uint tid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr mod, string name);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool VirtualFreeEx(IntPtr proc, IntPtr addr, UIntPtr size, uint type);

    public static (int X, int Y) CursorPosition()
    {
        GetCursorPos(out var pt);
        return (pt.X, pt.Y);
    }

    /// <summary>预建隐藏视图，减少第一次右键的等待。后台执行，不抛异常。</summary>
    public static void Preload(IEnumerable<string?> paths)
    {
        Task.Run(() =>
        {
            try
            {
                var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int sent = 0;
                foreach (var p in paths)
                {
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    if (!File.Exists(p) && !Directory.Exists(p)) continue;
                    string trimmed = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string? dir = Path.GetDirectoryName(trimmed);
                    if (string.IsNullOrEmpty(dir) || !folders.Add(dir)) continue;
                    Send(2, new[] { p }, 0, 0, IntPtr.Zero);
                    if (++sent >= 16) break;
                }
            }
            catch
            {
                // 预加载失败不影响正常右键
            }
        });
    }

    /// <summary>在指定屏幕坐标弹系统原生菜单（支持同一文件夹多选）。Task 在菜单关闭后完成。</summary>
    public static Task<NativeMenuResult> ShowAsync(string[] paths, int x, int y, IntPtr owner)
    {
        return Task.Run(() => Send(1, paths, x, y, owner));
    }

    private static NativeMenuResult Send(uint cmd, string[] paths, int x, int y, IntPtr owner)
    {
        if (paths == null || paths.Length == 0)
            return new NativeMenuResult { Opened = false, Status = 1 };

        lock (Gate)
        {
            if (!EnsureInjected())
                return new NativeMenuResult { Opened = false, Status = 1 };

            try
            {
                using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
                pipe.Connect(3000);

                using var writer = new BinaryWriter(pipe, Encoding.Unicode, leaveOpen: true);
                writer.Write(Magic);
                writer.Write(cmd);
                writer.Write((uint)Environment.TickCount);
                writer.Write(x);
                writer.Write(y);
                writer.Write((uint)paths.Length);
                writer.Write((ulong)owner.ToInt64());
                foreach (var path in paths)
                {
                    writer.Write((uint)path.Length);
                    writer.Write(Encoding.Unicode.GetBytes(path));
                }
                writer.Flush();

                using var reader = new BinaryReader(pipe, Encoding.Unicode, leaveOpen: true);
                if (reader.ReadUInt32() != Magic)
                    return new NativeMenuResult { Opened = false, Status = 1 };
                reader.ReadUInt32(); // id
                uint status = reader.ReadUInt32();
                string id = Encoding.Unicode.GetString(reader.ReadBytes(256)).TrimEnd('\0');
                string name = Encoding.Unicode.GetString(reader.ReadBytes(256)).TrimEnd('\0');

                return new NativeMenuResult
                {
                    Opened = status == 0,
                    Status = status,
                    AutomationId = id,
                    Name = name,
                };
            }
            catch
            {
                _injectedPid = 0;
                return new NativeMenuResult { Opened = false, Status = 1 };
            }
        }
    }

    private static bool EnsureInjected()
    {
        if (CanConnect()) return true;

        if (!File.Exists(DllPath))
            return false;

        IntPtr tray = FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero) tray = FindWindow("Progman", "Program Manager");
        if (tray == IntPtr.Zero) return false;

        GetWindowThreadProcessId(tray, out uint pid);
        if (pid == 0) return false;

        if (_injectedPid != pid)
        {
            if (!RunInjector(pid)) return false;
            _injectedPid = pid;
        }

        for (int i = 0; i < 30; ++i)
        {
            if (CanConnect()) return true;
            System.Threading.Thread.Sleep(100);
        }
        return false;
    }

    // 用原生小工具注入，避免 .NET 进程直接 WriteProcessMemory 被拒
    private static bool RunInjector(uint pid)
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "Native", "NativeMenuInjector.exe");
        if (!File.Exists(exe))
            return Inject(pid);

        try
        {
            var psi = new ProcessStartInfo(exe, $"{pid} \"{DllPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return Inject(pid);
            p.WaitForExit(10000);
            return p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static bool CanConnect()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(200);
            return pipe.IsConnected;
        }
        catch
        {
            return false;
        }
    }

    private static bool Inject(uint pid)
    {
        const uint PROCESS_CREATE_THREAD = 0x0002;
        const uint PROCESS_VM_OPERATION = 0x0008;
        const uint PROCESS_VM_WRITE = 0x0010;
        const uint PROCESS_QUERY_INFORMATION = 0x0400;
        const uint MEM_COMMIT = 0x1000;
        const uint MEM_RESERVE = 0x2000;
        const uint PAGE_READWRITE = 0x04;
        const uint MEM_RELEASE = 0x8000;

        IntPtr proc = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_VM_OPERATION |
                                  PROCESS_VM_WRITE | PROCESS_QUERY_INFORMATION, false, pid);
        if (proc == IntPtr.Zero) return false;

        try
        {
            byte[] bytes = Encoding.Unicode.GetBytes(DllPath + "\0");
            IntPtr remote = VirtualAllocEx(proc, IntPtr.Zero, (UIntPtr)bytes.Length,
                                           MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (remote == IntPtr.Zero) return false;
            try
            {
                if (!WriteProcessMemory(proc, remote, bytes, (UIntPtr)bytes.Length, out _))
                    return false;

                IntPtr kernel32 = GetModuleHandle("kernel32.dll");
                IntPtr loadLibrary = GetProcAddress(kernel32, "LoadLibraryW");
                if (loadLibrary == IntPtr.Zero) return false;

                IntPtr thread = CreateRemoteThread(proc, IntPtr.Zero, UIntPtr.Zero,
                                                   loadLibrary, remote, 0, out _);
                if (thread == IntPtr.Zero) return false;
                WaitForSingleObject(thread, 5000);
                CloseHandle(thread);
                return true;
            }
            finally
            {
                VirtualFreeEx(proc, remote, UIntPtr.Zero, MEM_RELEASE);
            }
        }
        finally
        {
            CloseHandle(proc);
        }
    }
}
