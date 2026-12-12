using System;

namespace Flow.Launcher.Plugin.ClipboardPlus.Core.Data.Models;

// Admission and lifecycle transitions share one short critical section. No
// clipboard access, callbacks, asynchronous waits or persistence under this lock.
internal sealed class MonitoringSession
{
    private readonly object _gate = new();
    private long _generation;
    private bool _enabled, _started, _disposed;

    internal bool Enabled
    {
        get { lock (_gate) return _enabled; }
        set
        {
            lock (_gate)
            {
                if (_disposed || _enabled == value) return;
                _enabled = value;
                _generation++;
            }
        }
    }

    internal bool Start()
    {
        lock (_gate)
        {
            if (_disposed || _started) return false;
            _started = true;
            _generation++;
            return true;
        }
    }

    internal bool Stop()
    {
        lock (_gate)
        {
            if (!_started) return false;
            _started = false;
            _generation++;
            return true;
        }
    }

    internal bool Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            _disposed = true;
            _started = false;
            _enabled = false;
            _generation++;
            return true;
        }
    }

    internal bool TryGetGeneration(out long generation)
    {
        lock (_gate)
        {
            generation = _generation;
            return _enabled && _started && !_disposed;
        }
    }

    internal bool IsCurrent(long generation)
    {
        lock (_gate) return _enabled && _started && !_disposed && _generation == generation;
    }

    // The successful check is the admission point; work admitted before Pause
    // may finish. Unadmitted work cannot produce history or cache side effects.
    internal bool TryAdmit(long generation) => IsCurrent(generation);

    internal bool TryUpdate(long generation, Action update)
    {
        lock (_gate)
        {
            if (!_enabled || !_started || _disposed || _generation != generation) return false;
            update();
            return true;
        }
    }
}
