using System.Threading.Channels;

using Hookwright.Core.Configuration;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Storage;

using Microsoft.Extensions.Logging;

namespace Hookwright.Dispatch;

/// <summary>
/// Writes the workers' results to the store in batches, and tells the host about the
/// endpoints a batch disabled.
/// </summary>
/// <remarks>
/// <para>
/// The channel the workers write to is bounded, two batches deep. A store that cannot
/// keep up fills it, the workers stall on it, the claimer's buffer fills behind them,
/// and the claimer stops claiming: backpressure reaches the database from the database,
/// and nothing in between grows. The notifier is called here, after the write, once per
/// endpoint the store says it disabled, so that an owner is told exactly once and only
/// about a disabling that has landed.
/// </para>
/// <para>
/// A batch that is not full waits <see cref="Linger"/> for company, with one exception. A
/// partition's deliveries go one at a time, and the next cannot go until the result of the one
/// before is written. So when results have returned a waiting delivery to the queue, the writer
/// takes their endpoint to have more waiting, and writes its next results at once, until some of
/// them return nothing.
/// </para>
/// </remarks>
public sealed class CompletionWriter
{
    /// <summary>
    /// How long a batch that is not full waits for company before it is written.
    /// </summary>
    public static readonly TimeSpan Linger = TimeSpan.FromMilliseconds(100);

    private readonly IDeliveryLeaseStore _store;
    private readonly IEndpointNotifier _notifier;
    private readonly int _batchSize;
    private readonly TimeProvider _time;
    private readonly ILogger<CompletionWriter> _logger;
    private readonly Channel<DeliveryCompletion> _completions;
    private readonly HashSet<WebhookEndpointId> _handingOver = [];

    /// <summary>
    /// Creates the writer.
    /// </summary>
    /// <param name="store">Where results are written.</param>
    /// <param name="notifier">Who is told when an endpoint is disabled.</param>
    /// <param name="options">The batch size, which is also the claim batch size.</param>
    /// <param name="workerId">The worker whose leases the results are written under.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="logger">Used for logging.</param>
    public CompletionWriter(
        IDeliveryLeaseStore store,
        IEndpointNotifier notifier,
        DeliveryOptions options,
        string workerId,
        TimeProvider timeProvider,
        ILogger<CompletionWriter> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _notifier = notifier;
        _batchSize = options.BatchSize;
        WorkerId = workerId;
        _time = timeProvider;
        _logger = logger;
        _completions = Channel.CreateBounded<DeliveryCompletion>(new BoundedChannelOptions(2 * options.BatchSize)
        {
            SingleWriter = false,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    /// <summary>
    /// The worker whose results these are.
    /// </summary>
    public string WorkerId { get; }

    /// <summary>
    /// Raised when results have been written that returned waiting delvieries to the queue: they
    /// can be claimed now, and could not a moment ago.
    /// </summary>
    public event EventHandler? Unblocked;

    /// <summary>
    /// Where the workers queue their results.
    /// </summary>
    public ChannelWriter<DeliveryCompletion> Completions => _completions.Writer;

    /// <summary>
    /// Says that nothing more will be queued, so that <see cref="RunAsync"/> returns once it has
    /// written what is there.
    /// </summary>
    public void Complete()
    {
        _completions.Writer.TryComplete();
    }

    /// <summary>
    /// Writes results as they come, a full batch at once and a partial one after <see cref="Linger"/>,
    /// until <see cref="Complete"/> has been called and the last result is written.
    /// </summary>
    public async Task RunAsync()
    {
        ChannelReader<DeliveryCompletion> reader = _completions.Reader;

        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            List<DeliveryCompletion> batch = new(_batchSize);

            await GatherAsync(reader, batch).ConfigureAwait(false);
            await WriteAsync(batch).ConfigureAwait(false);
        }
    }

    private bool Take(ChannelReader<DeliveryCompletion> reader, List<DeliveryCompletion> batch)
    {
        bool awaited = false;

        while (batch.Count < _batchSize && reader.TryRead(out DeliveryCompletion? completion))
        {
            batch.Add(completion);
            awaited |= completion.FreesPartition && _handingOver.Contains(completion.EndpointId);
        }

        return awaited;
    }

    private async Task GatherAsync(ChannelReader<DeliveryCompletion> reader, List<DeliveryCompletion> batch)
    {
        if (Take(reader, batch) || batch.Count >= _batchSize)
        {
            return;
        }

        using CancellationTokenSource linger = new(Linger, _time);

        try
        {
            while (batch.Count < _batchSize && await reader.WaitToReadAsync(linger.Token).ConfigureAwait(false))
            {
                if (Take(reader, batch))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (linger.IsCancellationRequested)
        {
            // The linger is over. What is in hand goes now.
        }
    }

    private async Task WriteAsync(List<DeliveryCompletion> batch)
    {
        CompletionReport report;

        try
        {
            report = await _store.CompleteAsync(WorkerId, batch, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Holding these would hold every worker behind them. Their deliveries stay in flight until
            // the reaper returns them, and are attempted again. That goes for a cancellation too: the
            // writer cancels nothing, so the store gave up on a call of its own.
            DispatchMetrics.Lost.Add(batch.Count);
            DispatchLog.ResultsLost(_logger, exception, WorkerId, batch.Count);

            return;
        }

        if (report.Applied < batch.Count)
        {
            // The store dropped results for leases this worker no longer held: another worker has
            // those deliveries now, and the attempt record says so.
            DispatchMetrics.Late.Add(batch.Count - report.Applied);
            DispatchLog.LateResults(_logger, WorkerId, report.Applied, batch.Count);
        }

        foreach (DeliveryCompletion completion in batch)
        {
            if (!completion.FreesPartition)
            {
                continue;
            }

            if (report.Unblocked > 0)
            {
                _handingOver.Add(completion.EndpointId);
            }
            else
            {
                _handingOver.Remove(completion.EndpointId);
            }
        }

        if (report.Unblocked > 0)
        {
            Unblocked?.Invoke(this, EventArgs.Empty);
        }

        foreach (WebhookEndpoint endpoint in report.Retired)
        {
            await NotifyAsync(endpoint).ConfigureAwait(false);
        }
    }

    private async Task NotifyAsync(WebhookEndpoint endpoint)
    {
        DispatchMetrics.EndpointsDisabled.Add(1);
        DispatchLog.EndpointDisabled(_logger, endpoint.Id, endpoint.SubscriberId, endpoint.DisabledReason);

        try
        {
            await _notifier.EndpointDisabledAsync(endpoint, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A notifier that fails does not stop the writer. Nor does one that cancels: nobody
            // cancelled it, so it gave up on a call of its own, as a client that times out does.
            DispatchLog.NotifierFailed(_logger, ex, endpoint.Id);
        }
    }
}