using System.Collections.Concurrent;
using System.Diagnostics;

using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Transport;
using Hookwright.Dispatch;
using Hookwright.Extensions.Hosting.Tests.Dispatch.Helpers;
using Hookwright.Hosting;
using Hookwright.Signing;

using Microsoft.Extensions.Logging.Abstractions;

namespace Hookwright.Extensions.Hosting.Tests.Dispatch;

[Collection("Dispatch")]
public sealed class DispatchRateLimitTests
{
    private const int Limit = 50;

    private const int Burst = 4 * Limit;

    private const string Worker = "web-01:4242:a1b2c3";

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ClockSlack = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan OnTheWay = TimeSpan.FromMilliseconds(250);

    private static readonly DateTimeOffset Seeded = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly HmacSha256Signer Signer = new();

    private static readonly PlaintextSecretProtector Protector = new();

    private static readonly DeliveryOptions Options = new()
    {
        BatchSize = 100,
        MaxConcurrency = 16,
        MaxConnectionsPerEndpoint = 8,
        PollInterval = TimeSpan.FromSeconds(5),
        LeaseDuration = TimeSpan.FromSeconds(60),
        RequestTimeout = TimeSpan.FromSeconds(5)
    };

    [Fact]
    public async Task RunAsync_GivenAnEndpointWithARateLimit_StartsNoMoreInAnyOneSecondThanItAllowsAndWastesLittleOfIt()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        ConcurrentQueue<long> arrivals = new();

        await using LoopbackEndpoint endpoint = await LoopbackEndpoint.StartAsync(_ =>
        {
            arrivals.Enqueue(Stopwatch.GetTimestamp());

            return Task.CompletedTask;
        });

        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        await database.SeedAsync(endpoint.Url, Burst, WebhookSecret.Generate(), Seeded, _ => "{}", token, rateLimitPerSecond: Limit);

        using MetricProbe deferred = new("hookwright.deliveries.deferred");
        SsrfGuard guard = Guards.Development();
        using SocketsHttpHandler handler = DeliveryHttpHandler.Create(Options, guard);
        using HttpDeliveryTransport transport = new(handler, Signer, Protector, Options, new RetentionOptions());
        DispatchPipeline pipeline = CreatePipeline(database, transport);
        using CancellationTokenSource stopping = new();
        Stopwatch waited = Stopwatch.StartNew();

        Task run = pipeline.RunAsync(stopping.Token);

        while (await database.CountAsync(DeliveryState.Succeeded, token) < Burst)
        {
            if (waited.Elapsed > Patience)
            {
                throw new TimeoutException($"Waited {Patience} for the burst to be delivered.");
            }

            await Task.Delay(50, token);
        }

        await stopping.CancelAsync();
        await run;

        IReadOnlyList<DateTimeOffset> started = await database.AttemptTimesAsync(token);
        long[] arrived = [.. arrivals.Order()];
        TimeSpan took = started[^1] - started[0];
        TimeSpan shortest = Enumerable.Range(0, started.Count - Limit).Min(i => started[i + Limit] - started[i]);
        int mostSeen = arrived.Max(first => arrived.Count(at => at >= first && Stopwatch.GetElapsedTime(first, at) < Second - OnTheWay));

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{Burst} deliveries to an endpoint limited to {Limit} a second started over {took.TotalSeconds:F2} s. The shortest stretch " +
            $"that {Limit + 1} of them started in was {shortest.TotalMilliseconds:F1} ms, and the endpoint saw at most {mostSeen} arrive in " +
            $"any {(Second - OnTheWay).TotalMilliseconds:F0} ms. {deferred.Total} deliveries were deferred.");

        started.Count.ShouldBe(Burst);
        arrived.Length.ShouldBe(Burst);
        shortest.ShouldBeGreaterThanOrEqualTo(Second - ClockSlack);
        mostSeen.ShouldBeLessThanOrEqualTo(Limit);
        took.ShouldBeLessThan(TimeSpan.FromSeconds(Burst / Limit - 1) + 2 * Second);
        deferred.Total.ShouldBe(0);
    }

    private static DispatchPipeline CreatePipeline(SqliteDispatchDatabase database, IDeliveryTransport transport)
    {
        SessionPerCallLeaseStore store = new(database.Store);
        EndpointCircuits circuits = new(Options, new CircuitOptions());
        DeliveryClaimer claimer = new(store, Options, circuits, Worker, TimeProvider.System, NullLogger<DeliveryClaimer>.Instance);
        DeliveryWorker worker = new(
            transport,
            new DefaultRetryPolicy(RetrySchedule.Default, Random.Shared),
            circuits,
            Options,
            new RetentionOptions(),
            Worker,
            TimeProvider.System,
            NullLogger<DeliveryWorker>.Instance);
        CompletionWriter writer = new(store, NullEndpointNotifier.Instance, Options, Worker, TimeProvider.System, NullLogger<CompletionWriter>.Instance);

        return new DispatchPipeline(claimer, worker, writer, Options);
    }
}