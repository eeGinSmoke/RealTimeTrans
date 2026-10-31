using RealTimeTrans.SoundCaptions.Core;
using RealTimeTrans.SoundCaptions.Native;
using RealTimeTrans.UI;

namespace RealTimeTrans.SoundCaptions;

/// <summary>
/// Runs sound caption mode: connects monitor events to the rule engine and the overlay.
/// Create, start and control it on the UI thread.
/// </summary>
public sealed class SoundCaptionController : IDisposable
{
    public const string MonitorOwner = "captions";

    private readonly SoundEventMonitor _monitor;
    private readonly SoundCaptionEngine _engine;
    private readonly SoundCaptionWindow _window;
    private readonly HashSet<SoundEventKind> _kinds;
    private bool _disposed;

    public bool IsPaused { get; private set; }
    public bool IsUnlocked => _window.IsUnlocked;

    public event EventHandler? SettingsRequested;
    public event EventHandler? SwitchModeRequested;
    public event EventHandler? PositionSaved;

    public SoundCaptionController(SoundEventMonitor monitor, SoundCaptionSettings settings)
    {
        _monitor = monitor;
        _engine = new SoundCaptionEngine(settings.ActiveRules);
        _kinds = SoundCaptionPresets.RequiredKinds(settings.ActiveRules);

        _window = new SoundCaptionWindow(settings);
        _window.SettingsRequested += (s, e) => SettingsRequested?.Invoke(s, e);
        _window.SwitchModeRequested += (s, e) => SwitchModeRequested?.Invoke(s, e);
        _window.PositionSaved += (s, e) => PositionSaved?.Invoke(s, e);
    }

    public void Start()
    {
        _window.Show();
        _monitor.EventRaised += OnEventRaised;
        _monitor.Acquire(MonitorOwner, _kinds);
    }

    // Monitor thread. Engine and window state only change on the UI thread.
    private void OnEventRaised(SoundEvent e)
    {
        _window.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || IsPaused)
                return;

            if (_engine.Process(e, Environment.TickCount64) is { } caption)
                _window.ShowCaption(caption);
        });
    }

    public void Pause()
    {
        IsPaused = true;
        _window.ClearCaptions();
    }

    public void Resume() => IsPaused = false;

    public bool IsVisible => _window.IsVisible;

    public void SetVisible(bool visible)
    {
        if (visible) _window.Show();
        else _window.Hide();
    }

    public void ToggleUnlocked() => _window.SetUnlocked(!_window.IsUnlocked);

    public void Lock() => _window.SetUnlocked(false);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // Unlocking and then leaving should still keep the position the user dragged to.
        _window.SetUnlocked(false);

        _monitor.EventRaised -= OnEventRaised;
        _monitor.Release(MonitorOwner);
        _window.Close();
    }
}
