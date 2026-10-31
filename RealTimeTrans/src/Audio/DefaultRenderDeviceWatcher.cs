using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace RealTimeTrans.Audio;

/// <summary>
/// Reports when Windows switches its default output device. Public because COM calls back
/// into IMMNotificationClient.
/// </summary>
public sealed class DefaultRenderDeviceWatcher : IMMNotificationClient, IDisposable
{
    private readonly Action _onChanged;
    private readonly object _lock = new();
    private MMDeviceEnumerator? _enumerator;
    private bool _disposed;

    public DefaultRenderDeviceWatcher(Action onChanged)
    {
        _onChanged = onChanged;

        // Register off the UI thread: Core Audio objects should not be created on an STA thread.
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
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"DefaultRenderDeviceWatcher start failed: {ex}");
            }
        });
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        // Fires once per role, so listen to a single role.
        if (flow == DataFlow.Render && role == Role.Multimedia)
            _onChanged();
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

            try { _enumerator?.UnregisterEndpointNotificationCallback(this); } catch { }
            _enumerator?.Dispose();
            _enumerator = null;
        }
    }
}
