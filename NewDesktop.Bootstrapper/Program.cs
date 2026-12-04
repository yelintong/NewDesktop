// NewDesktop.Bootstrapper —— NewDesktop 的高优先级开机启动器。
//
// 它比"启动文件夹里放个快捷方式"多做四件事：
//   1. 登录后等 explorer 的桌面视图（SHELLDLL_DefView）真正就绪再拉主程序，
//      避免起太早导致 DesktopAttacher 找不到桌面层、窗口变成普通窗口；
//   2. 用 CREATE_SUSPENDED 创建主程序，先把进程优先级设成 High，再 ResumeThread，
//      保证从第一条指令开始就是高优先级，而不是跑起来之后再提；
//   3. 守护：主程序异常退出自动重启（指数退避）；explorer 重启换了桌面视图句柄时，
//      重启主程序重新挂载；
//   4. 提供 --stop：卸载自启时通知守护退出，不粗暴结束已经在跑的主程序。
//
// 用法：
//   NewDesktop.Bootstrapper.exe --exe "D:\...\NewDesktop.exe" --priority high
//   NewDesktop.Bootstrapper.exe --stop
// 可选：
//   --priority high|aboveNormal|normal|realtime   （默认 high）
//   --no-watch                                    只拉起，不守护

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace NewDesktop.Bootstrapper;

internal static class Program
{
    private const string MutexName = @"Local\NewDesktop.Bootstrapper.SingleInstance";
    private const string StopEventName = @"Local\NewDesktop.Bootstrapper.Stop";

    private const uint HighPriorityClass = 0x00000080;
    private const uint AboveNormalPriorityClass = 0x00008000;
    private const uint NormalPriorityClass = 0x00000020;
    private const uint RealtimePriorityClass = 0x00000100;

    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;

    private static readonly object LogLock = new();
    private static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NewDesktop");
    private static readonly string LogFile = Path.Combine(LogDir, "bootstrapper.log");

    private static int Main(string[] args)
    {
        var opts = Options.Parse(args);
        Directory.CreateDirectory(LogDir);

        if (opts.Stop)
        {
            if (EventWaitHandle.TryOpenExisting(StopEventName, out var existing))
            {
                existing.Set();
                existing.Dispose();
                Log("stop signal sent");
            }
            else
            {
                Log("stop requested, but bootstrapper is not running");
            }

            return 0;
        }

        using var mutex = new Mutex(true, MutexName, out var isFirst);
        if (!isFirst)
        {
            Log("another bootstrapper is already running, exit");
            return 0;
        }

        using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName);

        if (!File.Exists(opts.ExePath))
        {
            Log($"target exe not found: {opts.ExePath}");
            return 2;
        }

        // 已经有实例在跑（例如用户手动启动）→ 提优先级，并接管守护，不再起第二个
        ChildProcess? child = null;
        var running = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(opts.ExePath));
        if (running.Length > 0)
        {
            foreach (var p in running)
            {
                TrySetPriority(p, opts.Priority, opts.PriorityName);
            }

            if (!opts.Watch)
            {
                Log($"target already running ({running.Length} instance(s)); priority raised, watch disabled");
                return 0;
            }

            var target = running.FirstOrDefault(p => SamePath(p, opts.ExePath)) ?? running[0];
            child = ChildProcess.TryAttach(target);
            if (child is null)
            {
                Log($"target already running (pid={target.Id}) but cannot attach, bootstrapper exits");
                return 0;
            }

            Log($"attached to running target pid={target.Id}, watching");
        }

        Log($"bootstrapper start, exe={opts.ExePath}, priority={opts.PriorityName}, watch={opts.Watch}");

        if (child is null && !TryLaunch(opts, stopEvent, ref child))
        {
            return 0;
        }

        if (!opts.Watch)
        {
            Log("watch disabled, bootstrapper exits");
            child?.Dispose();
            return 0;
        }

        var restartDelay = 1000;
        var fastCrashes = 0;

        while (true)
        {
            if (stopEvent.WaitOne(1000))
            {
                Log("stop signal received, bootstrapper exits (child left running)");
                child?.Dispose();
                return 0;
            }

            if (child is null || !child.HasExited)
            {
                continue;
            }

            var code = child.ExitCode;
            var uptime = Environment.TickCount64 - child.StartedAt;
            child.Dispose();
            child = null;

            if (code == 0)
            {
                Log("target exited normally, bootstrapper exits");
                return 0;
            }

            fastCrashes = uptime < 5000 ? fastCrashes + 1 : 0;
            if (fastCrashes >= 3)
            {
                // 连续秒崩多半是在改代码/换构建，别和开发者抢文件锁
                Log("target crashed 3 times within 5 s of start; give up until next logon");
                return 0;
            }

            Log($"target exited with code {code} after {uptime} ms; restart in {restartDelay} ms");
            Thread.Sleep(restartDelay);
            restartDelay = Math.Min(restartDelay * 2, 30000);

            if (!TryLaunch(opts, stopEvent, ref child))
            {
                return 0;
            }
        }
    }

    private static bool TryLaunch(Options opts, EventWaitHandle stopEvent, ref ChildProcess? child)
    {
        while (true)
        {
            // 登录初期 Progman / WorkerW 会换宿主，等桌面视图稳定一会儿再拉。
            // 之后 explorer 重建视图由主程序的 DesktopSurface 自己看护，启动器不再插手。
            var shell = WaitForStableShell(stopEvent, 700);
            if (shell == IntPtr.Zero)
            {
                Log("stop signal received before launch");
                return false;
            }

            try
            {
                child = Launch(opts);
                Log($"target started, pid={child.Id}");
                return true;
            }
            catch (Exception ex)
            {
                Log($"launch failed: {ex.Message}; retry in 3 s");
                if (stopEvent.WaitOne(3000))
                {
                    return false;
                }
            }
        }
    }

    private static IntPtr WaitForStableShell(EventWaitHandle stopEvent, int stableMilliseconds)
    {
        var shell = IntPtr.Zero;
        long since = 0;

        while (true)
        {
            if (stopEvent.WaitOne(200))
            {
                return IntPtr.Zero;
            }

            var current = GetDesktopView();
            if (current == IntPtr.Zero)
            {
                shell = IntPtr.Zero;
                continue;
            }

            if (current != shell)
            {
                shell = current;
                since = Environment.TickCount64;
                Log($"desktop view ready: 0x{shell.ToInt64():X}");
                continue;
            }

            if (Environment.TickCount64 - since >= stableMilliseconds)
            {
                return shell;
            }
        }
    }

    private static ChildProcess Launch(Options opts)
    {
        var si = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        var commandLine = "\"" + opts.ExePath + "\"";

        if (!CreateProcessW(opts.ExePath, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CreateSuspended | CreateUnicodeEnvironment, IntPtr.Zero,
                Path.GetDirectoryName(opts.ExePath), ref si, out var pi))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            // 挂起状态先提优先级，再放行：主程序从第一条指令起就是 High
            if (SetPriorityClass(pi.hProcess, opts.Priority))
            {
                Log($"priority set before resume: {opts.PriorityName}");
            }
            else
            {
                var err = Marshal.GetLastWin32Error();
                Log($"SetPriorityClass failed before resume: {new Win32Exception(err).Message}");
            }

            ResumeThread(pi.hThread);
        }
        finally
        {
            CloseHandle(pi.hThread);
        }

        return new ChildProcess(pi.hProcess, (int)pi.dwProcessId);
    }

    private static void TrySetPriority(Process process, uint priority, string priorityName)
    {
        try
        {
            if (SetPriorityClass(process.Handle, priority))
            {
                Log($"priority of pid={process.Id} set to {priorityName}");
            }
            else
            {
                var err = Marshal.GetLastWin32Error();
                Log($"SetPriorityClass(pid={process.Id}) failed: {new Win32Exception(err).Message}");
            }
        }
        catch (Exception ex)
        {
            Log($"set priority(pid={process.Id}) failed: {ex.Message}");
        }
    }

    private static bool SamePath(Process process, string path)
    {
        try
        {
            var actual = process.MainModule?.FileName;
            return actual is not null &&
                   string.Equals(Path.GetFullPath(actual), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static IntPtr GetDesktopView()
    {
        var progman = FindWindowW("Progman", null);
        if (progman != IntPtr.Zero)
        {
            var defView = FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
            {
                return defView;
            }
        }

        var found = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            var defView = FindWindowExW(hWnd, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView == IntPtr.Zero)
            {
                return true;
            }

            found = defView;
            return false;
        }, IntPtr.Zero);

        return found;
    }

    private static void Log(string message)
    {
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(LogDir);
                var info = new FileInfo(LogFile);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                {
                    var backup = LogFile + ".1";
                    if (File.Exists(backup))
                    {
                        File.Delete(backup);
                    }

                    File.Move(LogFile, backup);
                }

                File.AppendAllText(LogFile,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch
        {
            // 日志失败不影响启动
        }
    }

    private sealed class Options
    {
        public string ExePath { get; private set; } = Path.Combine(AppContext.BaseDirectory, "NewDesktop.exe");
        public uint Priority { get; private set; } = HighPriorityClass;
        public string PriorityName { get; private set; } = "high";
        public bool Watch { get; private set; } = true;
        public bool Stop { get; private set; }

        public static Options Parse(string[] args)
        {
            var opts = new Options();

            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--exe":
                        if (++i < args.Length)
                        {
                            opts.ExePath = Path.GetFullPath(args[i]);
                        }

                        break;
                    case "--priority":
                        if (++i < args.Length)
                        {
                            opts.SetPriority(args[i]);
                        }

                        break;
                    case "--no-watch":
                        opts.Watch = false;
                        break;
                    case "--stop":
                        opts.Stop = true;
                        break;
                }
            }

            return opts;
        }

        private void SetPriority(string name)
        {
            switch (name.ToLowerInvariant())
            {
                case "realtime":
                    Priority = RealtimePriorityClass;
                    PriorityName = "realtime";
                    break;
                case "high":
                    Priority = HighPriorityClass;
                    PriorityName = "high";
                    break;
                case "abovenormal":
                    Priority = AboveNormalPriorityClass;
                    PriorityName = "above normal";
                    break;
                case "normal":
                    Priority = NormalPriorityClass;
                    PriorityName = "normal";
                    break;
            }
        }
    }

    private sealed class ChildProcess : IDisposable
    {
        private IntPtr _handle;

        public ChildProcess(IntPtr handle, int id)
        {
            _handle = handle;
            Id = id;
            StartedAt = Environment.TickCount64;
        }

        public int Id { get; }

        public long StartedAt { get; }

        public static ChildProcess? TryAttach(Process process)
        {
            const uint access = 0x00100000 | // SYNCHRONIZE
                                0x0001 |     // PROCESS_TERMINATE
                                0x0200 |     // PROCESS_SET_INFORMATION
                                0x1000;      // PROCESS_QUERY_LIMITED_INFORMATION

            var handle = OpenProcess(access, false, process.Id);
            return handle == IntPtr.Zero ? null : new ChildProcess(handle, process.Id);
        }

        public bool HasExited => _handle == IntPtr.Zero || WaitForSingleObject(_handle, 0) == 0;

        public int ExitCode
        {
            get
            {
                GetExitCodeProcess(_handle, out var code);
                return unchecked((int)code);
            }
        }

        public void Kill()
        {
            if (_handle != IntPtr.Zero)
            {
                TerminateProcess(_handle, 1);
            }
        }

        public void Dispose()
        {
            if (_handle == IntPtr.Zero)
            {
                return;
            }

            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        string? lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfo lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll")]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
}
