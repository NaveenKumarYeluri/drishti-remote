using DrishtiRemote.App.Services;

namespace DrishtiRemote.Tests.App;

/// <summary>In-memory host-presence slot for testing GUI/service host coordination.</summary>
public sealed class FakeHostPresence : IHostPresence
{
    private readonly object _gate = new();
    private bool _owned;
    private volatile bool _externalActive;

    public bool ExternalActive
    {
        get => _externalActive;
        set => _externalActive = value;
    }

    public int AcquireCount { get; private set; }

    public int ReleaseCount { get; private set; }

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _externalActive || _owned;
            }
        }
    }

    public IDisposable? TryAcquire()
    {
        lock (_gate)
        {
            if (_externalActive || _owned)
            {
                return null;
            }

            _owned = true;
            AcquireCount++;
            return new Lease(this);
        }
    }

    private void Release()
    {
        lock (_gate)
        {
            if (_owned)
            {
                _owned = false;
                ReleaseCount++;
            }
        }
    }

    private sealed class Lease(FakeHostPresence owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release();
            }
        }
    }
}
