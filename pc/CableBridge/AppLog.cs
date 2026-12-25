using System.Text;

namespace CableBridge;

/// <summary>Small thread-safe file + in-memory logger.</summary>
public static class AppLog
{
    private static readonly object Sync = new();
    private static readonly LinkedList<string> Recent = new();
    private const int MaxRecent = 500;

    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CableBridge");

    public static string LogPath { get; } = Path.Combine(DataDir, "cablebridge.log");

    public static event Action<string>? LineWritten;

    static AppLog()
    {
        try { Directory.CreateDirectory(DataDir); } catch { }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        string line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}";
        lock (Sync)
        {
            Recent.AddLast(line);
            while (Recent.Count > MaxRecent) Recent.RemoveFirst();
            try
            {
                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                {
                    File.Delete(LogPath);
                }
                File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
        try { LineWritten?.Invoke(line); } catch { }
    }

    public static string[] GetRecent()
    {
        lock (Sync) return Recent.ToArray();
    }
}
