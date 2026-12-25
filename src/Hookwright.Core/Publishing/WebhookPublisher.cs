using System.Buffers;
using System.Text;
using System.Text.Json;

using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Events;
using Hookwright.Core.Storage;
using Hookwright.Core.Subscribers;

namespace Hookwright.Core.Publishing;

/// <summary>
/// Publishes through the store: one session, and one commit, for each event.
/// </summary>
/// <remarks>
/// What is stored as the event's payload is the whole body a consumer receives:
/// <c>{"type":...,"timestamp":...,"data":...}</c>, written once, here. Nothing downstream serialises
/// it again, because the signature is over these bytes.
/// </remarks>
public sealed class WebhookPublisher : IWebhookPublisher
{
    private readonly IHookwrightStore _store;
    private readonly IPayloadSerializer _serializer;
    private readonly PublishClock _clock;
    private readonly DispatchWakeUp _wakeUp;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the publisher.
    /// </summary>
    /// <param name="store">Where events and deliveries are written.</param>
    /// <param name="serializer">Turns a payload into the event's data.</param>
    /// <param name="clock">Stamps each event later than the last.</param>
    /// <param name="wakeUp">Told when deliveries have been committed.</param>
    /// <param name="timeProvider">The clock.</param>
    public WebhookPublisher(
        IHookwrightStore store,
        IPayloadSerializer serializer,
        PublishClock clock,
        DispatchWakeUp wakeUp,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(wakeUp);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _store = store;
        _serializer = serializer;
        _clock = clock;
        _wakeUp = wakeUp;
        _time = timeProvider;
    }

    /// <inheritdoc />
    public async Task<WebhookEvent> PublishAsync<TPayload>(
        string eventType,
        TPayload payload,
        string subscriber,
        string? partitionKey = null,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriber);

        string type = eventType.Trim();

        if (!EventType.IsValidName(type))
        {
            throw new ArgumentException($"'{eventType}' is not a valid event type name.", nameof(eventType));
        }

        string data = _serializer.Serialize(payload);
        IStoreSession session = _store.OpenSession();

        await using (session.ConfigureAwait(false))
        {
            Subscriber owner = await session.Subscribers.FindByExternalIdAsync(subscriber.Trim(), cancellationToken).ConfigureAwait(false)
                ?? throw new UnknownSubscriberException(
                    $"No subscriber has the external id '{subscriber}'.");

            IReadOnlyList<WebhookEndpoint> endpoints = owner.IsEnabled
                ? await session.Endpoints.ListForSubscriberAsync(owner.Id, cancellationToken).ConfigureAwait(false)
                : [];

            // The stamp keeps the order of what this process publishes, and runs ahead of the clock
            // when the clock is set back. A delivery is due by the clock, never by a stamp ahead of it.
            DateTimeOffset now = _time.GetUtcNow();
            DateTimeOffset at = _clock.Next(now);
            DateTimeOffset due = now < at ? now : at;
            WebhookEvent published = WebhookEvent.Create(
                owner.Id, type, Envelope(type, at, data), at, partitionKey, idempotencyKey: null, headers);
            Delivery[] deliveries =
            [
                .. endpoints
                    .Where(endpoint => endpoint.IsEnabled && endpoint.SubscribesTo(published.Type))
                    .Select(endpoint => Delivery.Create(published.Id, endpoint.Id, endpoint.PartitionFor(published), at, due))
            ];

            session.Events.Append(EventPublication.Create(published, deliveries));
            await session.Events.CommitAsync(cancellationToken).ConfigureAwait(false);

            if (deliveries.Length > 0)
            {
                _wakeUp.Wake();
            }

            return published;
        }
    }

    private static string Envelope(string type, DateTimeOffset at, string data)
    {
        ArrayBufferWriter<byte> body = new();

        using Utf8JsonWriter writer = new(body);
        writer.WriteStartObject();
        writer.WriteString("type", type);
        writer.WriteString("timestamp", at.UtcDateTime);
        writer.WritePropertyName("data");
        writer.WriteRawValue(data);
        writer.WriteEndObject();

        writer.Flush();

        return Encoding.UTF8.GetString(body.WrittenSpan);
    }
}