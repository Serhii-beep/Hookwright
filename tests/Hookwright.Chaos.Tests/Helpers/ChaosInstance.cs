using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Transport;
using Hookwright.Dispatch;
using Hookwright.Signing;

using Microsoft.Extensions.Logging.Testing;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class ChaosInstance : IAsyncDisposable
{
    private static readonly HmacSha256Signer Signer = new();

    private static readonly PlaintextSecretProtector Protector = new();

    private readonly CancellationTokenSource _stopping = new();
    private readonly ChaosLeaseStore _store;
    private readonly SocketsHttpHandler _handler;
    private readonly HttpDeliveryTransport _transport;
    private Task _running = Task.CompletedTask;
    private volatile bool _killed;
    private bool _stopped;

    private ChaosInstance(
        string workerId,
        ChaosLeaseStore store,
        CommitFaults commits,
        SocketsHttpHandler handler,
        HttpDeliveryTransport transport)
    {
        WorkerId = workerId;
        _store = store;
        Commits = commits;
        _handler = handler;
        _transport = transport;
    }

    public string WorkerId { get; }

    public CommitFaults Commits { get; }

    public IReadOnlyCollection<Exception> StoreFailures => _store.Failures;

    public int AcceptedThenLost => _store.AcceptedThenLost;

    public bool Killed => _killed;

    public static ChaosInstance Start(
        string machine,
        ChaosDatabase database,
        DeliveryOptions delivery,
        CircuitOptions circuit,
        RetrySchedule schedule,
        FakeLogCollector log,
        Action retried,
        TimeSpan ahead)
    {
        CommitFaults commits = new();
        ChaosLeaseStore store = new(database, database.Options(retried, commits));
        TimeProvider clock = ahead == TimeSpan.Zero ? TimeProvider.System : new SkewedClock(ahead);
        string workerId = WorkerIdentity.Create(machine, Environment.ProcessId);
        SsrfGuard guard = new(
            new DefaultDestinationPolicy(new SecurityOptions { RequireHttps = false, AllowPrivateNetwork = true }),
            new DnsHostResolver());
        SocketsHttpHandler handler = DeliveryHttpHandler.Create(delivery, guard);
        HttpDeliveryTransport transport = new(handler, Signer, Protector, delivery, new RetentionOptions());
        EndpointCircuits circuits = new(delivery, circuit);
        DeliveryClaimer claimer = new(store, delivery, circuits, workerId, clock, new FakeLogger<DeliveryClaimer>(log));
        DeliveryWorker worker = new(
            transport,
            new DefaultRetryPolicy(schedule, Random.Shared),
            circuits,
            delivery,
            new RetentionOptions(),
            workerId,
            clock,
            new FakeLogger<DeliveryWorker>(log));
        CompletionWriter writer = new(
            store, NullEndpointNotifier.Instance, delivery, workerId, clock, new FakeLogger<CompletionWriter>(log));
        DispatchPipeline pipeline = new(claimer, worker, writer, delivery);
        LeaseReaper reaper = new(store, delivery, clock, new FakeLogger<LeaseReaper>(log));
        ChaosInstance instance = new(workerId, store, commits, handler, transport);

        instance._running = Task.WhenAll(
            pipeline.RunAsync(instance._stopping.Token), reaper.RunAsync(instance._stopping.Token));

        return instance;
    }

    public void Kill()
    {
        _killed = true;
        _store.Kill();
        _stopping.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        await _stopping.CancelAsync();

        try
        {
            await _running;
        }
        catch (ObjectDisposedException) when (_killed)
        {
            // A dead instance hands nothing back.
        }
        finally
        {
            _transport.Dispose();
            _handler.Dispose();
            _stopping.Dispose();
        }
    }
}