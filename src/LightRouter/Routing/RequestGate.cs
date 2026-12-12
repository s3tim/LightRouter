namespace LightRouter.Routing;

/// <summary>Global admission gate so a burst cannot exhaust the single process.</summary>
public sealed class RequestGate
{
    private readonly SemaphoreSlim _slots;

    public RequestGate(int maxConcurrent) =>
        _slots = new SemaphoreSlim(Math.Clamp(maxConcurrent, 1, 256), Math.Clamp(maxConcurrent, 1, 256));

    public bool TryEnter(out IDisposable? lease)
    {
        if (_slots.Wait(0))
        {
            lease = new Lease(_slots);
            return true;
        }
        lease = null;
        return false;
    }

    private sealed class Lease : IDisposable
    {
        private SemaphoreSlim? _slots;
        public Lease(SemaphoreSlim slots) => _slots = slots;
        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }
}
