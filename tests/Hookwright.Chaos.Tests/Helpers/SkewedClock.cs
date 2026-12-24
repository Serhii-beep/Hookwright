namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class SkewedClock : TimeProvider
{
    private readonly TimeSpan _ahead;

    public SkewedClock(TimeSpan ahead)
    {
        _ahead = ahead;
    }

    public override DateTimeOffset GetUtcNow()
    {
        return System.GetUtcNow() + _ahead;
    }
}