using System.Threading.Channels;

using Hookwright.Core.Endpoints;
using Hookwright.Core.Storage;

namespace Hookwright.Extensions.Hosting.Tests.Dispatch.Helpers;

internal sealed class RecordingLeaseStore : IDeliveryLeaseStore
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly Queue<ClaimedDelivery> _due = new();
    private readonly Channel<ClaimCall> _claimed = Channel.CreateUnbounded<ClaimCall>();
    private readonly Channel<CompleteCall> _completed = Channel.CreateUnbounded<CompleteCall>();
    private readonly Channel<DateTimeOffset> _reaped = Channel.CreateUnbounded<DateTimeOffset>();
    private readonly Channel<bool> _unblocked = Channel.CreateUnbounded<bool>();

    public List<ClaimCall> Claims { get; } = [];

    public List<ClaimRound> Rounds { get; } = [];

    public List<CompleteCall> Completions { get; } = [];

    public List<DateTimeOffset> Reaps { get; } = [];

    public List<ReleaseCall> Releases { get; } = [];

    public List<string> Calls { get; } = [];

    public Queue<IReadOnlyList<ReclaimedLeases>> ReapAnswers { get; } = new();

    public Queue<IReadOnlyList<WebhookEndpoint>> RetiredAnswers { get; } = new();

    public Queue<int> BlockedAnswers { get; } = new();

    public Queue<int> UnblockedAnswers { get; } = new();

    public Queue<int> StrandedAnswers { get; } = new();

    public Exception? NextClaimFailure { get; set; }

    public Exception? NextCompleteFailure { get; set; }

    public Exception? NextReapFailure { get; set; }

    public Exception? NextUnblockFailure { get; set; }

    public Task ClaimGate { get; set; } = Task.CompletedTask;

    public Exception? ClaimCutShortAs { get; set; }

    public Task CompleteGate { get; set; } = Task.CompletedTask;

    public int CompleteShortfall { get; set; }

    public int ReleaseAnswer { get; set; }

    public int Due => _due.Count;

    public int Recorded
    {
        get
        {
            lock (_gate)
            {
                return Completions.Sum(call => call.Completions.Count);
            }
        }
    }

    public void MakeDue(int count, DateTimeOffset leaseExpiresAt)
    {
        for (int i = 0; i < count; i++)
        {
            _due.Enqueue(TestDeliveries.Claimed(leaseExpiresAt));
        }
    }

    public void MakeDue(ClaimedDelivery delivery)
    {
        _due.Enqueue(delivery);
    }

    public Task<ClaimCall> NextClaimAsync(CancellationToken cancellationToken)
    {
        return _claimed.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(Patience, cancellationToken);
    }

    public Task<CompleteCall> NextCompleteAsync(CancellationToken cancellationToken)
    {
        return _completed.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(Patience, cancellationToken);
    }

    public Task<DateTimeOffset> NextReapAsync(CancellationToken cancellationToken)
    {
        return _reaped.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(Patience, cancellationToken);
    }

    public Task NextUnblockAsync(CancellationToken cancellationToken)
    {
        return _unblocked.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(Patience, cancellationToken);
    }

    public async Task<IReadOnlyList<ClaimedDelivery>> ClaimAsync(
        string leaseOwner,
        int batchSize,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        return (await ClaimAsync(leaseOwner, batchSize, leaseDuration, now, ClaimRound.FromTheStart(batchSize), cancellationToken))
            .Deliveries;
    }

    public async Task<ClaimedBatch> ClaimAsync(
        string leaseOwner,
        int batchSize,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        ClaimRound round,
        CancellationToken cancellationToken)
    {
        ClaimCall call = new(leaseOwner, batchSize, leaseDuration, now);

        lock (_gate)
        {
            Claims.Add(call);
            Rounds.Add(round);
            Calls.Add("claim");
        }

        _claimed.Writer.TryWrite(call);

        try
        {
            await ClaimGate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (ClaimCutShortAs is { } providersOwn)
        {
            throw providersOwn;
        }

        if (NextClaimFailure is { } failure)
        {
            NextClaimFailure = null;

            throw failure;
        }

        List<ClaimedDelivery> taken = [];
        Dictionary<WebhookEndpointId, int> given = [];
        int waiting = _due.Count;

        for (int i = 0; i < waiting; i++)
        {
            ClaimedDelivery delivery = _due.Dequeue();
            int soFar = given.GetValueOrDefault(delivery.EndpointId);

            if (taken.Count < batchSize && soFar < round.Limits.GetValueOrDefault(delivery.EndpointId, round.PerEndpoint))
            {
                taken.Add(delivery);
                given[delivery.EndpointId] = soFar + 1;
            }
            else
            {
                _due.Enqueue(delivery);
            }
        }

        return new ClaimedBatch(taken, taken.Count < batchSize ? null : taken[^1].EndpointId)
        {
            Blocked = BlockedAnswers.TryDequeue(out int blocked) ? blocked : 0
        };
    }


    public async Task<CompletionReport> CompleteAsync(
        string leaseOwner,
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        CompleteCall call = new(leaseOwner, [.. completions]);

        lock (_gate)
        {
            Completions.Add(call);
            Calls.Add("complete");
        }

        _completed.Writer.TryWrite(call);
        await CompleteGate.WaitAsync(cancellationToken);

        if (NextCompleteFailure is { } failure)
        {
            NextCompleteFailure = null;

            throw failure;
        }

        return new CompletionReport(
              Math.Max(0, completions.Count - CompleteShortfall),
              RetiredAnswers.TryDequeue(out IReadOnlyList<WebhookEndpoint>? retired) ? retired : [])
        {
            Unblocked = UnblockedAnswers.TryDequeue(out int unblocked) ? unblocked : 0
        };
    }

    public Task<IReadOnlyList<ReclaimedLeases>> ReclaimExpiredLeasesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        Reaps.Add(now);
        _reaped.Writer.TryWrite(now);

        if (NextReapFailure is { } failure)
        {
            NextReapFailure = null;

            return Task.FromException<IReadOnlyList<ReclaimedLeases>>(failure);
        }

        return Task.FromResult(ReapAnswers.TryDequeue(out IReadOnlyList<ReclaimedLeases>? answer) ? answer : []);
    }

    public Task<int> ReleaseAsync(string leaseOwner, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Releases.Add(new ReleaseCall(leaseOwner, now));
            Calls.Add("release");
        }

        return Task.FromResult(ReleaseAnswer);
    }

    public Task<int> UnblockAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Calls.Add("unblock");
        }

        _unblocked.Writer.TryWrite(true);

        if (NextUnblockFailure is { } failure)
        {
            NextUnblockFailure = null;

            return Task.FromException<int>(failure);
        }

        return Task.FromResult(StrandedAnswers.TryDequeue(out int stranded) ? stranded : 0);
    }

    internal sealed record ClaimCall(string LeaseOwner, int BatchSize, TimeSpan LeaseDuration, DateTimeOffset Now);

    internal sealed record CompleteCall(string LeaseOwner, IReadOnlyList<DeliveryCompletion> Completions);

    internal sealed record ReleaseCall(string LeaseOwner, DateTimeOffset Now);
}