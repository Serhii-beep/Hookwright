using System.Diagnostics;

using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class ChaosRun : IAsyncDisposable
{
    private const long HeapHeadroom = 32L * 1024 * 1024;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    private static readonly TimeSpan Glance = TimeSpan.FromMilliseconds(20);

    private static readonly TimeSpan HeapSample = TimeSpan.FromMilliseconds(250);

    private readonly ChaosDatabase _database;
    private readonly DeliveryOptions _delivery;
    private readonly CircuitOptions _circuit;
    private readonly RetrySchedule _schedule;
    private readonly List<ChaosInstance> _instances = [];
    private readonly List<(HostileEndpointServer Server, WebhookEndpoint Endpoint)> _endpoints = [];
    private readonly FakeLogCollector _log = new();
    private readonly long _heapBefore = GC.GetTotalMemory(forceFullCollection: true);
    private long _heapPeak;
    private long _heapSampledAt;
    private int _retries;

    public ChaosRun(ChaosDatabase database, DeliveryOptions delivery, CircuitOptions circuit, RetrySchedule schedule)
    {
        _database = database;
        _delivery = delivery;
        _circuit = circuit;
        _schedule = schedule;
        _heapPeak = _heapBefore;
    }

    public ChaosMetrics Metrics { get; } = new();

    public TimeSpan Took { get; private set; }

    public long HeapGrowth => _heapPeak - _heapBefore;

    public IReadOnlyList<Exception> StoreFailures => [.. _instances.SelectMany(instance => instance.StoreFailures)];

    public int Killed => _instances.Count(instance => instance.Killed);

    public int Retries => Volatile.Read(ref _retries);

    public async Task<HostileEndpointServer> ListenAsync(
        PartitionMode partitions,
        TimeSpan takes,
        Func<Arrival, Reply> script,
        CancellationToken token)
    {
        HostileEndpointServer server = await HostileEndpointServer.StartAsync(takes, script);

        _endpoints.Add((server, await _database.RegisterAsync(server.Url, server.Secret, partitions, token)));

        return server;
    }

    public WebhookEndpoint EndpointOf(HostileEndpointServer server)
    {
        return _endpoints.Single(endpoint => endpoint.Server == server).Endpoint;
    }

    public Task PublishAsync(HostileEndpointServer server, IEnumerable<Sent> events, CancellationToken token)
    {
        return _database.PublishAsync(EndpointOf(server), events, token);
    }

    public ChaosInstance Start(string machine, TimeSpan ahead = default)
    {
        ChaosInstance instance = ChaosInstance.Start(
            machine, _database, _delivery, _circuit, _schedule, _log, () => Interlocked.Increment(ref _retries), ahead);

        _instances.Add(instance);

        return instance;
    }

    public void KillWhoeverCommitsNext()
    {
        int toDie = 1;

        foreach (ChaosInstance instance in _instances)
        {
            instance.Commits.AfterNext(() =>
            {
                if (Interlocked.Exchange(ref toDie, 0) == 1)
                {
                    instance.Kill();

                    throw new IOException("The instance died as its commit landed.");
                }
            });
        }
    }

    public async Task UntilAsync(Func<Task<bool>> condition, string what, CancellationToken token)
    {
        Stopwatch waited = Stopwatch.StartNew();

        while (!await condition())
        {
            if (waited.Elapsed > Patience)
            {
                throw new TimeoutException($"Waited {Patience} for {what}. {await DescribeAsync(token)}");
            }

            if (Stopwatch.GetElapsedTime(_heapSampledAt) >= HeapSample)
            {
                _heapPeak = Math.Max(_heapPeak, GC.GetTotalMemory(forceFullCollection: true));
                _heapSampledAt = Stopwatch.GetTimestamp();
            }

            await Task.Delay(Glance, token);
        }
    }

    public async Task<IReadOnlyList<string>> FinishAsync(CancellationToken token)
    {
        Stopwatch waited = Stopwatch.StartNew();

        await UntilAsync(async () => await UnfinishedAsync(token) == 0, "every delivery to finish", token);
        Took = waited.Elapsed;

        foreach (ChaosInstance instance in _instances)
        {
            await instance.DisposeAsync();
        }

        IReadOnlyList<Delivery> deliveries = await _database.DeliveriesAsync(token);
        List<string> violations = [];

        foreach ((HostileEndpointServer server, WebhookEndpoint endpoint) in _endpoints)
        {
            violations.AddRange(Invariants.Violations(
                [.. deliveries.Where(delivery => delivery.EndpointId == endpoint.Id)],
                server.Arrivals,
                _schedule.Steps[0],
                Metrics["hookwright.leases.reclaimed"]));
        }

        if (HeapGrowth > HeapHeadroom)
        {
            violations.Add($"The heap grew by {HeapGrowth >> 20} MB while the engine ran.");
        }

        return violations;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (ChaosInstance instance in _instances)
        {
            await instance.DisposeAsync();
        }

        foreach ((HostileEndpointServer server, WebhookEndpoint _) in _endpoints)
        {
            await server.DisposeAsync();
        }

        Metrics.Dispose();
    }

    private async Task<int> UnfinishedAsync(CancellationToken token)
    {
        try
        {
            return await _database.CountUnfinishedAsync(token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The connection this look went out on was cut with the rest. The next look has another.
            return int.MaxValue;
        }
    }

    private async Task<string> DescribeAsync(CancellationToken token)
    {
        IEnumerable<string> states = (await _database.DeliveriesAsync(token))
            .GroupBy(delivery => (delivery.State, delivery.LeaseOwner))
            .Select(group => $"{group.Count()} {group.Key.State} with {group.Key.LeaseOwner ?? "nobody"}");
        IEnumerable<string> said = _log.GetSnapshot()
            .Where(record => record.Level >= LogLevel.Warning)
            .TakeLast(12)
            .Select(record => $"{record.Level}: {record.Message} {record.Exception?.Message}");

        return $"The deliveries: {string.Join(", ", states)}. The engine last said:{Environment.NewLine}{string.Join(Environment.NewLine, said)}";
    }
}