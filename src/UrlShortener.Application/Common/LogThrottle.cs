namespace UrlShortener.Application.Common;

/// <summary>
/// Rate-limits a repetitive log message: at most one line per interval, reporting how many were suppressed.
/// Used for dependency warnings on hot paths — the profile of a redirect host under load showed 48 % of all
/// lock-wait time inside the console logger's queue while every failed store lookup logged a warning.
/// Rates are still visible through metrics; logs keep a sample with a count.
/// </summary>
public sealed class LogThrottle(TimeSpan interval, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private long _nextTicks;
    private long _suppressed;

    /// <summary>True when this call may log; <paramref name="suppressed"/> = calls swallowed since the last logged one.</summary>
    public bool TryEnter(out long suppressed)
    {
        var now = _time.GetUtcNow().UtcTicks;
        var next = Interlocked.Read(ref _nextTicks);
        if (now >= next && Interlocked.CompareExchange(ref _nextTicks, now + interval.Ticks, next) == next)
        {
            suppressed = Interlocked.Exchange(ref _suppressed, 0);
            return true;
        }

        Interlocked.Increment(ref _suppressed);
        suppressed = 0;
        return false;
    }
}
