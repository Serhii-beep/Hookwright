using System.Threading.Channels;

using Hookwright.Core.Configuration;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Storage;

using Microsoft.Extensions.Logging;

namespace Hookwright.Dispatch;

/// <summary>
/// Takes due deliveries out of the store under this worker's lease and hands them downstream,
/// never faster than the downstream takes them.
/// </summary>
/// <remarks>
/// Backpressure is the room in <see cref="Deliveries"/>: a claim is sized to what fits, and when
/// nothing fits nothing is claimed, so a slow pipeline shows up as fewer leases held rather than
/// as memory. The buffer holds two batches, one being handed out and one waiting, so that a claim
/// round trip never leaves workers idle, and no more, so that a lease is never held long before
/// anyone works on it. A claim serves endpoints in turn and takes up the round where the last one
/// stopped. It takes no more for an endpoint than the endpoint's circuit has room for, so that
/// nothing is claimed only to be handed straight back, and it is woken when an endpoint that had
/// no room has some again. Room that comes by the clock, when a rate limit lets another delivery
/// start or a pause an endpoint asked for is over, wakes nobody, so no pause outlasts the first
/// such moment. A claim that set deliveries aside, because they wait behind others of their
/// partition, is followed by another at once: part of its turn went on them.
/// </remarks>
public sealed class DeliveryClaimer
{
    private readonly IDeliveryLeaseStore _store;
    private readonly DeliveryOptions _options;
    private readonly EndpointCircuits _circuits;
    private readonly TimeProvider _time;
    private readonly ILogger<DeliveryClaimer> _logger;
    private readonly Channel<ClaimedDelivery> _deliveries;
    private readonly int _capacity;
    private readonly ClaimPacing _pacing;
    private TaskCompletionSource _wake = NewWake();
    private WebhookEndpointId? _after;
    private DateTimeOffset? _roomAt;

    /// <summary>
    /// Creates the claimer.
    /// </summary>
    /// <param name="store">Where deliveries are claimed from, and handed back to.</param>
    /// <param name="options">Batch size, lease duration, and the poll interval.</param>
    /// <param name="circuits">How much room each endpoint has, and when one gets room again.</param>
    /// <param name="workerId">This worker's name, from <see cref="Core.Deliveries.WorkerIdentity"/>.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="logger">Logger.</param>
    public DeliveryClaimer(
        IDeliveryLeaseStore store,
        DeliveryOptions options,
        EndpointCircuits circuits,
        string workerId,
        TimeProvider timeProvider,
        ILogger<DeliveryClaimer> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(circuits);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _options = options;
        _circuits = circuits;
        WorkerId = workerId;
        _time = timeProvider;
        _logger = logger;
        _capacity = 2 * options.BatchSize;
        _pacing = new ClaimPacing(options.PollInterval);
        _deliveries = Channel.CreateBounded<ClaimedDelivery>(new BoundedChannelOptions(_capacity)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        circuits.RoomFreed += (_, _) => Wake();
    }

    /// <summary>
    /// Names this worker on every lease it takes and every attempt it makes.
    /// </summary>
    public string WorkerId { get; }

    /// <summary>
    /// Claimed deliveries, in the order they were claimed. Completes once <see cref="RunAsync"/> has stopped.
    /// </summary>
    /// <remarks>
    /// Each one is expected by its endpoint's circuit. Whoever read it asks that circuit to admit it,
    /// or withdraws it.
    /// </remarks>
    public ChannelReader<ClaimedDelivery> Deliveries => _deliveries.Reader;

    /// <summary>
    /// Claims until <paramref name="stoppingToken"/> is cancelled, then completes <see cref="Deliveries"/>.
    /// </summary>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _deliveries.Writer.WaitToWriteAsync(stoppingToken).ConfigureAwait(false))
            {
                int requested = Math.Min(_options.BatchSize, Math.Max(1, _capacity - _deliveries.Reader.Count));
                TimeSpan pause;

                try
                {
                    ClaimedBatch batch = await ClaimAsync(requested, stoppingToken).ConfigureAwait(false);

                    if (batch.Blocked > 0)
                    {
                        _pacing.Reset();
                        pause = TimeSpan.Zero;
                    }
                    else
                    {
                        pause = Sooner(_pacing.Next(batch.Deliveries.Count, _options.BatchSize));
                    }
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    pause = _pacing.Next(0, _options.BatchSize);
                    DispatchLog.ClaimFailed(_logger, exception, WorkerId, pause);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // The stop cut the claim short, and it did not end in a cancellation: SQL Server
                    // reports a cancelled command as an error of its own.
                    break;
                }

                if (pause > TimeSpan.Zero)
                {
                    await PauseAsync(pause, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {

        }
        finally
        {
            _deliveries.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Cuts the current pause short, because work was just committed or an endpoint has room again.
    /// </summary>
    public void Wake()
    {
        Volatile.Read(ref _wake).TrySetResult();
    }

    /// <summary>
    /// Hands back every delivery this worker still holds, due at once.
    /// </summary>
    /// <returns>How many deliveries were handed back.</returns>
    public async Task<int> ReleaseAsync(CancellationToken cancellationToken)
    {
        int released = await _store.ReleaseAsync(WorkerId, _time.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);

        if (released > 0)
        {
            DispatchMetrics.Released.Add(released);
            DispatchLog.Released(_logger, WorkerId, released);
        }

        return released;
    }

    private static TaskCompletionSource NewWake()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task<ClaimedBatch> ClaimAsync(int requested, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _time.GetUtcNow();
        ClaimRound round = new(_after, _options.MaxConnectionsPerEndpoint, _circuits.Room(now));
        _roomAt = _circuits.RoomAt(now);
        ClaimedBatch batch = await _store
            .ClaimAsync(WorkerId, requested, _options.LeaseDuration, now, round, cancellationToken)
            .ConfigureAwait(false);

        _after = batch.ResumeAfter;

        foreach (ClaimedDelivery delivery in batch.Deliveries)
        {
            _circuits.For(delivery).Expect();
            await _deliveries.Writer.WriteAsync(delivery, cancellationToken).ConfigureAwait(false);
        }

        if (HasRoomAgain(batch, round, now))
        {
            Wake();
        }

        if (batch.Deliveries.Count > 0)
        {
            DispatchMetrics.Claimed.Add(batch.Deliveries.Count);
            DispatchLog.Claimed(_logger, WorkerId, batch.Deliveries.Count);
        }

        if (batch.Blocked > 0)
        {
            DispatchMetrics.Blocked.Add(batch.Blocked);
        }

        return batch;
    }

    private bool HasRoomAgain(ClaimedBatch batch, ClaimRound round, DateTimeOffset now)
    {
        return batch.Deliveries
            .GroupBy(delivery => delivery.EndpointId)
            .Any(given => given.Count() >= round.Limits.GetValueOrDefault(given.Key, round.PerEndpoint)
                && _circuits.Find(given.Key) is { } circuit
                && circuit.Room(now) > 0);
    }

    private TimeSpan Sooner(TimeSpan pause)
    {
        if (_roomAt is not { } at)
        {
            return pause;
        }

        TimeSpan until = at - _time.GetUtcNow();

        if (until >= pause)
        {
            return pause;
        }

        return until > TimeSpan.Zero ? TimeSpan.FromMilliseconds(Math.Ceiling(until.TotalMilliseconds)) : TimeSpan.Zero;
    }

    private async Task PauseAsync(TimeSpan pause, CancellationToken cancellationToken)
    {
        if (_deliveries.Reader.Count >= _options.BatchSize)
        {
            TimeSpan held = pause < ClaimPacing.Floor ? pause : ClaimPacing.Floor;

            await Task.Delay(held, _time, cancellationToken).ConfigureAwait(false);
            pause -= held;

            if (pause <= TimeSpan.Zero)
            {
                return;
            }
        }

        TaskCompletionSource wake = Volatile.Read(ref _wake);
        using CancellationTokenSource timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task delay = Task.Delay(pause, _time, timer.Token);

        if (await Task.WhenAny(delay, wake.Task).ConfigureAwait(false) == wake.Task)
        {
            Interlocked.Exchange(ref _wake, NewWake());
            _pacing.Reset();
            await timer.CancelAsync().ConfigureAwait(false);

            return;
        }

        await delay.ConfigureAwait(false);
    }
}