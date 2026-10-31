using System.IO;
using System.Runtime.InteropServices;
using Whisper.net.LibraryLoader;

namespace RealTimeTrans.Services;

/// <summary>
/// Points Whisper.net at its native library. In a single-file build, native libraries are extracted
/// to a temp folder, while Whisper.net only looks next to the exe unless told otherwise.
/// Vosk uses plain P/Invoke, which the runtime already resolves from that folder.
/// </summary>
public static class NativeLibraries
{
    public static void ConfigureWhisper()
    {
        var searchDirectories = AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string;
        if (string.IsNullOrEmpty(searchDirectories))
            return;

        var fileName = OperatingSystem.IsWindows() ? "whisper.dll" : "libwhisper.so";
        var relativePath = Path.Combine("runtimes", RuntimeInformation.RuntimeIdentifier, fileName);

        foreach (var directory in searchDirectories.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(Path.Combine(directory, relativePath)))
            {
                // Whisper.net takes the directory part of this path and looks for runtimes/ inside it,
                // so this must be a file directly in the directory, not the library's real location.
                RuntimeOptions.LibraryPath = Path.Combine(directory, fileName);
                return;
            }
        }
    }
}
