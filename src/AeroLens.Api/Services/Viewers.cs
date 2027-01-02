namespace AeroLens.Api.Services;

// Aircraft are only fetched while someone is looking
public class Viewers
{
    private int _connected;
    private DateTime _lastRequest;

    public bool Any => Volatile.Read(ref _connected) > 0 || DateTime.UtcNow - _lastRequest < TimeSpan.FromMinutes(1);

    public void Connected() => Interlocked.Increment(ref _connected);
    public void Disconnected() => Interlocked.Decrement(ref _connected);
    public void Requested() => _lastRequest = DateTime.UtcNow;
}
