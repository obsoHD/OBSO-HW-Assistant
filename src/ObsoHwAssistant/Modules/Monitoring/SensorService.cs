namespace ObsoHwAssistant.Modules.Monitoring;

/// <summary>
/// Owns the one <see cref="SensorHub"/> of the process. Modules that need sensors (Monitors, Fans)
/// acquire it on start and release it on stop; it is opened lazily on a worker thread and closed when
/// the last user lets go, so "off means off" still holds when every sensor user is off.
/// </summary>
public sealed class SensorService : IDisposable
{
    readonly object _gate = new();
    SensorHub? _hub;
    int _users;

    public SensorHub Acquire()
    {
        lock (_gate)
        {
            _hub ??= new SensorHub(includeDrives: false);
            _users++;
            return _hub;
        }
    }

    public void Release()
    {
        SensorHub? close = null;
        lock (_gate)
        {
            if (_users == 0) return;
            if (--_users == 0) { close = _hub; _hub = null; }
        }
        close?.Dispose();
    }

    public void Dispose()
    {
        SensorHub? close;
        lock (_gate) { close = _hub; _hub = null; _users = 0; }
        close?.Dispose();
    }
}
