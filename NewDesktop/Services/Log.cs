using System.IO;

namespace NewDesktop.Services;

/// <summary>轻量日志：本地文件、按大小滚动、永不因为日志失败影响主流程。</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NewDesktop", "logs");

    public static void Info(string message) => Write("INFO", message);

    public static void Error(string message, Exception? exception = null)
        => Write("ERROR", exception == null ? message : $"{message} :: {exception}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(DirectoryPath);
                var file = Path.Combine(DirectoryPath, "app.log");

                var info = new FileInfo(file);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                {
                    var archived = Path.Combine(DirectoryPath, $"app-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                    File.Move(file, archived, true);
                }

                File.AppendAllText(file,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // 日志失败不影响主流程。
        }
    }
}
