using System.Reflection;

namespace MindStudio.App;

/// <summary>
/// A small error log in %LOCALAPPDATA%\MindStudio\logs (one file per day). Writing to it never throws:
/// if the disk is full or the folder is locked, the entry is simply lost. Private parts of links (listen keys)
/// are replaced with "xxxx" before anything is written.
/// </summary>
internal static class AppLog
{
    private static readonly object Gate = new();

    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindStudio", "logs");

    public static string TodayFile => Path.Combine(Folder, $"error-{DateTime.Now:yyyyMMdd}.log");

    public static string Version { get; } =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?";

    /// <summary>Records an exception with what was going on. Returns the log file's path.</summary>
    public static string Error(Exception ex, string context)
    {
        string path = TodayFile;
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                File.AppendAllText(path,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] Mind Studio {Version} on {Environment.OSVersion}\r\n" +
                    $"{context}\r\n{MindStudio.Engine.StreamLinks.Redact(ex.ToString())}\r\n\r\n");
            }
        }
        catch (Exception) { /* logging must never crash the app */ }
        return path;
    }
}
