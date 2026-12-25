using System.Diagnostics;

using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Dispatch;
using Hookwright.Extensions.Hosting.Tests.Dispatch.Helpers;

using Microsoft.Extensions.Logging.Testing;

namespace Hookwright.Extensions.Hosting.Tests.Dispatch;

[Collection("Dispatch")]
public sealed class DispatchPipelineTests
{
    private const string Worker = "web-01:4242:a1b2c3";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task RunAsync_GivenABacklog_AttemptsAllOfItAndRecordsEveryResultBeforeReleasing()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        ScriptedTransport transport = new();
        store.MakeDue(25, TimeProvider.System.GetUtcNow() + Lease);
        DispatchPipeline pipeline = CreatePipeline(store, transport, Options(batchSize: 10, concurrency: 3));
        using CancellationTokenSource stopping = new();

        Task run = pipeline.RunAsync(stopping.Token);

        await UntilAsync(() => store.Recorded == 25, "every result to be recorded", token);
        await stopping.CancelAsync();
        await run;

        transport.SentCount.ShouldBe(25);
        store.Completions.SelectMany(call => call.Completions).ShouldAllBe(completion => completion.State == DeliveryState.Succeeded);
        store.Completions.ShouldAllBe(call => call.LeaseOwner == Worker);
        store.Releases.ShouldHaveSingleItem().LeaseOwner.ShouldBe(Worker);
        store.Calls.Last().ShouldBe("release");
    }

    [Fact]
    public async Task RunAsync_Always_RunsNoMoreAttemptsAtOnceThanTheConcurrency()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedTransport transport = new() { Gate = gate.Task };
        store.MakeDue(20, TimeProvider.System.GetUtcNow() + Lease);
        DispatchPipeline pipeline = CreatePipeline(store, transport, Options(batchSize: 10, concurrency: 4));
        using CancellationTokenSource stopping = new();

        Task run = pipeline.RunAsync(stopping.Token);

        for (int i = 0; i < 4; i++)
        {
            await transport.NextSendAsync(token);
        }

        await Task.Delay(100, token);
        transport.MaxInFlight.ShouldBe(4);

        gate.SetResult();
        await UntilAsync(() => store.Recorded == 20, "every result to be recorded", token);
        await stopping.CancelAsync();
        await run;

        transport.MaxInFlight.ShouldBe(4);
    }

    [Theory]
    [InlineData(6, 2)]
    [InlineData(1, 3)]
    public async Task RunAsync_GivenOneEndpointWithABacklog_ClaimsNoMoreThanItHasRoomForAndHandsNothingBack(int concurrency, int connections)
    {
        const int backlog = 12;
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedTransport transport = new() { Gate = gate.Task };
        WebhookEndpointId endpoint = WebhookEndpointId.New();

        for (int i = 0; i < backlog; i++)
        {
            store.MakeDue(TestDeliveries.Claimed(TimeProvider.System.GetUtcNow() + Lease, endpoint));
        }

        DeliveryOptions options = Options(batchSize: 10, concurrency);
        options.MaxConnectionsPerEndpoint = connections;
        DispatchPipeline pipeline = CreatePipeline(store, transport, options);
        using CancellationTokenSource stopping = new();
        int atOnce = Math.Min(concurrency, connections);

        Task run = pipeline.RunAsync(stopping.Token);

        for (int i = 0; i < atOnce; i++)
        {
            await transport.NextSendAsync(token);
        }

        await Task.Delay(300, token);
        store.Due.ShouldBe(backlog - connections);

        gate.SetResult();
        await UntilAsync(() => store.Recorded == backlog, "every result to be recorded", token);
        await stopping.CancelAsync();
        await run;

        transport.MaxInFlight.ShouldBe(atOnce);
        transport.SentCount.ShouldBe(backlog);
        store.Completions.SelectMany(call => call.Completions).ShouldAllBe(completion => completion.State == DeliveryState.Succeeded);
    }


    [Fact]
    public async Task RunAsync_GivenAStoreThatStopsAnswering_StopsClaimingInsteadOfBuffering()
    {
        const int buffered = 20 + 20 + 2 + 10;
        CancellationToken token = TestContext.Current.CancellationToken;
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingLeaseStore store = new() { CompleteGate = gate.Task };
        ScriptedTransport transport = new();
        store.MakeDue(1000, TimeProvider.System.GetUtcNow() + Lease);
        DispatchPipeline pipeline = CreatePipeline(store, transport, Options(batchSize: 10, concurrency: 2));
        using CancellationTokenSource stopping = new();

        Task run = pipeline.RunAsync(stopping.Token);

        await UntilAsync(() => 1000 - store.Due >= buffered - 9, "the pipeline to fill up", token);
        await Task.Delay(300, token);
        int claimed = 1000 - store.Due;
        claimed.ShouldBeInRange(buffered - 9, buffered);

        gate.SetResult();
        await UntilAsync(() => store.Recorded == 1000, "the backlog to drain", token);
        await stopping.CancelAsync();
        await run;

        store.Due.ShouldBe(0);
        transport.SentCount.ShouldBe(1000);
    }

    [Fact]
    public async Task RunAsync_WhenStopped_RecordsTheAttemptInFlightBeforeReleasingTheRest()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedTransport transport = new() { Gate = gate.Task };
        store.MakeDue(5, TimeProvider.System.GetUtcNow() + Lease);
        DispatchPipeline pipeline = CreatePipeline(store, transport, Options(batchSize: 10, concurrency: 1));
        using CancellationTokenSource stopping = new();

        Task run = pipeline.RunAsync(stopping.Token);

        await transport.NextSendAsync(token);
        await stopping.CancelAsync();
        gate.SetResult();
        await run;

        transport.SentCount.ShouldBe(1);
        store.Recorded.ShouldBe(1);
        store.Releases.ShouldHaveSingleItem();
        store.Calls.Count(call => call == "complete").ShouldBe(1);
        store.Calls.IndexOf("complete").ShouldBeLessThan(store.Calls.IndexOf("release"));
        store.Calls.Last().ShouldBe("release");
    }

    [Fact]
    public async Task RunAsync_GivenAStopThatCutsAClaimShortWithAnErrorOfTheProvidersOwn_StillStopsInOrderAndReleases()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingLeaseStore store = new()
        {
            ClaimGate = gate.Task,
            ClaimCutShortAs = new InvalidOperationException("Operation cancelled by user.")
        };
        DispatchPipeline pipeline = CreatePipeline(store, new ScriptedTransport(), Options(batchSize: 10, concurrency: 1));
        using CancellationTokenSource stopping = new();

        Task run = pipeline.RunAsync(stopping.Token);

        await store.NextClaimAsync(token);
        await stopping.CancelAsync();
        await run;

        store.Releases.ShouldHaveSingleItem().LeaseOwner.ShouldBe(Worker);
    }

    [Fact]
    public async Task RunAsync_GivenAWorkerThatFails_StopsTheRestSaysWhyAndHandsNothingBack()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        InvalidOperationException failure = new("A policy of the host's own threw.");
        ScriptedTransport transport = new();
        store.MakeDue(5, TimeProvider.System.GetUtcNow() + Lease);
        DispatchPipeline pipeline = CreatePipeline(
            store, transport, Options(batchSize: 10, concurrency: 2), new ThrowingPolicy(failure));
        using CancellationTokenSource never = new();

        Task run = pipeline.RunAsync(never.Token);

        InvalidOperationException thrown = await Should.ThrowAsync<InvalidOperationException>(
            () => run.WaitAsync(Patience, token));

        thrown.ShouldBeSameAs(failure);
        never.IsCancellationRequested.ShouldBeFalse();
        store.Releases.ShouldBeEmpty();
    }

    [Fact]
    public async Task RunAsync_GivenAWriterThatFails_StopsTheRestSaysWhyAndHandsNothingBack()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        InvalidOperationException failure = new("Something that listens to the writer threw.");
        store.UnblockedAnswers.Enqueue(1);
        store.MakeDue(5, TimeProvider.System.GetUtcNow() + Lease);
        DispatchPipeline pipeline = CreatePipeline(
            store,
            new ScriptedTransport(),
            Options(batchSize: 10, concurrency: 2),
            listen: writer => writer.Unblocked += (_, _) => throw failure);
        using CancellationTokenSource never = new();

        Task run = pipeline.RunAsync(never.Token);

        InvalidOperationException thrown = await Should.ThrowAsync<InvalidOperationException>(
            () => run.WaitAsync(Patience, token));

        thrown.ShouldBeSameAs(failure);
        store.Releases.ShouldBeEmpty();
    }

    private static DeliveryOptions Options(int batchSize, int concurrency)
    {
        return new DeliveryOptions
        {
            BatchSize = batchSize,
            MaxConcurrency = concurrency,
            PollInterval = TimeSpan.FromSeconds(1),
            LeaseDuration = Lease,
            RequestTimeout = TimeSpan.FromSeconds(1)
        };
    }

    private static DispatchPipeline CreatePipeline(
        RecordingLeaseStore store,
        ScriptedTransport transport,
        DeliveryOptions options,
        IRetryPolicy? policy = null,
        Action<CompletionWriter>? listen = null)
    {
        EndpointCircuits circuits = new(options, new CircuitOptions());
        DeliveryClaimer claimer = new(store, options, circuits, Worker, TimeProvider.System, new FakeLogger<DeliveryClaimer>());
        DeliveryWorker worker = new(
            transport,
            policy ?? new DefaultRetryPolicy(RetrySchedule.Default, Random.Shared),
            circuits,
            options,
            new RetentionOptions(),
            Worker,
            TimeProvider.System,
            new FakeLogger<DeliveryWorker>());
        CompletionWriter writer = new(store, NullEndpointNotifier.Instance, options, Worker, TimeProvider.System, new FakeLogger<CompletionWriter>());
        listen?.Invoke(writer);

        return new DispatchPipeline(claimer, worker, writer, options);
    }

    private static async Task UntilAsync(Func<bool> condition, string what, CancellationToken token)
    {
        Stopwatch waited = Stopwatch.StartNew();

        while (!condition())
        {
            if (waited.Elapsed > Patience)
            {
                throw new TimeoutException($"Waited {Patience} for {what}.");
            }

            await Task.Delay(25, token);
        }
    }
}