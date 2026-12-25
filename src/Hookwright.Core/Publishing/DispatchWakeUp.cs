namespace Hookwright.Core.Publishing;

/// <summary>
/// Says, within one process, that deliveries have just been committed, so that a dispatcher
/// need not wait for its next poll to find them.
/// </summary>
/// <remarks>
/// Polling remains the floor. A wake-up that nobody hears, because this instance does not
/// deliver, costs nothing, and another instance finds the deliveries on its own next poll.
/// </remarks>
public sealed class DispatchWakeUp
{
    /// <summary>
    /// Raised when deliveries have just been committed;
    /// </summary>
    public event EventHandler? Woken;

    /// <summary>
    /// Says that deliveries have just been committed.
    /// </summary>
    public void Wake()
    {
        Woken?.Invoke(this, EventArgs.Empty);
    }
}