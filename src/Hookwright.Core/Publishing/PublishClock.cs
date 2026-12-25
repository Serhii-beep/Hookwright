namespace Hookwright.Core.Publishing;

/// <summary>
/// Stamps each publication later than the last one this process stamped.
/// </summary>
/// <remarks>
/// A partition's deliveries go in the order of their stamps, so two events published one after
/// the other must not carry the same instant, nor the second an earlier one because the clock
/// was set back between them. The step is a microsecond, the finest a stamp is kept at by every
/// database. A stamp is a place in the order and not a time to wait for: when a delivery is due
/// is read from the clock itself. Between two processes the order is as good as their clocks.
/// </remarks>
public sealed class PublishClock
{
    private long _last;

    /// <summary>
    /// The stamp for a publication made at <paramref name="now"/>: that instant in whole
    /// microseconds, or a microsecond after the last stamp given out if that is later.
    /// </summary>
    public DateTimeOffset Next(DateTimeOffset now)
    {
        long instant = now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerMicrosecond);

        while (true)
        {
            long last = Volatile.Read(ref _last);
            long next = instant > last ? instant : last + TimeSpan.TicksPerMicrosecond;

            if (Interlocked.CompareExchange(ref _last, next, last) == last)
            {
                return new DateTimeOffset(next, TimeSpan.Zero);
            }
        }
    }
}