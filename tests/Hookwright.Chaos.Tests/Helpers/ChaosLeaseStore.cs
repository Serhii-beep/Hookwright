using System.Collections.Concurrent;

using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class ChaosLeaseStore : IDeliveryLeaseStore
{
    private readonly ChaosDatabase _database;
    private readonly DbContextOptions<HookwrightDbContext> _options;
    private readonly ConcurrentQueue<Exception> _failures = new();

    public ChaosLeaseStore(ChaosDatabase database, DbContextOptions<HookwrightDbContext> options)
    {
        _database = database;
        _options = options;
    }

    public IReadOnlyCollection<Exception> Failures => _failures;

    public Task<IReadOnlyList<ClaimedDelivery>> ClaimAsync(
        string leaseOwner,
        int batchSize,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        return CallAsync(store => store.ClaimAsync(leaseOwner, batchSize, leaseDuration, now, cancellationToken), cancellationToken);
    }

    public Task<ClaimedBatch> ClaimAsync(
        string leaseOwner,
        int batchSize,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        ClaimRound round,
        CancellationToken cancellationToken)
    {
        return CallAsync(
            store => store.ClaimAsync(leaseOwner, batchSize, leaseDuration, now, round, cancellationToken), cancellationToken);
    }

    public Task<CompletionReport> CompleteAsync(
        string leaseOwner,
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        return CallAsync(store => store.CompleteAsync(leaseOwner, completions, cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<ReclaimedLeases>> ReclaimExpiredLeasesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        return CallAsync(store => store.ReclaimExpiredLeasesAsync(now, cancellationToken), cancellationToken);
    }

    public Task<int> ReleaseAsync(string leaseOwner, DateTimeOffset now, CancellationToken cancellationToken)
    {
        return CallAsync(store => store.ReleaseAsync(leaseOwner, now, cancellationToken), cancellationToken);
    }

    public Task<int> UnblockAsync(CancellationToken cancellationToken)
    {
        return CallAsync(store => store.UnblockAsync(cancellationToken), cancellationToken);
    }

    private async Task<T> CallAsync<T>(Func<IDeliveryLeaseStore, Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            await using HookwrightDbContext context = new(_options);

            return await call(_database.LeaseStore(context));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _failures.Enqueue(exception);

            throw;
        }
    }
}