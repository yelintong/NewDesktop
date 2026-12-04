using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NewDesktop.Services;

/// <summary>
/// 读取 NTFS 文件 ID（卷序列号 + 文件索引），用于跨重启识别“同一个文件被改名”。
/// 只请求 FILE_READ_ATTRIBUTES，不会触发 OneDrive 占位符下载。
/// </summary>
internal static class NativeFileId
{
    private const uint FileReadAttributes = 0x0080;
    private const uint ShareRead = 0x00000001;
    private const uint ShareWrite = 0x00000002;
    private const uint ShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FlagBackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    public static string? TryGet(string path)
    {
        try
        {
            using var handle = CreateFileW(path, FileReadAttributes,
                ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting,
                FlagBackupSemantics, IntPtr.Zero);

            if (handle.IsInvalid) return null;
            if (!GetFileInformationByHandle(handle, out var info)) return null;

            return $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
        }
        catch
        {
            return null;
        }
    }
}
