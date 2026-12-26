using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Transport;
using Hookwright.Dispatch;
using Hookwright.Extensions.Hosting.Tests.Dispatch.Helpers;
using Hookwright.Hosting;
using Hookwright.Signing;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Hookwright.Extensions.Hosting.Tests.Dispatch;

[Collection("Dispatch")]
public sealed class DispatchOrderTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(3);

    private static readonly DateTimeOffset Seeded = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly HmacSha256Signer Signer = new();

    private static readonly PlaintextSecretProtector Protector = new();

    private static readonly DeliveryOptions Options = new()
    {
        BatchSize = 100,
        MaxConcurrency = 16,
        MaxConnectionsPerEndpoint = 8,
        PollInterval = TimeSpan.FromSeconds(1),
        LeaseDuration = TimeSpan.FromSeconds(60),
        RequestTimeout = TimeSpan.FromSeconds(5)
    };

    [Fact]
    public async Task RunAsync_GivenAPartitionWhoseFirstDeliveryFailsAndIsRetried_HoldsItsLaterOnesBackWhileAnotherPartitionFlows()
    {
        const int Each = 5;

        CancellationToken token = TestContext.Current.CancellationToken;
        Receiver receiver = new(TimeSpan.FromMilliseconds(20), failsOnce: ("failing", 0));

        await using LoopbackEndpoint endpoint = await LoopbackEndpoint.StartAsync(receiver.RespondAsync);
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        WebhookEndpoint registered = await database.SeedAsync(endpoint.Url, 0, WebhookSecret.Generate(), Seeded, _ => "{}", token);
        await database.PublishAsync(
            registered,
            Enumerable.Range(0, 2 * Each).Select(i => Event(i % 2 == 0 ? "failing" : "flowing", i / 2, Seeded.AddMilliseconds(i))),
            token);

        await RunUntilAllSucceededAsync(database, 2 * Each, token);

        Arrival[] failing = receiver.Arrivals("failing");
        Arrival[] flowing = receiver.Arrivals("flowing");
        TimeSpan held = Stopwatch.GetElapsedTime(failing[0].At, failing[1].At);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"The partition that failed was sent {string.Join(", ", failing.Select(arrival => arrival.Index))}, and waited " +
            $"{held.TotalSeconds:F2} s for its retry. The other was sent {string.Join(", ", flowing.Select(arrival => arrival.Index))}, " +
            $"all of it {Stopwatch.GetElapsedTime(flowing[^1].At, failing[1].At).TotalSeconds:F2} s before that retry.");

        failing.Select(arrival => arrival.Index).ShouldBe([0, .. Enumerable.Range(0, Each)]);
        flowing.Select(arrival => arrival.Index).ShouldBe(Enumerable.Range(0, Each));
        flowing[^1].At.ShouldBeLessThan(failing[1].At);
        held.ShouldBeGreaterThanOrEqualTo(RetryAfter - TimeSpan.FromMilliseconds(100));
        receiver.MostAtOnce.ShouldBe(1);
    }

    [Fact]
    public async Task RunAsync_GivenAnEndpointThatIsOnePartition_SendsItsBacklogInOrderOneAtATimeAndWaitsForNoPoll()
    {
        const int Backlog = 150;

        CancellationToken token = TestContext.Current.CancellationToken;
        Receiver receiver = new(TimeSpan.FromMilliseconds(5), failsOnce: null);

        await using LoopbackEndpoint endpoint = await LoopbackEndpoint.StartAsync(receiver.RespondAsync);
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        WebhookEndpoint registered = await database.SeedAsync(endpoint.Url, 0, WebhookSecret.Generate(), Seeded, _ => "{}", token);
        await database.PublishAsync(
            registered,
            Enumerable.Range(0, Backlog).Select(i => Event(WebhookEndpoint.SinglePartition, i, Seeded.AddMilliseconds(i))),
            token);

        TimeSpan took = await RunUntilAllSucceededAsync(database, Backlog, token);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{Backlog} deliveries to an endpoint that takes one at a time went in order in {took.TotalSeconds:F2} s, " +
            $"{took.TotalMilliseconds / Backlog:F1} ms each, to an endpoint that answers in 5 ms.");

        receiver.Arrivals(WebhookEndpoint.SinglePartition).Select(arrival => arrival.Index).ShouldBe(Enumerable.Range(0, Backlog));
        receiver.MostAtOnce.ShouldBe(1);
        took.ShouldBeLessThan(Backlog * CompletionWriter.Linger);
    }

    [Fact]
    public async Task RunAsync_GivenTwoInstancesAndSeveralPartitions_SendsEachPartitionInOrderAndNeverTwoOfItAtOnce()
    {
        const int Partitions = 6;
        const int Each = 20;

        CancellationToken token = TestContext.Current.CancellationToken;
        Receiver receiver = new(TimeSpan.FromMilliseconds(5), failsOnce: null);

        await using LoopbackEndpoint endpoint = await LoopbackEndpoint.StartAsync(receiver.RespondAsync);
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        WebhookEndpoint registered = await database.SeedAsync(endpoint.Url, 0, WebhookSecret.Generate(), Seeded, _ => "{}", token);
        await database.PublishAsync(
            registered,
            Enumerable.Range(0, Partitions * Each).Select(i => Event($"order-{i % Partitions}", i / Partitions, Seeded.AddMilliseconds(i))),
            token);

        TimeSpan took = await RunUntilAllSucceededAsync(database, Partitions * Each, token, instances: 2);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Two instances sent {Partitions} partitions of {Each} deliveries in {took.TotalSeconds:F2} s, each partition in order.");

        for (int partition = 0; partition < Partitions; partition++)
        {
            receiver.Arrivals($"order-{partition}").Select(arrival => arrival.Index).ShouldBe(Enumerable.Range(0, Each));
        }

        receiver.MostAtOnce.ShouldBe(1);
    }

    private static (string? Partition, string Payload, DateTimeOffset At) Event(string partition, int index, DateTimeOffset at)
    {
        return (partition, JsonSerializer.Serialize(new Sent(partition, index)), at);
    }

    private static async Task<TimeSpan> RunUntilAllSucceededAsync(
        SqliteDispatchDatabase database,
        int count,
        CancellationToken token,
        int instances = 1)
    {
        SsrfGuard guard = Guards.Development();
        using SocketsHttpHandler handler = DeliveryHttpHandler.Create(Options, guard);
        using HttpDeliveryTransport transport = new(handler, Signer, Protector, Options, new RetentionOptions());
        using CancellationTokenSource stopping = new();
        Stopwatch waited = Stopwatch.StartNew();

        Task run = Task.WhenAll(Enumerable.Range(1, instances).Select(
            number => CreatePipeline(database, transport, $"web-0{number}:4242:a1b2c3").RunAsync(stopping.Token)));

        while (await database.CountAsync(DeliveryState.Succeeded, token) < count)
        {
            if (waited.Elapsed > Patience)
            {
                throw new TimeoutException($"Waited {Patience} for {count} deliveries to succeed.");
            }

            await Task.Delay(20, token);
        }

        TimeSpan took = waited.Elapsed;

        await stopping.CancelAsync();
        await run;

        return took;
    }

    private static DispatchPipeline CreatePipeline(SqliteDispatchDatabase database, IDeliveryTransport transport, string workerId)
    {
        SessionPerCallLeaseStore store = new(database.Store);
        EndpointCircuits circuits = new(Options, new CircuitOptions());
        DeliveryClaimer claimer = new(store, Options, circuits, workerId, TimeProvider.System, NullLogger<DeliveryClaimer>.Instance);
        DeliveryWorker worker = new(
            transport,
            new DefaultRetryPolicy(new RetrySchedule([RetryAfter], jitterFactor: 0), Random.Shared),
            circuits,
            Options,
            new RetentionOptions(),
            workerId,
            TimeProvider.System,
            NullLogger<DeliveryWorker>.Instance);
        CompletionWriter writer = new(store, NullEndpointNotifier.Instance, Options, workerId, TimeProvider.System, NullLogger<CompletionWriter>.Instance);

        return new DispatchPipeline(claimer, worker, writer, Options);
    }

    private sealed record Sent(string Partition, int Index);

    private sealed record Arrival(string Partition, int Index, long At);

    private sealed class Receiver
    {
        private readonly ConcurrentQueue<Arrival> _arrivals = new();
        private readonly ConcurrentDictionary<string, int> _inFlight = new();
        private readonly TimeSpan _takes;
        private readonly (string Partition, int Index)? _failsOnce;
        private int _failed;
        private int _mostAtOnce;

        public Receiver(TimeSpan takes, (string Partition, int Index)? failsOnce)
        {
            _takes = takes;
            _failsOnce = failsOnce;
        }

        public int MostAtOnce => Volatile.Read(ref _mostAtOnce);

        public Arrival[] Arrivals(string partition)
        {
            return [.. _arrivals.Where(arrival => arrival.Partition == partition).OrderBy(arrival => arrival.At)];
        }

        public async Task RespondAsync(HttpContext context)
        {
            ReceivedRequest request = await ReceivedRequest.ReadAsync(context.Request);
            Sent sent = JsonSerializer.Deserialize<Sent>(request.Body.Span).ShouldNotBeNull();
            int atOnce = _inFlight.AddOrUpdate(sent.Partition, 1, (_, soFar) => soFar + 1);

            InterlockedExtensions.Max(ref _mostAtOnce, atOnce);
            _arrivals.Enqueue(new Arrival(sent.Partition, sent.Index, Stopwatch.GetTimestamp()));

            await Task.Delay(_takes, context.RequestAborted);

            _inFlight.AddOrUpdate(sent.Partition, 0, (_, soFar) => soFar - 1);
            context.Response.StatusCode = (sent.Partition, sent.Index) == _failsOnce && Interlocked.Exchange(ref _failed, 1) == 0
                ? StatusCodes.Status500InternalServerError
                : StatusCodes.Status200OK;
        }
    }

    private static class InterlockedExtensions
    {
        public static void Max(ref int target, int value)
        {
            int seen = Volatile.Read(ref target);

            while (value > seen)
            {
                int was = Interlocked.CompareExchange(ref target, value, seen);

                if (was == seen)
                {
                    return;
                }

                seen = was;
            }
        }
    }
}