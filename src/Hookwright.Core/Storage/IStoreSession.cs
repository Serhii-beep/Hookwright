namespace Hookwright.Core.Storage;

/// <summary>
/// One unit of work over the store: every store a caller may need, over one connection.
/// </summary>
/// <remarks>
/// A session is opened for one piece of work and disposed after it. Two callers must not share
/// one. What <see cref="Events"/> stages is made durable only by the <see cref="IWebhookEventStore.CommitAsync"/>
/// of the same session.
/// </remarks>
public interface IStoreSession : IAsyncDisposable
{
    /// <summary>
    /// Subscribers.
    /// </summary>
    ISubscriberStore Subscribers { get; }

    /// <summary>
    /// Endpoints and their signing keys.
    /// </summary>
    IWebhookEndpointStore Endpoints { get; }

    /// <summary>
    /// Events, as a publisher writes them.
    /// </summary>
    IWebhookEventStore Events { get; }

    /// <summary>
    /// Deliveries, as the dispatcher claims and completes them.
    /// </summary>
    IDeliveryLeaseStore Deliveries { get; }

    /// <summary>
    /// History that has aged out, as the pruner removes it.
    /// </summary>
    IRetentionStore Retention { get; }
}