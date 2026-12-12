using System.Threading;

namespace Flow.Launcher.Plugin.ClipboardPlus.Core.Data.Models;

// A single refresh may be in flight. A retained, uncancelled bare query is
// the only eligible target. Record changes while hidden are coalesced.
internal sealed class HistoryRefreshState<T> where T : class
{
    internal sealed class Ticket(T query, CancellationToken token, long revision)
    {
        internal T Query { get; } = query;
        internal CancellationToken Token { get; } = token;
        internal long Revision { get; set; } = revision;
        internal bool Ready { get; set; }
    }

    internal sealed record Request(Ticket Ticket, long Revision);

    private readonly object _gate = new();
    private Ticket? _current;
    private long _revision;
    private bool _visible, _running, _disposed;

    internal Ticket? Remember(T? query, CancellationToken token)
    {
        lock (_gate)
        {
            if (_disposed || token.IsCancellationRequested) return null;
            _current = query == null ? null : new Ticket(query, token, _revision);
            return _current;
        }
    }

    internal void CompleteInitial(Ticket? ticket)
    {
        lock (_gate)
        {
            if (ticket != null && ReferenceEquals(_current, ticket) &&
                !ticket.Token.IsCancellationRequested)
                ticket.Ready = true;
        }
    }

    internal void Changed()
    {
        lock (_gate) { if (!_disposed) _revision++; }
    }

    internal void SetVisible(bool visible)
    {
        lock (_gate)
        {
            if (_disposed || _visible == visible) return;
            _visible = visible;
            // Each reopen is also an explicit refresh opportunity. This avoids
            // retaining a stale host-side result even if no new event arrived.
            if (visible && _current != null) _revision++;
        }
    }

    private bool Eligible() => !_disposed && _visible &&
        _current is { Ready: true } && !_current.Token.IsCancellationRequested &&
        _current.Revision != _revision;

    internal Request? TryBegin()
    {
        lock (_gate)
        {
            if (_running || !Eligible()) return null;
            _running = true;
            return new Request(_current!, _revision);
        }
    }

    internal bool CanPublish(Request request)
    {
        lock (_gate) return !_disposed && _visible && ReferenceEquals(_current, request.Ticket) &&
            !request.Ticket.Token.IsCancellationRequested && _revision == request.Revision;
    }

    // Do not loop on a failed publication unless a newer request actually arrived.
    internal bool Complete(Request request, bool published)
    {
        lock (_gate)
        {
            _running = false;
            if (published && ReferenceEquals(_current, request.Ticket))
                request.Ticket.Revision = request.Revision;
            return Eligible() && (published || !ReferenceEquals(_current, request.Ticket) ||
                _revision != request.Revision);
        }
    }

    internal void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _current = null;
            _visible = false;
        }
    }
}
