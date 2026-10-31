using System.Windows.Interop;
using RealTimeTrans.SoundCaptions.Core;
using RealTimeTrans.SoundCaptions.Native;

namespace RealTimeTrans.Services;

/// <summary>
/// System-wide hotkeys, so the app can be reached without digging through the tray.
/// Use from the UI thread, where actions also run.
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NOREPEAT = 0x4000;

    private readonly HwndSource _window;
    private readonly List<Action> _actions = new();

    public HotkeyManager()
    {
        _window = new HwndSource(new HwndSourceParameters("RealTimeTrans.Hotkeys")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
            ExtendedWindowStyle = NativeMethods.WS_EX_TOOLWINDOW,
            Width = 0,
            Height = 0,
        });
        _window.AddHook(WndProc);
    }

    /// <summary>
    /// Replaces all hotkeys. Empty entries are skipped. Returns the ones that couldn't be registered,
    /// usually because another program already took them.
    /// </summary>
    public List<string> Apply(IEnumerable<(string Chord, Action Action)> hotkeys)
    {
        Clear();

        var failed = new List<string>();
        foreach (var (text, action) in hotkeys)
        {
            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (!KeyChord.TryParse(text, out var chord) || !HotkeyRules.IsAllowed(chord) ||
                !NativeMethods.RegisterHotKey(_window.Handle, _actions.Count,
                    HotkeyRules.ToWin32Modifiers(chord.Modifiers) | MOD_NOREPEAT, (uint)chord.VirtualKey))
            {
                failed.Add(text);
                continue;
            }

            _actions.Add(action);
        }
        return failed;
    }

    public void Clear()
    {
        for (var id = 0; id < _actions.Count; id++)
            NativeMethods.UnregisterHotKey(_window.Handle, id);
        _actions.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            var id = wParam.ToInt32();
            if (id >= 0 && id < _actions.Count)
                _actions[id]();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Clear();
        _window.RemoveHook(WndProc);
        _window.Dispose();
    }
}
