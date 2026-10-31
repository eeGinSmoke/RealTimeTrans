using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using RealTimeTrans.SoundCaptions.Core;

namespace RealTimeTrans.SoundCaptions.Native;

/// <summary>
/// Watches volume, mute and default-device notifications on the default output device.
/// This only subscribes to Core Audio notifications; it never opens an audio stream.
/// Public because COM needs to call back into IMMNotificationClient.
/// </summary>
public sealed class AudioEndpointWatcher : IMMNotificationClient, IDisposable
{
    private const float VolumeEpsilon = 0.001f;

    private readonly Action<SoundEvent> _raise;
    private readonly object _lock = new();
    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _device;
    private AudioEndpointVolume? _volume;
    private float _lastVolume;
    private bool _lastMuted;
    private volatile bool _disposed;

    public AudioEndpointWatcher(Action<SoundEvent> raise)
    {
        _raise = raise;

        // Core Audio objects must not be created on the monitor's STA thread.
        Task.Run(() =>
        {
            try
            {
                lock (_lock)
                {
                    if (_disposed) return;
                    _enumerator = new MMDeviceEnumerator();
                    _enumerator.RegisterEndpointNotificationCallback(this);
                }
                Rebind();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"AudioEndpointWatcher start failed: {ex}");
            }
        });
    }

    private void Rebind()
    {
        lock (_lock)
        {
            if (_disposed || _enumerator == null) return;
            ReleaseDevice();

            try
            {
                _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _volume = _device.AudioEndpointVolume;
                _lastVolume = _volume.MasterVolumeLevelScalar;
                _lastMuted = _volume.Mute;
                _volume.OnVolumeNotification += OnVolumeNotification;
            }
            catch (Exception ex)
            {
                // No output device right now. OnDefaultDeviceChanged rebinds when one appears.
                Debug.WriteLine($"AudioEndpointWatcher bind failed: {ex.Message}");
                ReleaseDevice();
            }
        }
    }

    private void ReleaseDevice()
    {
        if (_volume != null)
        {
            _volume.OnVolumeNotification -= OnVolumeNotification;
            _volume = null;
        }
        _device?.Dispose();
        _device = null;
    }

    private void OnVolumeNotification(AudioVolumeNotificationData data)
    {
        // Must not take _lock: releasing the device under that lock waits for this callback to return.
        // These callbacks arrive one at a time, and the fields are set before subscribing.
        if (_disposed) return;

        SoundEventKind? kind = null;
        if (data.Muted != _lastMuted)
            kind = SoundEventKind.MuteToggled;
        else if (Math.Abs(data.MasterVolume - _lastVolume) > VolumeEpsilon)
            kind = SoundEventKind.VolumeChanged;

        _lastMuted = data.Muted;
        _lastVolume = data.MasterVolume;

        if (kind is { } k)
            _raise(new SoundEvent(k));
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        // Fires once per role, so listen to a single role. Core Audio forbids calling back
        // into its API from this callback, so rebind on another thread.
        if (flow != DataFlow.Render || role != Role.Multimedia)
            return;

        _raise(new SoundEvent(SoundEventKind.AudioDeviceChanged));
        Task.Run(Rebind);
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    public void OnDeviceAdded(string pwstrDeviceId) { }
    public void OnDeviceRemoved(string deviceId) { }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;

            ReleaseDevice();
            try { _enumerator?.UnregisterEndpointNotificationCallback(this); } catch { }
            _enumerator?.Dispose();
            _enumerator = null;
        }
    }
}
