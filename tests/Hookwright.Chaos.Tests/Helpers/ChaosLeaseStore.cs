using System.Collections.Concurrent;

using Hookwright.Core.Deliveries;
using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class ChaosLeaseStore : IDeliveryLeaseStore
{
    private readonly ChaosDatabase _database;
    private readonly DbContextOptions<HookwrightDbContext> _options;
    private readonly ConcurrentQueue<Exception> _failures = new();
    private volatile bool _killed;
    private int _acceptedThenLost;

    public ChaosLeaseStore(ChaosDatabase database, DbContextOptions<HookwrightDbContext> options)
    {
        _database = database;
        _options = options;
    }

    public IReadOnlyCollection<Exception> Failures => _failures;

    public int AcceptedThenLost => Volatile.Read(ref _acceptedThenLost);

    public void Kill()
    {
        _killed = true;
    }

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

    public async Task<CompletionReport> CompleteAsync(
        string leaseOwner,
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CallAsync(store => store.CompleteAsync(leaseOwner, completions, cancellationToken), cancellationToken);
        }
        catch (Exception) when (!_killed)
        {
            Interlocked.Add(
                ref _acceptedThenLost,
                completions.Count(completion => completion.Attempt is { Outcome: AttemptOutcome.Succeeded }));

            throw;
        }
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
        ObjectDisposedException.ThrowIf(_killed, this);

        try
        {
            await using HookwrightDbContext context = new(_options);
            T answer = await call(_database.LeaseStore(context));

            // A call the instance died in the middle of may have reached the database. Its answer reached nobody.
            ObjectDisposedException.ThrowIf(_killed, this);

            return answer;
        }
        catch (Exception exception) when (!_killed && !cancellationToken.IsCancellationRequested)
        {
            _failures.Enqueue(exception);

            throw;
        }
    }
}