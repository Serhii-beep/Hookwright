using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Events;
using Hookwright.Core.Storage;

using Microsoft.EntityFrameworkCore;

namespace Hookwright.EntityFrameworkCore.Stores;

/// <summary>
/// <see cref="IDeliveryLeaseStore"/> over Entity Framework Core.
/// </summary>
public abstract class EfDeliveryLeaseStore : IDeliveryLeaseStore
{
    /// <summary>
    /// The most deliveries one claim sets aside beside the ones it came to. A partition
    /// deeper than this is set aside over several claims, so that no claim is held up by
    /// one long write.
    /// </summary>
    protected const int BlockedAtOnce = 1000;

    /// <summary>
    /// Creates the store.
    /// </summary>
    protected EfDeliveryLeaseStore(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        Context = context;
    }

    /// <summary>
    /// The context holding Hookwright's tables, for a provider writing its own claim SQL.
    /// </summary>
    protected DbContext Context { get; }

    /// <summary>
    /// The order the database keeps endpoint ids in, which is the order a claim serves endpoints in.
    /// </summary>
    protected abstract IComparer<Guid> EndpointOrder { get; }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ClaimedDelivery>> ClaimAsync(
        string leaseOwner,
        int batchSize,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ClaimedBatch batch = await ClaimAsync(
            leaseOwner, batchSize, leaseDuration, now, ClaimRound.FromTheStart(batchSize), cancellationToken)
            .ConfigureAwait(false);

        return batch.Deliveries;
    }

    /// <inheritdoc />
    public async Task<ClaimedBatch> ClaimAsync(
        string leaseOwner,
        int batchSize,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        ClaimRound round,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leaseDuration.Ticks);
        ArgumentNullException.ThrowIfNull(round);

        DateTimeOffset leaseExpireAt = now + leaseDuration;
        Guid after = round.After?.Value ?? Guid.Empty;

        IReadOnlyList<TakenDelivery> ahead = await TakeAsync(
            leaseOwner, batchSize, now, leaseExpireAt, round, after, Guid.AllBitsSet, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<TakenDelivery> behind = [];

        if (ahead.Count < batchSize && round.After is not null)
        {
            behind = await TakeAsync(
                leaseOwner, batchSize - ahead.Count, now, leaseExpireAt, round, Guid.Empty, after, cancellationToken)
                .ConfigureAwait(false);
        }

        Guid[] blocked = [.. ahead.Concat(behind).Where(taken => taken.Blocked).Select(taken => taken.Id)];

        if (blocked.Length > 0)
        {
            await RetriedAsync(
                async token =>
                {
                    await BlockBehindAsync(blocked, token).ConfigureAwait(false);

                    return await UnblockNextAsync(blocked, token).ConfigureAwait(false);
                },
                cancellationToken)
                .ConfigureAwait(false);
        }

        IReadOnlyList<ClaimedDelivery> claimed = await ProjectClaimedAsync(
            leaseOwner,
            [.. ahead.Concat(behind).Where(taken => !taken.Blocked).Select(taken => DeliveryId.FromGuid(taken.Id))],
            now,
            cancellationToken)
            .ConfigureAwait(false);
        HashSet<Guid> wrapped = [.. behind.Select(taken => taken.Id)];

        List<ClaimedDelivery> served =
        [
            .. claimed
                .OrderBy(delivery => wrapped.Contains(delivery.DeliveryId.Value))
                .ThenBy(delivery => delivery.EndpointId.Value, EndpointOrder)
                .ThenBy(delivery => delivery.DeliveryId.Value)
        ];

        return new ClaimedBatch(served, ResumeAfter(ahead, behind, batchSize)) { Blocked = blocked.Length };
    }

    /// <inheritdoc />
    public async Task<CompletionReport> CompleteAsync(
        string leaseOwner,
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        ArgumentNullException.ThrowIfNull(completions);

        if (completions.Count == 0)
        {
            return new CompletionReport(0, []);
        }

        CompletionReport report = Context.Database.CurrentTransaction is null
            ? await Context.Database.CreateExecutionStrategy()
                .ExecuteInTransactionAsync(
                    token => WriteAsync(leaseOwner, completions, token),
                    token => IsWrittenAsync(leaseOwner, completions, token),
                    cancellationToken)
                .ConfigureAwait(false)
            : await WriteAsync(leaseOwner, completions, cancellationToken).ConfigureAwait(false);

        Guid[] finished =
        [
            .. completions.Where(completion => completion.FreesPartition).Select(completion => completion.DeliveryId.Value)
        ];

        if (finished.Length > 0)
        {
            int unblocked = await RetriedAsync(token => UnblockNextAsync(finished, token), cancellationToken)
                .ConfigureAwait(false);

            report = report with { Unblocked = unblocked };
        }

        return report;
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<ReclaimedLeases>> ReclaimExpiredLeasesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<string?> owners = await Expired(now)
            .Select(delivery => delivery.LeaseOwner)
            .Distinct()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        List<ReclaimedLeases> reclaimed = [];

        foreach (string owner in owners.OfType<string>())
        {
            int count = await Expired(now)
                .Where(delivery => delivery.LeaseOwner == owner)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(delivery => delivery.State, DeliveryState.Pending)
                        .SetProperty(delivery => delivery.NextAttemptAt, now)
                        .SetProperty(delivery => delivery.LeaseOwner, (string?)null)
                        .SetProperty(delivery => delivery.LeaseExpiresAt, (DateTimeOffset?)null),
                    cancellationToken)
                .ConfigureAwait(false);

            if (count > 0)
            {
                reclaimed.Add(new ReclaimedLeases(owner, count));
            }
        }

        return reclaimed;
    }

    /// <inheritdoc />
    public async Task<int> ReleaseAsync(string leaseOwner, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);

        return await Context.Set<Delivery>()
            .Where(delivery => delivery.State == DeliveryState.InFlight && delivery.LeaseOwner == leaseOwner)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(delivery => delivery.State, DeliveryState.Pending)
                    .SetProperty(delivery => delivery.NextAttemptAt, now)
                    .SetProperty(delivery => delivery.LeaseOwner, (string?)null)
                    .SetProperty(delivery => delivery.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(delivery => delivery.AttemptCount, delivery => delivery.AttemptCount - 1),
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public abstract Task<int> UnblockAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Goes through due deliveries endpoint by endpoint in the database's order of endpoint ids,
    /// from the endpoint after <paramref name="after"/> as far as <paramref name="upTo"/>. A
    /// delivery with no partition, or the oldest unfinished one of its partition, is leased to
    /// <paramref name="leaseOwner"/>. One that has an older unfinished delivery of its partition
    /// ahead of it is set aside as <see cref="DeliveryState.Blocked"/> instead.
    /// </summary>
    /// <param name="leaseOwner">The worker the deliveries are leased to.</param>
    /// <param name="count">The most deliveries to take or set aside.</param>
    /// <param name="now">The current instant: a delivery is due if its next attempt is no later.</param>
    /// <param name="leaseExpiresAt">When the leases lapse.</param>
    /// <param name="round">How many deliveries each endpoint may give.</param>
    /// <param name="after">The endpoint to start after, itself left out.</param>
    /// <param name="upTo">The last endpoint to serve.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The deliveries the walk came to, each taken or set aside.</returns>
    protected abstract Task<IReadOnlyList<TakenDelivery>> TakeAsync(
        string leaseOwner,
        int count,
        DateTimeOffset now,
        DateTimeOffset leaseExpiresAt,
        ClaimRound round,
        Guid after,
        Guid upTo,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets aside, as <see cref="DeliveryState.Blocked"/>, deliveries still in the queue that share
    /// a partition with one of <paramref name="blocked"/> and were created after it, up to
    /// <see cref="BlockedAtOnce"/> of them. What follows a delivery that waits, waits as well.
    /// </summary>
    /// <param name="blocked">Deliveries a claim has just set aside.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <remarks>
    /// Must not wait for a row another transaction holds. A delivery it cannot have now stays in
    /// the queue, and the next claim that comes to it sets it aside.
    /// </remarks>
    protected abstract Task BlockBehindAsync(IReadOnlyList<Guid> blocked, CancellationToken cancellationToken);

    /// <summary>
    /// Returns to the queue the oldest unfinished delivery of each partition that one of
    /// <paramref name="known"/> belongs to, where that delivery was set aside.
    /// </summary>
    /// <param name="known">Deliveries whose partitions are looked at, finished or not.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many deliveries were returned to the queue.</returns>
    /// <remarks>
    /// Must not hold one delivery's row while it waits for another's: two of these run at once, by
    /// two workers, over the same partitions in a different order.
    /// </remarks>
    protected abstract Task<int> UnblockNextAsync(IReadOnlyList<Guid> known, CancellationToken cancellationToken);

    /// <summary>
    /// Writes each completion to its delivery for every delivery whose lease
    /// <paramref name="leaseOwner"/> still holds.
    /// </summary>
    /// <returns>How many deliveries were still under the lease and were written.</returns>
    protected virtual async Task<int> UpdateDeliveriesAsync(
        string leaseOwner,
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        int applied = 0;

        foreach (DeliveryCompletion completion in completions)
        {
            applied += completion.NextAttemptAt is { } nextAttemptAt
                ? await RequeueAsync(completion, nextAttemptAt, leaseOwner, cancellationToken).ConfigureAwait(false)
                : await FinishAsync(completion, leaseOwner, cancellationToken).ConfigureAwait(false);
        }

        return applied;
    }

    /// <summary>
    /// Updates endpoints for the specified delivery completions.
    /// </summary>
    /// <param name="completions">The delivery completions to apply.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A task that represents the asynchronous update operation.</returns>
    protected virtual async Task UpdateEndpointsAsync(
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(completions);

        IReadOnlyDictionary<WebhookEndpointId, EndpointHealthDelta> deltas = EndpointHealthDelta.From(completions);
        WebhookEndpointId[] answering =
        [
            .. deltas.Where(delta => delta.Value.ClearsFailures).Select(delta => delta.Key)
        ];
        List<WebhookEndpointId> recovering = [];

        if (answering.Length > 0)
        {
            recovering = await Enabled()
                .Where(endpoint => answering.Contains(endpoint.Id)
                    && (endpoint.ConsecutiveFailures > 0 || endpoint.FailingSince != null))
                .Select(endpoint => endpoint.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        foreach ((WebhookEndpointId endpointId, EndpointHealthDelta delta) in deltas.OrderBy(delta => delta.Key.Value))
        {
            if (delta.ClearsFailures)
            {
                if (recovering.Contains(endpointId))
                {
                    await ClearFailuresAsync(endpointId, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (delta.Answered)
            {
                await ResetFailuresAsync(endpointId, delta, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await AddFailuresAsync(endpointId, delta, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Gathers everything a worker needs for deliveries it has just claimed, and leaves out any
    /// that <paramref name="leaseOwner"/> no longer holds.
    /// </summary>
    protected async Task<IReadOnlyList<ClaimedDelivery>> ProjectClaimedAsync(
        string leaseOwner,
        IReadOnlyList<DeliveryId> deliveryIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deliveryIds);

        if (deliveryIds.Count == 0)
        {
            return [];
        }

        DeliveryId[] ids = [.. deliveryIds];

        var rows = await Context.Set<Delivery>()
            .AsNoTracking()
            .Where(delivery => ids.Contains(delivery.Id) && delivery.LeaseOwner == leaseOwner)
            .Join(
                Context.Set<WebhookEvent>().AsNoTracking(),
                delivery => delivery.EventId,
                published => published.Id,
                (delivery, published) => new { Delivery = delivery, Event = published })
            .Join(
                Context.Set<WebhookEndpoint>().AsNoTracking(),
                pair => pair.Delivery.EndpointId,
                endpoint => endpoint.Id,
                (pair, endpoint) => new { pair.Delivery, pair.Event, Endpoint = endpoint })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyDictionary<WebhookEndpointId, List<EndpointSecret>> keys =
            await LoadSigningKeysAsync([.. rows.Select(row => row.Endpoint.Id).Distinct()], now, cancellationToken)
                .ConfigureAwait(false);

        return
        [
            .. rows.Select(row => new ClaimedDelivery
            {
                DeliveryId = row.Delivery.Id,
                AttemptCount = row.Delivery.AttemptCount,
                LeaseExpiresAt = row.Delivery.LeaseExpiresAt
                    ?? throw new InvalidOperationException(
                        $"Delivery {row.Delivery.Id} was claimed without a lease expiry."),
                EventId = row.Event.Id,
                EventType = row.Event.Type,
                Payload = row.Event.Payload,
                Headers = row.Event.Headers,
                EndpointId = row.Endpoint.Id,
                Url = row.Endpoint.Url,
                Secrets = keys.TryGetValue(row.Endpoint.Id, out List<EndpointSecret>? found) ? found : [],
                SubscriberId = row.Endpoint.SubscriberId,
                EndpointHealth = row.Endpoint.Health,
                ConsecutiveFailures = row.Endpoint.ConsecutiveFailures,
                FailingSince = row.Endpoint.FailingSince,
                RateLimitPerSecond = row.Endpoint.RateLimitPerSecond,
                PartitionKey = row.Delivery.PartitionKey
            })
        ];
    }

    private static EndpointHealth HealthFor(int failures)
    {
        if (failures >= EndpointCircuit.OpenAfter)
        {
            return EndpointHealth.Failing;
        }

        return failures >= EndpointCircuit.DegradeAfter ? EndpointHealth.Degraded : EndpointHealth.Healthy;
    }

    private WebhookEndpointId? ResumeAfter(
        IReadOnlyList<TakenDelivery> ahead,
        IReadOnlyList<TakenDelivery> behind,
        int batchSize)
    {
        if (ahead.Count + behind.Count < batchSize)
        {
            return null;
        }

        IReadOnlyList<TakenDelivery> last = behind.Count > 0 ? behind : ahead;

        return WebhookEndpointId.FromGuid(last.Select(taken => taken.EndpointId).Max(EndpointOrder));
    }

    private async Task<IReadOnlyDictionary<WebhookEndpointId, List<EndpointSecret>>> LoadSigningKeysAsync(
        WebhookEndpointId[] endpointIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<EndpointSecret> candidates = await Context.Set<EndpointSecret>()
            .AsNoTracking()
            .Where(secret => endpointIds.Contains(secret.EndpointId)
                && (secret.ValidUntil == null || secret.ValidUntil > now))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return candidates
            .Where(secret => secret.IsActiveAt(now))
            .GroupBy(secret => secret.EndpointId)
            .ToDictionary(group => group.Key, group => group.ToList());
    }

    private async Task<int> RequeueAsync(
        DeliveryCompletion completion,
        DateTimeOffset nextAttemptAt,
        string leaseOwner,
        CancellationToken cancellationToken)
    {
        int attemptsGivenBack = completion.GivesBackAttempt ? 1 : 0;

        return await GuardedByLease(completion, leaseOwner)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(delivery => delivery.State, completion.State)
                    .SetProperty(delivery => delivery.NextAttemptAt, nextAttemptAt)
                    .SetProperty(delivery => delivery.CompletedAt, (DateTimeOffset?)null)
                    .SetProperty(delivery => delivery.LeaseOwner, (string?)null)
                    .SetProperty(delivery => delivery.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(delivery => delivery.AttemptCount, delivery => delivery.AttemptCount - attemptsGivenBack),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<int> FinishAsync(
        DeliveryCompletion completion,
        string leaseOwner,
        CancellationToken cancellationToken)
    {
        return await GuardedByLease(completion, leaseOwner)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(delivery => delivery.State, completion.State)
                    .SetProperty(delivery => delivery.CompletedAt, completion.CompletedAt)
                    .SetProperty(delivery => delivery.LeaseOwner, (string?)null)
                    .SetProperty(delivery => delivery.LeaseExpiresAt, (DateTimeOffset?)null),
                cancellationToken)
            .ConfigureAwait(false);
    }

    // EF Core hands a query, a save and a bulk update to the context's execution strategy by
    // itself. A statement that a provider wrote out, it runs as it is, so those go through here.
    private Task<int> RetriedAsync(Func<CancellationToken, Task<int>> statement, CancellationToken cancellationToken)
    {
        return Context.Database.CreateExecutionStrategy().ExecuteAsync(statement, cancellationToken);
    }

    private async Task<CompletionReport> WriteAsync(
        string leaseOwner,
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        int applied = await UpdateDeliveriesAsync(leaseOwner, completions, cancellationToken).ConfigureAwait(false);
        await UpdateEndpointsAsync(completions, cancellationToken).ConfigureAwait(false);
        List<WebhookEndpoint> retired = await RetireAsync(completions, cancellationToken).ConfigureAwait(false);
        DeliveryAttempt[] attempts = [.. completions.Select(completion => completion.Attempt).OfType<DeliveryAttempt>()];
        bool savepoints = Context.Database.AutoSavepointsEnabled;

        Context.Database.AutoSavepointsEnabled = false;
        Context.AddRange(attempts);

        try
        {
            await Context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Context.Database.AutoSavepointsEnabled = savepoints;

            foreach (object tracked in retired.Concat<object>(attempts))
            {
                Context.Entry(tracked).State = EntityState.Detached;
            }
        }

        return new CompletionReport(applied, retired);
    }

    private async Task<bool> IsWrittenAsync(
        string leaseOwner,
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        DeliveryAttempt? attempt = completions.Select(completion => completion.Attempt).OfType<DeliveryAttempt>().FirstOrDefault();

        if (attempt is not null)
        {
            return await Context.Set<DeliveryAttempt>()
                .AnyAsync(written => written.Id == attempt.Id, cancellationToken)
                .ConfigureAwait(false);
        }

        DeliveryId[] ids = [.. completions.Select(completion => completion.DeliveryId)];

        return !await Context.Set<Delivery>()
            .AnyAsync(delivery => ids.Contains(delivery.Id) && delivery.LeaseOwner == leaseOwner, cancellationToken)
            .ConfigureAwait(false);
    }

    private IQueryable<Delivery> GuardedByLease(DeliveryCompletion completion, string leaseOwner)
    {
        return Context.Set<Delivery>()
            .Where(delivery => delivery.Id == completion.DeliveryId && delivery.LeaseOwner == leaseOwner);
    }

    private IQueryable<Delivery> Expired(DateTimeOffset now)
    {
        return Context.Set<Delivery>()
            .Where(delivery => delivery.State == DeliveryState.InFlight && delivery.LeaseExpiresAt <= now);
    }

    private IQueryable<WebhookEndpoint> Enabled()
    {
        return Context.Set<WebhookEndpoint>().Where(endpoint => endpoint.Health != EndpointHealth.Disabled);
    }

    private async Task ClearFailuresAsync(WebhookEndpointId endpointId, CancellationToken cancellationToken)
    {
        await Enabled()
            .Where(endpoint => endpoint.Id == endpointId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(endpoint => endpoint.ConsecutiveFailures, 0)
                    .SetProperty(endpoint => endpoint.FailingSince, (DateTimeOffset?)null)
                    .SetProperty(endpoint => endpoint.Health, EndpointHealth.Healthy),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task ResetFailuresAsync(
        WebhookEndpointId endpointId,
        EndpointHealthDelta delta,
        CancellationToken cancellationToken)
    {
        EndpointHealth health = HealthFor(delta.Failures);

        await Enabled()
            .Where(endpoint => endpoint.Id == endpointId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(endpoint => endpoint.ConsecutiveFailures, delta.Failures)
                    .SetProperty(endpoint => endpoint.FailingSince, delta.FailingSince)
                    .SetProperty(endpoint => endpoint.Health, health),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task AddFailuresAsync(
        WebhookEndpointId endpointId,
        EndpointHealthDelta delta,
        CancellationToken cancellationToken)
    {
        int added = delta.Failures;
        DateTimeOffset? since = delta.FailingSince;

        await Enabled()
            .Where(endpoint => endpoint.Id == endpointId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(endpoint => endpoint.ConsecutiveFailures, endpoint => endpoint.ConsecutiveFailures + added)
                    .SetProperty(endpoint => endpoint.FailingSince, endpoint => endpoint.FailingSince ?? since)
                    .SetProperty(
                        endpoint => endpoint.Health,
                        endpoint => endpoint.ConsecutiveFailures + added >= EndpointCircuit.OpenAfter
                            ? EndpointHealth.Failing
                            : endpoint.ConsecutiveFailures + added >= EndpointCircuit.DegradeAfter
                                ? EndpointHealth.Degraded
                                : EndpointHealth.Healthy),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<List<WebhookEndpoint>> RetireAsync(
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        Dictionary<WebhookEndpointId, (string Reason, DateTimeOffset At)> retiring = [];

        foreach (DeliveryCompletion completion in completions)
        {
            if (completion.RetirementReason is { } reason)
            {
                DateTimeOffset at = completion.CompletedAt
                    ?? throw new InvalidOperationException(
                        $"Completion of {completion.DeliveryId} retires its endpoint without finishing the delivery.");

                retiring.TryAdd(completion.EndpointId, (reason, at));
            }
        }

        if (retiring.Count == 0)
        {
            return [];
        }

        WebhookEndpointId[] ids = [.. retiring.Keys];
        List<WebhookEndpoint> endpoints = await Context.Set<WebhookEndpoint>()
            .Where(endpoint => ids.Contains(endpoint.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        List<WebhookEndpoint> retired = [];

        foreach (WebhookEndpoint endpoint in endpoints)
        {
            if (!endpoint.IsEnabled)
            {
                continue;
            }

            (string reason, DateTimeOffset at) = retiring[endpoint.Id];
            endpoint.Disable(reason, at);
            retired.Add(endpoint);
        }

        return retired;
    }
}