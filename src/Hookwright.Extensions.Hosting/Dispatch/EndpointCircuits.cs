using System.Collections.Concurrent;

using Hookwright.Core.Configuration;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Storage;

namespace Hookwright.Dispatch;

/// <summary>
/// This instance's circuits, one per endpoint it has sent to.
/// </summary>
/// <remarks>
/// A circuit is made the first time a claim for its endpoint is seen, seeded from
/// the claim's view of the endpoint, and kept for the life of the instance: one per
/// endpoint ever sent to, which is bounded by the endpoints that exist. The ceiling
/// is <see cref="DeliveryOptions.MaxConnectionsPerEndpoint"/>. The claimer asks the
/// registry how much room each endpoint has before a claim, and is told by it when
/// an endpoint that had none has some again. Each claim also brings the endpoint's
/// rate limit as the store has it, and the circuit takes it.
/// </remarks>
public sealed class EndpointCircuits
{
    /// <summary>
    /// The most endpoints <see cref="Room"/> names.
    /// </summary>
    public const int MaxLimited = 256;

    private readonly ConcurrentDictionary<WebhookEndpointId, EndpointCircuit> _circuits = new();
    private readonly int _ceiling;
    private readonly TimeSpan _cooldown;
    private readonly TimeSpan _disableAfter;

    /// <summary>
    /// Creates the registry.
    /// </summary>
    /// <param name="delivery">The connections per endpoint, which is each circuit's ceiling.</param>
    /// <param name="circuit">The cooldown and the allowance every circuit is made with.</param>
    public EndpointCircuits(DeliveryOptions delivery, CircuitOptions circuit)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentNullException.ThrowIfNull(circuit);

        _ceiling = delivery.MaxConnectionsPerEndpoint;
        _cooldown = circuit.Cooldown;
        _disableAfter = circuit.DisableAfter;
    }

    /// <summary>
    /// Raised when an endpoint that had no room for another delivery has some again.
    /// </summary>
    public event EventHandler? RoomFreed;

    /// <summary>
    /// How many endpoints this instance has a circuit for.
    /// </summary>
    public int Count => _circuits.Count;

    /// <summary>
    /// The circuit for the endpoint <paramref name="claimed"/> is going to, made from the claim's
    /// view of the endpoint if this instance has not seen it before.
    /// </summary>
    public EndpointCircuit For(ClaimedDelivery claimed)
    {
        ArgumentNullException.ThrowIfNull(claimed);

        EndpointCircuit circuit = _circuits.GetOrAdd(
            claimed.EndpointId,
            static (_, seed) => seed.Circuits.Create(seed.Claimed),
            (Circuits: this, Claimed: claimed));

        circuit.Reconcile(claimed.FailingSince);
        circuit.LimitRate(claimed.RateLimitPerSecond);

        return circuit;
    }

    /// <summary>
    /// The circuit for <paramref name="endpointId"/>, or <see langword="null"/> if this instance
    /// has not sent to that endpoint.
    /// </summary>
    public EndpointCircuit? Find(WebhookEndpointId endpointId)
    {
        return _circuits.TryGetValue(endpointId, out EndpointCircuit? circuit) ? circuit : null;
    }

    /// <summary>
    /// The endpoints that have room for fewer deliveries than an idle, healthy one, each with its
    /// room: what the claimer tells the store a claim may take from them. <see cref="MaxLimited"/>
    /// at most, the closed circuits first and the tightest of those first.
    /// </summary>
    /// <param name="now">The current instant.</param>
    public IReadOnlyDictionary<WebhookEndpointId, int> Room(DateTimeOffset now)
    {
        List<KeyValuePair<WebhookEndpointId, int>> limited = [];
        List<KeyValuePair<WebhookEndpointId, int>> open = [];

        foreach ((WebhookEndpointId endpointId, EndpointCircuit circuit) in _circuits)
        {
            int room = circuit.Room(now);

            if (room >= _ceiling)
            {
                continue;
            }

            (circuit.ReopensAt is null ? limited : open).Add(KeyValuePair.Create(endpointId, room));
        }

        limited.Sort(static (left, right) => left.Value.CompareTo(right.Value));
        limited.AddRange(open);

        return limited.Take(MaxLimited).ToDictionary();
    }

    /// <summary>
    /// When the first of the endpoints that have no room now gets some by the clock alone: the
    /// pause it asked for is over, or its rate limit lets another delivery start. <see langword="null"/>
    /// when none is waiting for the clock.
    /// </summary>
    /// <param name="now">The current instant.</param>
    public DateTimeOffset? RoomAt(DateTimeOffset now)
    {
        DateTimeOffset? first = null;

        foreach ((_, EndpointCircuit circuit) in _circuits)
        {
            if (circuit.RoomAt(now) is { } at && (first is null || at < first))
            {
                first = at;
            }
        }

        return first;
    }

    private EndpointCircuit Create(ClaimedDelivery claimed)
    {
        EndpointCircuit circuit = new(_ceiling, _cooldown, _disableAfter, claimed.ConsecutiveFailures, claimed.FailingSince);

        circuit.RoomFreed += (_, _) => RoomFreed?.Invoke(this, EventArgs.Empty);

        return circuit;
    }
}