using Hookwright.Core.Configuration;
using Hookwright.Core.Storage;

using Microsoft.Extensions.Logging;

namespace Hookwright.Dispatch;

/// <summary>
/// Returns the work of workers that died to the queue, by finding leases that lapsed.
/// </summary>
public sealed class LeaseReaper
{
    /// <summary>
    /// How many passes go by between two looks for deliveries left set aside behind nothing:
    /// one look for each lease duration, which is also how long a dead worker's deliveries wait.
    /// </summary>
    public const int PassesPerUnblock = 4;

    private readonly IDeliveryLeaseStore _store;
    private readonly DeliveryOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<LeaseReaper> _logger;

    /// <summary>
    /// Creates the reaper.
    /// </summary>
    public LeaseReaper(
        IDeliveryLeaseStore store,
        DeliveryOptions options,
        TimeProvider timeProvider,
        ILogger<LeaseReaper> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _options = options;
        _time = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// How often lapsed leases are looked for.
    /// </summary>
    public TimeSpan Period => _options.LeaseDuration / 4;

    /// <summary>
    /// Reaps at once and then every <see cref="Period"/>, until <paramref name="stoppingToken"/> is cancelled.
    /// The first pass, and every <see cref="PassesPerUnblock"/>th after it, also looks for deliveries left set aside.
    /// </summary>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(Period, _time);
        int pass = 0;

        try
        {
            do
            {
                await ReapAsync(stoppingToken).ConfigureAwait(false);

                if (pass++ % PassesPerUnblock == 0)
                {
                    await UnblockAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {

        }
        catch (Exception exception) when (stoppingToken.IsCancellationRequested && exception is not OperationCanceledException)
        {
            // The stop cut a pass short, and it did not end in a cancellation: SQL Server reports a
            // cancelled command as an error of its own.
        }
    }

    /// <summary>
    /// Returns every delivery whose lease has lapsed to the queue, once.
    /// </summary>
    /// <returns>
    /// What was recovered, by the worker that dropped it. Empty when the store
    /// could not be reached.
    /// </returns>
    public async Task<IReadOnlyList<ReclaimedLeases>> ReapAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<ReclaimedLeases> reclaimed;

        try
        {
            reclaimed = await _store.ReclaimExpiredLeasesAsync(_time.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            DispatchLog.ReapFailed(_logger, exception, Period);

            return [];
        }

        foreach (ReclaimedLeases dropped in reclaimed)
        {
            DispatchMetrics.Reclaimed.Add(dropped.Count);
            DispatchLog.Reclaimed(_logger, dropped.Count, dropped.LeaseOwner);
        }

        return reclaimed;
    }

    /// <summary>
    /// Returns to the queue the deliveries that were set aside behind another and have nothing
    /// unfinished ahead of them any more. A failure is logged and the next pass that looks tries
    /// again.
    /// </summary>
    /// <returns>How many deliveries were returned to the queue.</returns>
    public async Task<int> UnblockAsync(CancellationToken cancellationToken)
    {
        int unblocked;

        try
        {
            unblocked = await _store.UnblockAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            DispatchLog.UnblockFailed(_logger, ex, Period * PassesPerUnblock);

            return 0;
        }

        if (unblocked > 0)
        {
            DispatchMetrics.Stranded.Add(unblocked);
            DispatchLog.Unblocked(_logger, unblocked);
        }

        return unblocked;
    }
}