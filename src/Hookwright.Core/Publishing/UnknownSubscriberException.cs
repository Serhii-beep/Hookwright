namespace Hookwright.Core.Publishing;

/// <summary>
/// Thrown when an event is published to a subscriber that was never registered.
/// </summary>
/// <remarks>
/// Publishing does not create subscribers. A mistyped id would otherwise invent a subscriber with
/// no endpoints, and the event would go nowhere without an error anywhere.
/// </remarks>
public sealed class UnknownSubscriberException : InvalidOperationException
{
    /// <summary>
    /// Creates the exception with a default message.
    /// </summary>
    public UnknownSubscriberException()
        : base("No subscriber has that external id.")
    {

    }

    /// <summary>
    /// Creates the exception with a specific message.
    /// </summary>
    public UnknownSubscriberException(string message)
        : base(message)
    {

    }

    /// <summary>
    /// Creates the exception with a specific message and cause.
    /// </summary>
    public UnknownSubscriberException(string message, Exception innerException)
        : base(message, innerException)
    {

    }
}