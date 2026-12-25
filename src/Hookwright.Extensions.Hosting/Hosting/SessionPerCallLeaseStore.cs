using Hookwright.Core.Storage;

namespace Hookwright.Hosting;

/// <summary>
/// The lease store the engine sees: every call is a session of its own, opened for the call and
/// closed after it.
/// </summary>
/// <remarks>
/// The claimer, the writer, and the reaper live as long as the host and call from different
/// threads. A session is one unit of work and is not shared, so none outlives a call.
/// </remarks>
internal sealed class SessionPerCallLeaseStore : IDeliveryLeaseStore
{
    private readonly IHookwrightStore _store;

    public SessionPerCallLeaseStore(IHookwrightStore store)
    {
        _store = store;
    }

    public Task<IReadOnlyList<ClaimedDelivery>> ClaimAsync(
        string leaseOwner,
        int batchSize,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        return CallAsync(leases => leases.ClaimAsync(leaseOwner, batchSize, leaseDuration, now, cancellationToken));
    }

    public Task<ClaimedBatch> ClaimAsync(
        string leaseOwner,
        int batchSize,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        ClaimRound round,
        CancellationToken cancellationToken)
    {
        return CallAsync(leases => leases.ClaimAsync(leaseOwner, batchSize, leaseDuration, now, round, cancellationToken));
    }

    public Task<CompletionReport> CompleteAsync(
        string leaseOwner,
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        return CallAsync(leases => leases.CompleteAsync(leaseOwner, completions, cancellationToken));
    }

    public Task<IReadOnlyList<ReclaimedLeases>> ReclaimExpiredLeasesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        return CallAsync(leases => leases.ReclaimExpiredLeasesAsync(now, cancellationToken));
    }

    public Task<int> ReleaseAsync(string leaseOwner, DateTimeOffset now, CancellationToken cancellationToken)
    {
        return CallAsync(leases => leases.ReleaseAsync(leaseOwner, now, cancellationToken));
    }

    public Task<int> UnblockAsync(CancellationToken cancellationToken)
    {
        return CallAsync(leases => leases.UnblockAsync(cancellationToken));
    }

    private async Task<TResult> CallAsync<TResult>(Func<IDeliveryLeaseStore, Task<TResult>> call)
    {
        IStoreSession session = _store.OpenSession();

        await using (session.ConfigureAwait(false))
        {
            return await call(session.Deliveries).ConfigureAwait(false);
        }
    }
}