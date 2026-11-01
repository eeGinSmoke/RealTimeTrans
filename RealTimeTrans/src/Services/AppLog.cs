using System.IO;

namespace RealTimeTrans.Services;

/// <summary>
/// Plain text log next to the exe, for finding out why something didn't work on a real machine.
/// Records states, levels and errors only: never recognized text, translations, keys or key presses.
/// </summary>
public static class AppLog
{
    private const long MaxBytes = 2_000_000;
    private const int MaxLineLength = 500;

    private static readonly object Gate = new();
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "Logs", "trans.log");

    public static void Write(string message)
    {
        if (message.Length > MaxLineLength)
            message = message[..MaxLineLength] + "...";

        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);

                var existing = new FileInfo(LogPath);
                if (existing.Exists && existing.Length > MaxBytes)
                    File.Move(LogPath, LogPath + ".old", overwrite: true);

                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}\n");
            }
        }
        catch
        {
            // A log that can't be written must never take the app down.
        }
    }
}
