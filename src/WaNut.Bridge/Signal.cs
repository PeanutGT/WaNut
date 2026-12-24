namespace WaNut.Bridge;

/// <summary>Wakes a loop that is waiting for its next round. Any number of calls before it looks count as one.</summary>
internal sealed class Signal
{
    // Never disposed: a late event may still set it while the bridge stops, and it holds no handle.
    private readonly SemaphoreSlim _set = new(0, 1);

    public void Set()
    {
        try
        {
            _set.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already set.
        }
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => _set.WaitAsync(timeout, cancellationToken);
}
