using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Storage;
using Hookwright.Dispatch;
using Hookwright.Extensions.Hosting.Tests.Dispatch.Helpers;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace Hookwright.Extensions.Hosting.Tests.Dispatch;

[Collection("Dispatch")]
public sealed class DeliveryClaimerTests
{
    private const string Worker = "web-01:4242:a1b2c3";

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    private static DeliveryOptions Options(int batchSize)
    {
        return new DeliveryOptions
        {
            BatchSize = batchSize,
            PollInterval = TimeSpan.FromSeconds(1),
            LeaseDuration = Lease,
            RequestTimeout = TimeSpan.FromSeconds(1)
        };
    }

    [Fact]
    public async Task RunAsync_GivenDueDeliveries_ClaimsThemUnderThisWorkersLeaseAndHandsThemOn()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        FakeLogger<DeliveryClaimer> logger = new();
        store.MakeDue(3, time.GetUtcNow() + Lease);
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 10), time, logger);
        using MetricProbe claimed = new("hookwright.deliveries.claimed");
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        (await store.NextClaimAsync(token)).ShouldBe(new RecordingLeaseStore.ClaimCall(Worker, 10, Lease, time.GetUtcNow()));

        for (int i = 0; i < 3; i++)
        {
            (await claimer.Deliveries.ReadAsync(token)).AttemptCount.ShouldBe(1);
        }

        await stopping.CancelAsync();
        await run;

        claimed.Total.ShouldBe(3);
        store.Rounds.ShouldAllBe(round => round.After == null && round.Limits.Count == 0);
        FakeLogRecord record = logger.Collector.GetSnapshot().ShouldHaveSingleItem();
        record.Level.ShouldBe(LogLevel.Debug);
        record.Message.ShouldBe("web-01:4242:a1b2c3 claimed 3 deliveries");
    }

    [Fact]
    public async Task RunAsync_Always_ClaimsNoMoreForAnEndpointThanItHasRoomForAndTellsItsCircuitWhatIsComing()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        DateTimeOffset now = time.GetUtcNow();
        DeliveryOptions options = Options(batchSize: 10);
        options.MaxConnectionsPerEndpoint = 2;
        EndpointCircuits circuits = new(options, new CircuitOptions());
        ClaimedDelivery full = TestDeliveries.Claimed(now + Lease);
        ClaimedDelivery half = TestDeliveries.Claimed(now + Lease);
        ClaimedDelivery idle = TestDeliveries.Claimed(now + Lease);
        circuits.For(full).TryAdmit(now).ShouldBeOfType<Admission.Granted>();
        circuits.For(full).TryAdmit(now).ShouldBeOfType<Admission.Granted>();
        circuits.For(half).TryAdmit(now).ShouldBeOfType<Admission.Granted>();

        foreach (ClaimedDelivery seen in new[] { full, half, idle })
        {
            for (int i = 0; i < 3; i++)
            {
                store.MakeDue(TestDeliveries.Claimed(now + Lease, seen.EndpointId));
            }
        }

        DeliveryClaimer claimer = new(store, options, circuits, Worker, time, new FakeLogger<DeliveryClaimer>());
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);
        await stopping.CancelAsync();
        await run;

        ClaimRound round = store.Rounds.ShouldHaveSingleItem();
        round.PerEndpoint.ShouldBe(2);
        round.Limits.ShouldBe(
            new Dictionary<WebhookEndpointId, int> { [full.EndpointId] = 0, [half.EndpointId] = 1 }, ignoreOrder: true);
        store.Due.ShouldBe(6);
        circuits.Find(full.EndpointId).ShouldNotBeNull().Expected.ShouldBe(0);
        circuits.Find(half.EndpointId).ShouldNotBeNull().Expected.ShouldBe(1);
        circuits.Find(idle.EndpointId).ShouldNotBeNull().Expected.ShouldBe(2);
    }

    [Fact]
    public async Task RunAsync_GivenASlotGivenBack_ClaimsAtOnceWhatThereIsNowRoomFor()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        DateTimeOffset start = time.GetUtcNow();
        DeliveryOptions options = Options(batchSize: 10);
        options.MaxConnectionsPerEndpoint = 1;
        EndpointCircuits circuits = new(options, new CircuitOptions());
        WebhookEndpointId endpoint = WebhookEndpointId.New();
        store.MakeDue(TestDeliveries.Claimed(start + Lease, endpoint));
        store.MakeDue(TestDeliveries.Claimed(start + Lease, endpoint));
        DeliveryClaimer claimer = new(store, options, circuits, Worker, time, new FakeLogger<DeliveryClaimer>());
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);
        ClaimedDelivery first = await claimer.Deliveries.ReadAsync(token);
        store.Due.ShouldBe(1);

        EndpointCircuit circuit = circuits.For(first);
        circuit.Record(circuit.TryAdmit(start).ShouldBeOfType<Admission.Granted>(), AttemptOutcome.Succeeded, start);

        (await store.NextClaimAsync(token)).Now.ShouldBe(start);
        (await claimer.Deliveries.ReadAsync(token)).EndpointId.ShouldBe(endpoint);

        await stopping.CancelAsync();
        await run;

        store.Due.ShouldBe(0);
    }

    [Fact]
    public async Task RunAsync_GivenRoomThatCameBackWhileTheClaimWasOut_ClaimsAgainWithoutPausing()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        DateTimeOffset start = time.GetUtcNow();
        DeliveryOptions options = Options(batchSize: 10);
        options.MaxConnectionsPerEndpoint = 2;
        EndpointCircuits circuits = new(options, new CircuitOptions());
        ClaimedDelivery seen = TestDeliveries.Claimed(start + Lease);
        EndpointCircuit circuit = circuits.For(seen);
        Admission.Granted first = circuit.TryAdmit(start).ShouldBeOfType<Admission.Granted>();
        Admission.Granted second = circuit.TryAdmit(start).ShouldBeOfType<Admission.Granted>();
        store.MakeDue(TestDeliveries.Claimed(start + Lease, seen.EndpointId));
        store.MakeDue(TestDeliveries.Claimed(start + Lease, seen.EndpointId));
        DeliveryClaimer claimer = new(store, options, circuits, Worker, time, new FakeLogger<DeliveryClaimer>());
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        store.ClaimGate = gate.Task;

        circuit.Record(first, AttemptOutcome.Succeeded, start);
        await store.NextClaimAsync(token);
        circuit.Record(second, AttemptOutcome.Succeeded, start);
        store.ClaimGate = Task.CompletedTask;
        gate.SetResult();

        (await store.NextClaimAsync(token)).Now.ShouldBe(start);
        await claimer.Deliveries.ReadAsync(token);
        await claimer.Deliveries.ReadAsync(token);

        await stopping.CancelAsync();
        await run;

        store.Rounds.Select(round => round.Limits.GetValueOrDefault(seen.EndpointId, -1)).Take(3).ShouldBe([0, 1, 1]);
    }

    [Fact]
    public async Task RunAsync_GivenAnEndpointAtItsRateLimit_ClaimsAgainTheMomentTheLimitHasRoom()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        DateTimeOffset start = time.GetUtcNow();
        DeliveryOptions options = Options(batchSize: 10);
        EndpointCircuits circuits = new(options, new CircuitOptions());
        WebhookEndpointId endpoint = WebhookEndpointId.New();
        EndpointCircuit circuit = circuits.For(TestDeliveries.Claimed(start + Lease, endpoint, rateLimitPerSecond: 2));

        for (int i = 0; i < 4; i++)
        {
            store.MakeDue(TestDeliveries.Claimed(start + Lease, endpoint, rateLimitPerSecond: 2));
        }

        DeliveryClaimer claimer = new(store, options, circuits, Worker, time, new FakeLogger<DeliveryClaimer>());
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);

        for (int i = 0; i < 2; i++)
        {
            await claimer.Deliveries.ReadAsync(token);
            circuit.Record(circuit.TryAdmit(start).ShouldBeOfType<Admission.Granted>(), AttemptOutcome.Succeeded, start);
        }

        foreach (int pause in new[] { 100, 100, 200, 400, 200 })
        {
            time.Advance(TimeSpan.FromMilliseconds(pause));
            await store.NextClaimAsync(token);
            await time.TimerCreatedAsync(token);
        }

        await stopping.CancelAsync();
        await run;

        store.Claims.Select(claim => (claim.Now - start).TotalMilliseconds).ShouldBe([0, 100, 200, 400, 800, 1000]);
        store.Rounds.Select(round => round.Limits[endpoint]).ShouldBe([2, 0, 0, 0, 0, 2]);
        store.Due.ShouldBe(0);
    }

    [Theory]
    [InlineData(250, 250)]
    [InlineData(250.5, 251)]
    public async Task RunAsync_GivenAnEndpointThatAskedForAPause_ClaimsAgainWhenItIsOverAndNotAMomentEarly(double asked, double resumed)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        DateTimeOffset start = time.GetUtcNow();
        DeliveryOptions options = Options(batchSize: 10);
        EndpointCircuits circuits = new(options, new CircuitOptions());
        ClaimedDelivery seen = TestDeliveries.Claimed(start + Lease);
        EndpointCircuit circuit = circuits.For(seen);
        circuit.Record(
            circuit.TryAdmit(start).ShouldBeOfType<Admission.Granted>(), AttemptOutcome.Throttled, start, TimeSpan.FromMilliseconds(asked));
        store.MakeDue(TestDeliveries.Claimed(start + Lease, seen.EndpointId));
        DeliveryClaimer claimer = new(store, options, circuits, Worker, time, new FakeLogger<DeliveryClaimer>());
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);
        time.Advance(TimeSpan.FromMilliseconds(asked - 100));
        await Task.Delay(50, token);
        time.Advance(TimeSpan.FromMilliseconds(resumed - asked));
        await store.NextClaimAsync(token);
        await claimer.Deliveries.ReadAsync(token);

        await stopping.CancelAsync();
        await run;

        store.Claims.Select(claim => (claim.Now - start).TotalMilliseconds).ShouldBe([0, 100, resumed]);
    }

    [Fact]
    public async Task Wake_GivenABatchStillWaitingForAWorker_DoesNotCutTheFloorShort()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        DateTimeOffset start = time.GetUtcNow();
        store.MakeDue(2, start + Lease);
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), time);
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        await store.NextClaimAsync(token);
        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);

        claimer.Wake();
        await Task.Delay(100, token);
        store.Claims.Count.ShouldBe(2);

        time.Advance(ClaimPacing.Floor);

        (await store.NextClaimAsync(token)).Now.ShouldBe(start + ClaimPacing.Floor);

        await stopping.CancelAsync();
        await run;
    }


    [Fact]
    public async Task RunAsync_GivenABatchThatFilledBeforeTheRoundWasOver_ResumesAfterTheEndpointServedLast()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        ClaimedDelivery first = TestDeliveries.Claimed(time.GetUtcNow() + Lease);
        ClaimedDelivery second = TestDeliveries.Claimed(time.GetUtcNow() + Lease);
        ClaimedDelivery third = TestDeliveries.Claimed(time.GetUtcNow() + Lease);
        store.MakeDue(first);
        store.MakeDue(second);
        store.MakeDue(third);
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), time);
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        await store.NextClaimAsync(token);
        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);
        time.Advance(ClaimPacing.Floor);
        await store.NextClaimAsync(token);

        await stopping.CancelAsync();
        await run;

        store.Rounds.Select(round => round.After).ShouldBe([null, second.EndpointId, null]);
    }

    [Fact]
    public async Task RunAsync_GivenAFullBatch_ClaimsAgainWithoutPausing()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        DateTimeOffset start = time.GetUtcNow();
        store.MakeDue(4, start + Lease);
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), time);
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        (await store.NextClaimAsync(token)).Now.ShouldBe(start);
        (await store.NextClaimAsync(token)).Now.ShouldBe(start);
        time.TimersCreated.ShouldBe(0);

        await stopping.CancelAsync();
        await run;
    }

    [Fact]
    public async Task RunAsync_GivenAClaimThatSetDeliveriesAside_ClaimsAgainWithoutPausingAndCountsThem()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        store.BlockedAnswers.Enqueue(3);
        SignallingTimeProvider time = new();
        DateTimeOffset start = time.GetUtcNow();
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), time);
        using MetricProbe blocked = new("hookwright.deliveries.blocked");
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        (await store.NextClaimAsync(token)).Now.ShouldBe(start);
        (await store.NextClaimAsync(token)).Now.ShouldBe(start);
        await time.TimerCreatedAsync(token);
        time.TimersCreated.ShouldBe(1);

        await stopping.CancelAsync();
        await run;

        blocked.Total.ShouldBe(3);
    }

    [Fact]
    public async Task RunAsync_GivenNothingDue_BacksOffFromTheFloorToThePollInterval()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        DateTimeOffset start = time.GetUtcNow();
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), time);
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        foreach (int pause in new[] { 100, 200, 400, 800, 1000, 1000 })
        {
            await store.NextClaimAsync(token);
            await time.TimerCreatedAsync(token);
            time.Advance(TimeSpan.FromMilliseconds(pause));
        }

        await store.NextClaimAsync(token);
        await stopping.CancelAsync();
        await run;

        store.Claims.Select(claim => (claim.Now - start).TotalMilliseconds).ShouldBe([0, 100, 300, 700, 1500, 2500, 3500]);
    }

    [Fact]
    public async Task RunAsync_GivenATrickle_PausesTheFloorAndOnlyThenBacksOff()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        DateTimeOffset start = time.GetUtcNow();
        store.MakeDue(1, start + Lease);
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), time);
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        foreach (int pause in new[] { 100, 100, 200 })
        {
            await store.NextClaimAsync(token);
            await time.TimerCreatedAsync(token);
            time.Advance(TimeSpan.FromMilliseconds(pause));
        }

        await store.NextClaimAsync(token);
        await stopping.CancelAsync();
        await run;

        store.Claims.Select(claim => (claim.Now - start).TotalMilliseconds).ShouldBe([0, 100, 200, 400]);
    }

    [Fact]
    public async Task RunAsync_GivenNoRoomDownstream_ClaimsNothingUntilThereIsAndThenOnlyWhatFits()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        store.MakeDue(10, time.GetUtcNow() + Lease);
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), time);
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        await store.NextClaimAsync(token);
        await store.NextClaimAsync(token);
        await Task.Delay(100, token);
        store.Claims.Count.ShouldBe(2);
        time.TimersCreated.ShouldBe(0);

        await claimer.Deliveries.ReadAsync(token);
        (await store.NextClaimAsync(token)).BatchSize.ShouldBe(1);

        await stopping.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Wake_GivenAnIdleClaimer_ClaimsAtOnceAndForgetsTheBackoff()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingLeaseStore store = new();
        SignallingTimeProvider time = new();
        DateTimeOffset start = time.GetUtcNow();
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), time);
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);

        claimer.Wake();
        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await store.NextClaimAsync(token);

        await stopping.CancelAsync();
        await run;

        store.Claims.Select(claim => (claim.Now - start).TotalMilliseconds).ShouldBe([0, 100, 100, 200]);
    }

    [Fact]
    public async Task RunAsync_GivenAClaimThatFails_LogsItAndBacksOffAsIfIdle()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        InvalidOperationException failure = new("the database went away");
        RecordingLeaseStore store = new() { NextClaimFailure = failure };
        SignallingTimeProvider time = new();
        DateTimeOffset start = time.GetUtcNow();
        FakeLogger<DeliveryClaimer> logger = new();
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), time, logger);
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);

        await store.NextClaimAsync(token);
        await time.TimerCreatedAsync(token);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await store.NextClaimAsync(token);

        await stopping.CancelAsync();
        await run;

        store.Claims.Select(claim => (claim.Now - start).TotalMilliseconds).ShouldBe([0, 100]);
        FakeLogRecord record = logger.Collector.GetSnapshot().ShouldHaveSingleItem();
        record.Level.ShouldBe(LogLevel.Error);
        record.Exception.ShouldBeSameAs(failure);
        record.Message.ShouldBe("web-01:4242:a1b2c3 could not claim deliveries. The next attempt is in 00:00:00.1000000");
    }

    [Fact]
    public async Task RunAsync_WhenStopped_CompletesDeliveries()
    {
        RecordingLeaseStore store = new();
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), new SignallingTimeProvider());
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);
        await store.NextClaimAsync(TestContext.Current.CancellationToken);

        await stopping.CancelAsync();
        await run;

        claimer.Deliveries.Completion.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_GivenAClaimTheStopCutsShortWithAnErrorOfTheProvidersOwn_StopsQuietlyAndCompletesDeliveries()
    {
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingLeaseStore store = new()
        {
            ClaimGate = gate.Task,
            ClaimCutShortAs = new InvalidOperationException("Operation cancelled by user.")
        };
        FakeLogger<DeliveryClaimer> logger = new();
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), new SignallingTimeProvider(), logger);
        using CancellationTokenSource stopping = new();

        Task run = claimer.RunAsync(stopping.Token);
        await store.NextClaimAsync(TestContext.Current.CancellationToken);

        await stopping.CancelAsync();
        await run;

        claimer.Deliveries.Completion.IsCompletedSuccessfully.ShouldBeTrue();
        logger.Collector.Count.ShouldBe(0);
    }

    [Fact]
    public async Task ReleaseAsync_GivenWorkStillHeld_HandsItBackAndSaysSo()
    {
        RecordingLeaseStore store = new() { ReleaseAnswer = 3 };
        SignallingTimeProvider time = new();
        FakeLogger<DeliveryClaimer> logger = new();
        DeliveryClaimer claimer = CreateClaimer(store, Options(batchSize: 2), time, logger);
        using MetricProbe released = new("hookwright.leases.released");

        (await claimer.ReleaseAsync(TestContext.Current.CancellationToken)).ShouldBe(3);

        store.Releases.ShouldHaveSingleItem().ShouldBe(new RecordingLeaseStore.ReleaseCall(Worker, time.GetUtcNow()));
        released.Total.ShouldBe(3);
        FakeLogRecord record = logger.Collector.GetSnapshot().ShouldHaveSingleItem();
        record.Level.ShouldBe(LogLevel.Information);
        record.Message.ShouldBe("web-01:4242:a1b2c3 handed back 3 deliveries it had not started");
    }

    [Fact]
    public async Task ReleaseAsync_GivenNothingHeld_SaysNothing()
    {
        FakeLogger<DeliveryClaimer> logger = new();
        DeliveryClaimer claimer = CreateClaimer(new RecordingLeaseStore(), Options(batchSize: 2), new SignallingTimeProvider(), logger);

        (await claimer.ReleaseAsync(TestContext.Current.CancellationToken)).ShouldBe(0);

        logger.Collector.Count.ShouldBe(0);
    }

    [Fact]
    public void Constructor_GivenNoWorkerId_Throws()
    {
        DeliveryOptions options = Options(batchSize: 2);

        Should.Throw<ArgumentException>(() => new DeliveryClaimer(
            new RecordingLeaseStore(), options, new EndpointCircuits(options, new CircuitOptions()), " ", new SignallingTimeProvider(), new FakeLogger<DeliveryClaimer>()));
    }

    private static DeliveryClaimer CreateClaimer(
          RecordingLeaseStore store,
          DeliveryOptions options,
          SignallingTimeProvider time,
          FakeLogger<DeliveryClaimer>? logger = null)
    {
        return new DeliveryClaimer(
            store, options, new EndpointCircuits(options, new CircuitOptions()), Worker, time, logger ?? new FakeLogger<DeliveryClaimer>());
    }
}