namespace Eighty80.Web.Services;

public sealed class PlaygroundSpendCap(TimeProvider timeProvider, int dailyCap = 2000)
{
    private readonly object _sync = new();
    private DateOnly _currentDay = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
    private int _used;

    public int DailyCap { get; } = Math.Max(1, dailyCap);

    public bool TryConsume()
    {
        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        lock (_sync)
        {
            if (today != _currentDay)
            {
                _currentDay = today;
                _used = 0;
            }

            if (_used >= DailyCap)
            {
                return false;
            }

            _used++;
            return true;
        }
    }

    public int RemainingToday
    {
        get
        {
            var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
            lock (_sync)
            {
                if (today != _currentDay)
                {
                    return DailyCap;
                }

                return Math.Max(0, DailyCap - _used);
            }
        }
    }
}
