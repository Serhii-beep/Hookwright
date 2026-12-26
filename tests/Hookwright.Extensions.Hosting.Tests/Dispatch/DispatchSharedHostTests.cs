using System.Collections.Concurrent;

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
public sealed class DispatchSharedHostTests
{
    private const int Endpoints = 3;

    private const int Backlog = 12;

    private const string Worker = "web-01:4242:a1b2c3";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly DateTimeOffset Seeded = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly HmacSha256Signer Signer = new();

    private static readonly PlaintextSecretProtector Protector = new();

    private static readonly DeliveryOptions Options = new()
    {
        BatchSize = 50,
        MaxConcurrency = 16,
        MaxConnectionsPerEndpoint = 4,
        PollInterval = TimeSpan.FromMilliseconds(100),
        LeaseDuration = TimeSpan.FromSeconds(60),
        RequestTimeout = TimeSpan.FromSeconds(20)
    };

    [Fact]
    public async Task RunAsync_GivenEndpointsBehindOneHost_SendsToEachOnItsOwnConnections()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        int everyone = Endpoints * Options.MaxConnectionsPerEndpoint;
        TaskCompletionSource together = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentDictionary<string, int> inFlight = new();
        ConcurrentDictionary<string, int> peak = new();
        int atOnce = 0;

        await using LoopbackEndpoint host = await LoopbackEndpoint.StartAsync(async context =>
        {
            string path = context.Request.Path;
            int mine = inFlight.AddOrUpdate(path, 1, (_, now) => now + 1);
            peak.AddOrUpdate(path, mine, (_, seen) => Math.Max(seen, mine));

            if (Interlocked.Increment(ref atOnce) >= everyone)
            {
                together.TrySetResult();
            }

            await together.Task.WaitAsync(context.RequestAborted);
            Interlocked.Decrement(ref atOnce);
            inFlight.AddOrUpdate(path, 0, (_, now) => now - 1);
        });

        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);

        for (int i = 0; i < Endpoints; i++)
        {
            await database.SeedAsync(new Uri(host.Url, $"/hooks/{i}"), Backlog, WebhookSecret.Generate(), Seeded, _ => "{}", token);
        }

        using MetricProbe deferred = new("hookwright.deliveries.deferred");
        SsrfGuard guard = Guards.Development();
        using SocketsHttpHandler handler = DeliveryHttpHandler.Create(Options, guard);
        using HttpDeliveryTransport transport = new(handler, Signer, Protector, Options, new RetentionOptions());
        DispatchPipeline pipeline = CreatePipeline(database, transport);
        using CancellationTokenSource stopping = new();

        Task run = pipeline.RunAsync(stopping.Token);

        await together.Task.WaitAsync(Patience, token);

        while (await database.CountAsync(DeliveryState.Succeeded, token) < Endpoints * Backlog)
        {
            await Task.Delay(50, token);
        }

        await stopping.CancelAsync();
        await run;

        peak.Count.ShouldBe(Endpoints);
        peak.Values.ShouldAllBe(most => most == Options.MaxConnectionsPerEndpoint);
        deferred.Total.ShouldBe(0);
        (await database.CountAttemptsAsync(token)).ShouldBe((Endpoints * Backlog, Endpoints * Backlog));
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