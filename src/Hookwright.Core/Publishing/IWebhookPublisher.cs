using Hookwright.Core.Events;

namespace Hookwright.Core.Publishing;

/// <summary>
/// Publishes events to subscribers.
/// </summary>
public interface IWebhookPublisher
{
    /// <summary>
    /// Publishes an event to one subscriber, in a transaction of its own. The event is recorded, and
    /// a delivery is queued for each of the subscriber's enabled endpoints that asks for its type.
    /// </summary>
    /// <typeparam name="TPayload">The type of the payload.</typeparam>
    /// <param name="eventType">The event type name, such as <c>order.created</c>.</param>
    /// <param name="payload">What happened. It is serialised once, here, and sent as the event's <c>data</c>.</param>
    /// <param name="subscriber">The subscriber's external id: the host's own name for the customer.</param>
    /// <param name="partitionKey">
    /// Groups the events that an endpoint ordering by key delivers in the order they were published.
    /// Typically a resource id.
    /// </param>
    /// <param name="headers">Extra headers to send with the event.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The event as it was recorded.</returns>
    /// <exception cref="UnknownSubscriberException">No subscriber has that external id.</exception>
    /// <exception cref="ArgumentException">The event type, the partition key or a header is not acceptable.</exception>
    /// <remarks>
    /// An event published to a subscriber that is disabled, or that has no endpoint asking for it,
    /// is recorded all the same, with no deliveries.
    /// </remarks>
    Task<WebhookEvent> PublishAsync<TPayload>(
        string eventType,
        TPayload payload,
        string subscriber,
        string? partitionKey = null,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default);
}