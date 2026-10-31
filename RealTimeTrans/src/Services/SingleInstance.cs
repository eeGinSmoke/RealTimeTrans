using System.Threading;

namespace RealTimeTrans.Services;

/// <summary>
/// Keeps one copy of the app running. Starting it again wakes the running copy instead, so a
/// taskbar pin or desktop shortcut works as a way back to it.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\RealTimeTrans.SingleInstance";
    private const string SignalName = @"Local\RealTimeTrans.Activate";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _signal;
    private RegisteredWaitHandle? _wait;

    public bool IsFirst { get; }

    public SingleInstance()
    {
        _mutex = new Mutex(true, MutexName, out var createdNew);
        _signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName);
        IsFirst = createdNew;
    }

    /// <summary>Calls back on a thread pool thread whenever another copy starts.</summary>
    public void ListenForOtherInstances(Action onActivated)
    {
        _wait = ThreadPool.RegisterWaitForSingleObject(
            _signal, (_, _) => onActivated(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public void ActivateFirstInstance() => _signal.Set();

    public void Dispose()
    {
        _wait?.Unregister(null);
        _signal.Dispose();
        if (IsFirst)
            _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
