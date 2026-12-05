namespace Hookwright.Core.Endpoints;

/// <summary>
/// Holds an endpoint to its rate limit: no more deliveries start in any one second than
/// the limit says.
/// </summary>
/// <remarks>
/// A sliding window, kept exactly. It remembers when each delivery of the last second
/// started, and another may start once fewer than the limit lie within a second of now,
/// so the delivery after a full second's worth starts a second after the first of them and
/// never sooner.
/// </remarks>
internal sealed class RateWindow
{
    /// <summary>
    /// The span a rate is counted over.
    /// </summary>
    public static readonly TimeSpan Span = TimeSpan.FromSeconds(1);

    private readonly Queue<DateTimeOffset> _starts = new();

    /// <summary>
    /// Creates the window.
    /// </summary>
    /// <param name="perSecond">The most deliveries that may start in any one second.</param>
    public RateWindow(int perSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(perSecond);

        PerSecond = perSecond;
    }

    /// <summary>
    /// Changes the limit and keeps what the window remembers.
    /// </summary>
    /// <param name="perSecond"></param>
    public void LimitTo(int perSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(perSecond);

        PerSecond = perSecond;
    }

    /// <summary>
    /// How many more deliveries may start now.
    /// </summary>
    /// <param name="now"></param>
    /// <returns></returns>
    public int Room(DateTimeOffset now)
    {
        Forget(now);

        return Math.Max(0, PerSecond - _starts.Count);
    }

    /// <summary>
    /// The most deliveries that may start in any one second.
    /// </summary>
    public int PerSecond { get; private set; }

    /// <summary>
    /// Starts one delivery now, if the window has room for it.
    /// </summary>
    /// <param name="now"></param>
    /// <returns></returns>
    public bool TryStart(DateTimeOffset now)
    {
        if (Room(now) == 0)
        {
            return false;
        }

        _starts.Enqueue(now);

        return true;
    }

    /// <summary>
    /// When the window, being full, next has room. <see langword="null"/> when it has room now.
    /// </summary>
    /// <param name="now"></param>
    /// <returns></returns>
    public DateTimeOffset? RoomAt(DateTimeOffset now)
    {
        Forget(now);

        int over = _starts.Count - PerSecond;

        return over < 0 ? null : _starts.ElementAt(over) + Span;
    }

    private void Forget(DateTimeOffset now)
    {
        while (_starts.TryPeek(out DateTimeOffset oldest) && now - oldest >= Span)
        {
            _starts.Dequeue();
        }
    }
}