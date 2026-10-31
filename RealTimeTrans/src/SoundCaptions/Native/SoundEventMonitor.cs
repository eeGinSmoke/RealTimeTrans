using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;
using RealTimeTrans.SoundCaptions.Core;
using static RealTimeTrans.SoundCaptions.Native.NativeMethods;

namespace RealTimeTrans.SoundCaptions.Native;

/// <summary>
/// Collects desktop events on a dedicated message thread, because high-polling mice flood WM_INPUT
/// and must stay away from the UI thread. Owners acquire the event kinds they need, and sources
/// nothing asked for stay unregistered. Events fire on background threads.
///
/// Key codes are only passed along in memory. Nothing in this class logs or stores them.
/// </summary>
public sealed class SoundEventMonitor : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<string, HashSet<SoundEventKind>> _owners = new();
    private Thread? _thread;
    private Dispatcher? _dispatcher;
    private MessageThreadSources? _sources;

    public event Action<SoundEvent>? EventRaised;
    public event Action<string>? ErrorOccurred;

    /// <summary>Starts or updates delivery of these kinds on behalf of an owner.</summary>
    public void Acquire(string owner, IEnumerable<SoundEventKind> kinds)
    {
        lock (_lock)
        {
            _owners[owner] = new HashSet<SoundEventKind>(kinds);
            ApplyOwners();
        }
    }

    public void Release(string owner)
    {
        lock (_lock)
        {
            if (_owners.Remove(owner))
                ApplyOwners();
        }
    }

    private void ApplyOwners()
    {
        var wanted = new HashSet<SoundEventKind>(_owners.Values.SelectMany(k => k));
        if (wanted.Count == 0)
        {
            StopThread();
            return;
        }

        EnsureThread();
        var sources = _sources;
        if (sources == null)
            return; // Startup failure was already reported

        _dispatcher!.BeginInvoke(() => sources.Apply(wanted));
    }

    private void EnsureThread()
    {
        if (_thread != null)
            return;

        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                _sources = new MessageThreadSources(Raise, Report);
            }
            catch (Exception ex)
            {
                Report($"音效提示启动失败: {ex.Message}");
                _sources = null;
            }
            ready.Set();

            if (_sources != null)
                Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "SoundEventMonitor",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait();

        if (_sources == null)
        {
            _thread = null;
            _dispatcher = null;
        }
    }

    private void StopThread()
    {
        if (_thread == null)
            return;

        // Unregister while the dispatcher is alive. Normal priority keeps queue order,
        // so any Apply already posted runs first instead of touching disposed sources.
        var sources = _sources;
        try
        {
            _dispatcher?.Invoke(() => sources?.Dispose(), DispatcherPriority.Normal,
                CancellationToken.None, TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Sound event source teardown failed: {ex}");
        }

        _dispatcher?.InvokeShutdown();
        _thread.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        _dispatcher = null;
        _sources = null;
    }

    private void Raise(SoundEvent e)
    {
        try
        {
            EventRaised?.Invoke(e);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Sound event handler failed: {ex}");
        }
    }

    private void Report(string message) => ErrorOccurred?.Invoke(message);

    public void Dispose()
    {
        lock (_lock)
        {
            _owners.Clear();
            StopThread();
        }
    }
}

/// <summary>
/// The native registrations. Everything here runs on the monitor thread.
/// </summary>
internal sealed unsafe class MessageThreadSources : IDisposable
{
    private static readonly HashSet<SoundEventKind> KeyboardKinds = new()
    {
        SoundEventKind.KeyboardKey, SoundEventKind.KeySpace, SoundEventKind.KeyEnter, SoundEventKind.KeyBackspace,
    };

    private static readonly HashSet<SoundEventKind> MouseKinds = new()
    {
        SoundEventKind.MouseLeft, SoundEventKind.MouseRight, SoundEventKind.MouseMiddle,
        SoundEventKind.MouseSide, SoundEventKind.MouseWheel,
    };

    private static readonly HashSet<SoundEventKind> ShellKinds = new()
    {
        SoundEventKind.WindowOpened, SoundEventKind.WindowClosed, SoundEventKind.TaskbarFlash,
    };

    private static readonly HashSet<SoundEventKind> DeviceKinds = new()
    {
        SoundEventKind.DeviceConnected, SoundEventKind.DeviceDisconnected,
    };

    private static readonly HashSet<SoundEventKind> AudioKinds = new()
    {
        SoundEventKind.AudioDeviceChanged, SoundEventKind.VolumeChanged, SoundEventKind.MuteToggled,
    };

    private static readonly HashSet<SoundEventKind> PowerKinds = new()
    {
        SoundEventKind.PowerConnected, SoundEventKind.PowerDisconnected, SoundEventKind.BatteryLow,
    };

    // Each WinEvent range and the kinds that need it. Unwanted ranges stay unhooked: EVENT_OBJECT_SHOW is chatty.
    private static readonly (uint Min, uint Max, SoundEventKind[] Kinds)[] WinEventRanges =
    {
        (EVENT_SYSTEM_SOUND, EVENT_SYSTEM_ALERT, new[] { SoundEventKind.SystemSound, SoundEventKind.DialogShown }),
        (EVENT_SYSTEM_MENUPOPUPSTART, EVENT_SYSTEM_MENUPOPUPSTART, new[] { SoundEventKind.MenuOpened }),
        (EVENT_SYSTEM_DIALOGSTART, EVENT_SYSTEM_DIALOGSTART, new[] { SoundEventKind.DialogShown }),
        (EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND, new[] { SoundEventKind.WindowMinimized, SoundEventKind.WindowRestored }),
        (EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, new[] { SoundEventKind.ToastShown }),
    };

    private const string ToastWindowClass = "Windows.UI.Core.CoreWindow";
    private static readonly string[] ToastWindowTitles = { "新通知", "New notification" };

    private readonly Action<SoundEvent> _raise;
    private readonly Action<string> _report;
    private readonly HwndSource _window;
    private readonly int _shellMessage;
    private readonly uint _headerSize = (uint)sizeof(RAWINPUTHEADER);
    private readonly KeyRepeatFilter _repeatFilter = new();
    private readonly PowerStateTracker _powerTracker = new();
    private readonly StringBuilder _nameBuffer = new(64);
    private readonly WinEventDelegate _winEventCallback; // Kept in a field so the GC can't collect it while hooked
    private readonly IntPtr[] _winEventHooks = new IntPtr[WinEventRanges.Length];

    private HashSet<SoundEventKind> _wanted = new();
    private bool _keyboardRegistered;
    private bool _mouseRegistered;
    private bool _shellRegistered;
    private bool _sessionRegistered;
    private IntPtr _deviceNotification;
    private AudioEndpointWatcher? _audioWatcher;

    public MessageThreadSources(Action<SoundEvent> raise, Action<string> report)
    {
        _raise = raise;
        _report = report;
        _winEventCallback = OnWinEvent;

        // A real, hidden top-level window: message-only windows don't receive broadcasts such as power changes.
        _window = new HwndSource(new HwndSourceParameters("RealTimeTrans.SoundEvents")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
            ExtendedWindowStyle = WS_EX_TOOLWINDOW,
            Width = 0,
            Height = 0,
        });
        _window.AddHook(WndProc);
        _shellMessage = RegisterWindowMessage("SHELLHOOK");
    }

    public void Apply(HashSet<SoundEventKind> wanted)
    {
        _wanted = wanted;
        var hwnd = _window.Handle;

        ApplyRawInput(ref _keyboardRegistered, wanted.Overlaps(KeyboardKinds), HID_USAGE_GENERIC_KEYBOARD, "键盘");
        ApplyRawInput(ref _mouseRegistered, wanted.Overlaps(MouseKinds), HID_USAGE_GENERIC_MOUSE, "鼠标");

        for (var i = 0; i < WinEventRanges.Length; i++)
        {
            var needed = WinEventRanges[i].Kinds.Any(wanted.Contains);
            if (needed && _winEventHooks[i] == IntPtr.Zero)
            {
                _winEventHooks[i] = SetWinEventHook(
                    WinEventRanges[i].Min, WinEventRanges[i].Max, IntPtr.Zero, _winEventCallback,
                    0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                if (_winEventHooks[i] == IntPtr.Zero)
                    ReportLastError("系统事件监听");
            }
            else if (!needed && _winEventHooks[i] != IntPtr.Zero)
            {
                UnhookWinEvent(_winEventHooks[i]);
                _winEventHooks[i] = IntPtr.Zero;
            }
        }

        var wantShell = wanted.Overlaps(ShellKinds);
        if (wantShell != _shellRegistered)
        {
            if (wantShell && !RegisterShellHookWindow(hwnd))
                ReportLastError("窗口事件监听");
            else if (!wantShell)
                DeregisterShellHookWindow(hwnd);
            _shellRegistered = wantShell;
        }

        var wantDevices = wanted.Overlaps(DeviceKinds);
        if (wantDevices && _deviceNotification == IntPtr.Zero)
        {
            var filter = new DEV_BROADCAST_DEVICEINTERFACE
            {
                Size = (uint)sizeof(DEV_BROADCAST_DEVICEINTERFACE),
                DeviceType = DBT_DEVTYP_DEVICEINTERFACE,
                ClassGuid = GUID_DEVINTERFACE_USB_DEVICE,
            };
            _deviceNotification = RegisterDeviceNotification(hwnd, ref filter, DEVICE_NOTIFY_WINDOW_HANDLE);
            if (_deviceNotification == IntPtr.Zero)
                ReportLastError("USB 设备监听");
        }
        else if (!wantDevices && _deviceNotification != IntPtr.Zero)
        {
            UnregisterDeviceNotification(_deviceNotification);
            _deviceNotification = IntPtr.Zero;
        }

        // Locking also resets key state, so stay registered while anything at all is wanted.
        if (!_sessionRegistered)
        {
            _sessionRegistered = WTSRegisterSessionNotification(hwnd, NOTIFY_FOR_THIS_SESSION);
            if (!_sessionRegistered)
                ReportLastError("锁屏事件监听");
        }

        if (wanted.Overlaps(PowerKinds))
            ReadPowerStatus(raiseEvents: false);

        var wantAudio = wanted.Overlaps(AudioKinds);
        if (wantAudio && _audioWatcher == null)
        {
            _audioWatcher = new AudioEndpointWatcher(RaiseIfWanted);
        }
        else if (!wantAudio && _audioWatcher != null)
        {
            _audioWatcher.Dispose();
            _audioWatcher = null;
        }
    }

    private void ApplyRawInput(ref bool registered, bool wanted, ushort usage, string name)
    {
        if (wanted == registered)
            return;

        var device = new RAWINPUTDEVICE
        {
            UsagePage = HID_USAGE_PAGE_GENERIC,
            Usage = usage,
            Flags = wanted ? RIDEV_INPUTSINK : RIDEV_REMOVE,
            Target = wanted ? _window.Handle : IntPtr.Zero,
        };

        if (RegisterRawInputDevices(new[] { device }, 1, (uint)sizeof(RAWINPUTDEVICE)))
            registered = wanted;
        else
            ReportLastError($"{name}输入监听");
    }

    private void ReportLastError(string source)
    {
        var error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
        _report($"{source}启动失败: {error}");
    }

    private void RaiseIfWanted(SoundEvent e)
    {
        // The audio watcher calls in from other threads; _wanted is replaced whole, never mutated.
        if (_wanted.Contains(e.Kind))
            _raise(e);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        try
        {
            switch (msg)
            {
                case WM_INPUT:
                    HandleRawInput(lParam);
                    break;
                case WM_DEVICECHANGE:
                    HandleDeviceChange(wParam.ToInt32(), lParam);
                    break;
                case WM_WTSSESSION_CHANGE:
                    HandleSessionChange(wParam.ToInt32());
                    break;
                case WM_POWERBROADCAST:
                    if (wParam.ToInt32() == PBT_APMPOWERSTATUSCHANGE)
                        ReadPowerStatus(raiseEvents: true);
                    break;
                default:
                    if (msg == _shellMessage && _shellMessage != 0)
                        HandleShellMessage((int)wParam.ToInt64());
                    break;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Sound event handling failed: {ex}");
        }

        // Never mark handled: WM_INPUT in particular must still reach DefWindowProc for cleanup.
        return IntPtr.Zero;
    }

    private void HandleRawInput(IntPtr rawInput)
    {
        const int bufferSize = 128; // RAWINPUT for mouse and keyboard is at most 48 bytes
        var buffer = stackalloc byte[bufferSize];
        var size = (uint)bufferSize;
        var read = GetRawInputData(rawInput, RID_INPUT, buffer, ref size, _headerSize);
        if (read == uint.MaxValue || read < _headerSize)
            return;

        var header = (RAWINPUTHEADER*)buffer;
        var payload = buffer + _headerSize;
        if (header->Type == RIM_TYPEMOUSE)
            HandleMouse(((RAWMOUSE*)payload)->ButtonFlags);
        else if (header->Type == RIM_TYPEKEYBOARD)
            HandleKeyboard((RAWKEYBOARD*)payload);
    }

    private void HandleMouse(ushort flags)
    {
        // Most WM_INPUT is pure movement with no flags. Leave before touching the cursor.
        if (flags == 0)
            return;

        // Raw input reports physical buttons; show what the user sees when buttons are swapped.
        var swapped = GetSystemMetrics(SM_SWAPBUTTON) != 0;
        if ((flags & RI_MOUSE_LEFT_BUTTON_DOWN) != 0)
            RaiseMouse(swapped ? SoundEventKind.MouseRight : SoundEventKind.MouseLeft);
        if ((flags & RI_MOUSE_RIGHT_BUTTON_DOWN) != 0)
            RaiseMouse(swapped ? SoundEventKind.MouseLeft : SoundEventKind.MouseRight);
        if ((flags & RI_MOUSE_MIDDLE_BUTTON_DOWN) != 0)
            RaiseMouse(SoundEventKind.MouseMiddle);
        if ((flags & (RI_MOUSE_BUTTON_4_DOWN | RI_MOUSE_BUTTON_5_DOWN)) != 0)
            RaiseMouse(SoundEventKind.MouseSide);
        if ((flags & (RI_MOUSE_WHEEL | RI_MOUSE_HWHEEL)) != 0)
            RaiseMouse(SoundEventKind.MouseWheel);
    }

    private void RaiseMouse(SoundEventKind kind)
    {
        if (_wanted.Contains(kind))
            _raise(new SoundEvent(kind, CursorFraction: CursorFractionOnMonitor()));
    }

    private static double? CursorFractionOnMonitor()
    {
        if (!GetCursorPos(out var cursor))
            return null;

        var bounds = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cursor.X, cursor.Y)).Bounds;
        return bounds.Width > 0 ? (cursor.X - bounds.Left) / (double)bounds.Width : null;
    }

    private void HandleKeyboard(RAWKEYBOARD* keyboard)
    {
        int virtualKey = keyboard->VKey;
        if (virtualKey == 0 || virtualKey == VK_FAKE_KEY)
            return;

        var isDown = (keyboard->Flags & RI_KEY_BREAK) == 0;
        if (!_repeatFilter.OnKey(virtualKey, isDown, Environment.TickCount64))
            return;

        var kind = virtualKey switch
        {
            0x20 => SoundEventKind.KeySpace,
            0x0D => SoundEventKind.KeyEnter,
            0x08 => SoundEventKind.KeyBackspace,
            _ => SoundEventKind.KeyboardKey,
        };

        if (_wanted.Contains(kind))
            _raise(new SoundEvent(kind, virtualKey, ReadModifiers()));
    }

    private static KeyModifiers ReadModifiers()
    {
        var modifiers = KeyModifiers.None;
        if (IsDown(VK_CONTROL)) modifiers |= KeyModifiers.Ctrl;
        if (IsDown(VK_SHIFT)) modifiers |= KeyModifiers.Shift;
        if (IsDown(VK_MENU)) modifiers |= KeyModifiers.Alt;
        if (IsDown(VK_LWIN) || IsDown(VK_RWIN)) modifiers |= KeyModifiers.Win;
        return modifiers;

        static bool IsDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            switch (eventType)
            {
                case EVENT_SYSTEM_SOUND:
                    RaiseIfWanted(new SoundEvent(SoundEventKind.SystemSound));
                    break;
                case EVENT_SYSTEM_ALERT:
                case EVENT_SYSTEM_DIALOGSTART:
                    RaiseIfWanted(new SoundEvent(SoundEventKind.DialogShown));
                    break;
                case EVENT_SYSTEM_MENUPOPUPSTART:
                    RaiseIfWanted(new SoundEvent(SoundEventKind.MenuOpened));
                    break;
                case EVENT_SYSTEM_MINIMIZESTART:
                    RaiseIfWanted(new SoundEvent(SoundEventKind.WindowMinimized));
                    break;
                case EVENT_SYSTEM_MINIMIZEEND:
                    RaiseIfWanted(new SoundEvent(SoundEventKind.WindowRestored));
                    break;
                case EVENT_OBJECT_SHOW:
                    if (idObject == OBJID_WINDOW && idChild == 0 && IsToastWindow(hwnd))
                        RaiseIfWanted(new SoundEvent(SoundEventKind.ToastShown));
                    break;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WinEvent handling failed: {ex}");
        }
    }

    private bool IsToastWindow(IntPtr hwnd)
    {
        _nameBuffer.Clear();
        if (GetClassName(hwnd, _nameBuffer, _nameBuffer.Capacity) == 0 ||
            !_nameBuffer.Equals(ToastWindowClass))
            return false;

        _nameBuffer.Clear();
        if (GetWindowText(hwnd, _nameBuffer, _nameBuffer.Capacity) == 0)
            return false;

        var title = _nameBuffer.ToString();
        return ToastWindowTitles.Any(t => t == title);
    }

    private void HandleShellMessage(int code)
    {
        switch (code)
        {
            case HSHELL_WINDOWCREATED:
                RaiseIfWanted(new SoundEvent(SoundEventKind.WindowOpened));
                break;
            case HSHELL_WINDOWDESTROYED:
                RaiseIfWanted(new SoundEvent(SoundEventKind.WindowClosed));
                break;
            case HSHELL_FLASH:
                RaiseIfWanted(new SoundEvent(SoundEventKind.TaskbarFlash));
                break;
        }
    }

    private void HandleDeviceChange(int change, IntPtr data)
    {
        if (data == IntPtr.Zero || ((DEV_BROADCAST_HDR*)data)->DeviceType != DBT_DEVTYP_DEVICEINTERFACE)
            return;

        if (change == DBT_DEVICEARRIVAL)
            RaiseIfWanted(new SoundEvent(SoundEventKind.DeviceConnected));
        else if (change == DBT_DEVICEREMOVECOMPLETE)
            RaiseIfWanted(new SoundEvent(SoundEventKind.DeviceDisconnected));
    }

    private void HandleSessionChange(int change)
    {
        if (change is WTS_SESSION_LOCK or WTS_SESSION_UNLOCK)
            _repeatFilter.Reset();
        if (change == WTS_SESSION_UNLOCK)
            RaiseIfWanted(new SoundEvent(SoundEventKind.SessionUnlocked));
    }

    private void ReadPowerStatus(bool raiseEvents)
    {
        if (!GetSystemPowerStatus(out var status))
            return;

        var events = _powerTracker.Update(status.ACLineStatus, status.BatteryFlag);
        if (!raiseEvents)
            return;

        foreach (var kind in events)
            RaiseIfWanted(new SoundEvent(kind));
    }

    public void Dispose()
    {
        _audioWatcher?.Dispose();
        _audioWatcher = null;

        for (var i = 0; i < _winEventHooks.Length; i++)
        {
            if (_winEventHooks[i] != IntPtr.Zero)
                UnhookWinEvent(_winEventHooks[i]);
            _winEventHooks[i] = IntPtr.Zero;
        }

        var hwnd = _window.Handle;
        if (_keyboardRegistered) ApplyRawInput(ref _keyboardRegistered, false, HID_USAGE_GENERIC_KEYBOARD, "键盘");
        if (_mouseRegistered) ApplyRawInput(ref _mouseRegistered, false, HID_USAGE_GENERIC_MOUSE, "鼠标");
        if (_shellRegistered) DeregisterShellHookWindow(hwnd);
        if (_sessionRegistered) WTSUnRegisterSessionNotification(hwnd);
        if (_deviceNotification != IntPtr.Zero) UnregisterDeviceNotification(_deviceNotification);

        _window.RemoveHook(WndProc);
        _window.Dispose();
    }
}
