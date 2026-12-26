using System.Collections.Concurrent;

using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Events;
using Hookwright.Core.Storage;

namespace Hookwright.Store.Conformance;

public abstract class DeliveryLeaseStoreConformance : StoreConformance
{
    private const string Worker = "web-01:4242:a1b2c3";

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    protected DeliveryLeaseStoreConformance(IStoreHarness harness)
        : base(harness)
    {

    }

    [Fact]
    public async Task ClaimAsync_TakesDueDeliveriesUnderALease()
    {
        WebhookEndpoint endpoint = await SeedAsync(1);

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken);

        ClaimedDelivery only = claimed.ShouldHaveSingleItem();
        only.AttemptCount.ShouldBe(1);
        only.LeaseExpiresAt.ShouldBe(Now + Lease);
        only.EndpointId.ShouldBe(endpoint.Id);
        only.Url.ShouldBe(endpoint.Url);
        only.EventType.ShouldBe("order.created");
        only.Payload.ShouldBe("""{"index":0}""");
        only.SubscriberId.ShouldBe(endpoint.SubscriberId);
        only.EndpointHealth.ShouldBe(EndpointHealth.Healthy);
        only.ConsecutiveFailures.ShouldBe(0);
        only.FailingSince.ShouldBeNull();

        only.Secrets.ShouldHaveSingleItem().ProtectedKey.ShouldBe("protected-key");
    }

    [Fact]
    public async Task ClaimAsync_GivenAnEndpointWithARateLimit_CarriesItOnEveryDeliveryClaimedForIt()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        WebhookEndpoint unlimited = await SeedAsync(1);
        WebhookEndpoint limited;

        await using (IStoreSession session = OpenSession())
        {
            limited = await SeedDueDeliveriesAsync(session, 2, token, rateLimitPerSecond: 25);
        }

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync("web-01:4242:a1b2c3", 10, Lease, Now, token);

        claimed.Where(delivery => delivery.EndpointId == limited.Id).Select(delivery => delivery.RateLimitPerSecond).ShouldBe([25, 25]);
        claimed.Single(delivery => delivery.EndpointId == unlimited.Id).RateLimitPerSecond.ShouldBeNull();
    }

    [Fact]
    public async Task ClaimAsync_GivenSeveralEndpoints_ServesThemInTurnAndResumesWhereItStopped()
    {
        await SeedAsync(4);
        await SeedAsync(4);
        await SeedAsync(4);
        IReadOnlyList<WebhookEndpointId> order = await RoundOrderAsync();
        CancellationToken token = TestContext.Current.CancellationToken;

        await using IStoreSession worker = OpenSession();
        ClaimedBatch first = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 4, Lease, Now, Round(perEndpoint: 2), token);
        ClaimedBatch second = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 4, Lease, Now, Round(perEndpoint: 2, after: first.ResumeAfter), token);
        ClaimedBatch third = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 4, Lease, Now, Round(perEndpoint: 2, after: second.ResumeAfter), token);

        Served(first).ShouldBe([order[0], order[0], order[1], order[1]]);
        first.ResumeAfter.ShouldBe(order[1]);
        Served(second).ShouldBe([order[2], order[2], order[0], order[0]]);
        second.ResumeAfter.ShouldBe(order[0]);
        Served(third).ShouldBe([order[1], order[1], order[2], order[2]]);
        third.ResumeAfter.ShouldBe(order[2]);
    }

    [Fact]
    public async Task ClaimAsync_GivenARoundThatComesBackToWhereItStarted_ServesNoEndpointTwiceAndStartsAfresh()
    {
        await SeedAsync(5);
        await SeedAsync(5);
        IReadOnlyList<WebhookEndpointId> order = await RoundOrderAsync();

        await using IStoreSession worker = OpenSession();
        ClaimedBatch batch = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, Round(perEndpoint: 2, after: order[0]), TestContext.Current.CancellationToken);

        Served(batch).ShouldBe([order[1], order[1], order[0], order[0]]);
        batch.ResumeAfter.ShouldBeNull();
    }

    [Fact]
    public async Task ClaimAsync_GivenLimits_TakesNoMoreThanEachEndpointMayGive()
    {
        await SeedAsync(3);
        await SeedAsync(3);
        await SeedAsync(3);
        IReadOnlyList<WebhookEndpointId> order = await RoundOrderAsync();
        CancellationToken token = TestContext.Current.CancellationToken;

        await using IStoreSession worker = OpenSession();
        ClaimedBatch batch = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, Round(perEndpoint: 2, limits: [(order[1], 0), (order[2], 1)]), token);

        Served(batch).ShouldBe([order[0], order[0], order[2]]);
        batch.ResumeAfter.ShouldBeNull();
        (await worker.Deliveries.ClaimAsync("web-01:4242:a1b2c3", 10, Lease, Now, token)).Count.ShouldBe(6);
    }

    [Fact]
    public async Task ClaimAsync_GivenAnEndpointWithNothingDueYet_PassesOverItToTheNext()
    {
        await SeedAsync(1);
        await SeedAsync(1);
        await SeedAsync(1);
        IReadOnlyList<WebhookEndpointId> order = await RoundOrderAsync();
        CancellationToken token = TestContext.Current.CancellationToken;
        DateTimeOffset later = Now.AddMinutes(5);

        await using IStoreSession worker = OpenSession();
        ClaimedDelivery failing = (await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, Round(perEndpoint: 10, limits: [(order[1], 0), (order[2], 0)]), token))
            .Deliveries.ShouldHaveSingleItem();
        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3",
            [Completion(failing, new RetryDecision.Retry(later), Now.AddSeconds(1), AttemptOutcome.ServerError, 503)],
            token);

        ClaimedBatch batch = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now.AddSeconds(2), Round(perEndpoint: 10), token);

        Served(batch).ShouldBe([order[1], order[2]]);
        (await worker.Deliveries.ClaimAsync("web-01:4242:a1b2c3", 10, Lease, later, token))
            .ShouldHaveSingleItem()
            .EndpointId.ShouldBe(order[0]);
    }

    [Fact]
    public async Task ClaimAsync_GivenRoundsAndManyWorkersAtOnce_HandsOutEveryDeliveryExactlyOnce()
    {
        const int Endpoints = 6;
        const int Each = 200;
        const int Workers = 8;

        for (int i = 0; i < Endpoints; i++)
        {
            await SeedAsync(Each);
        }

        CancellationToken token = TestContext.Current.CancellationToken;

        List<DeliveryId>[] results = await Task.WhenAll(
            Enumerable.Range(0, Workers).Select(worker => Task.Run(
                async () =>
                {
                    List<DeliveryId> taken = [];
                    ClaimedBatch batch = new([], null);

                    await using IStoreSession session = OpenSession();

                    do
                    {
                        batch = await session.Deliveries.ClaimAsync(
                            $"worker-{worker}", 10, Lease, Now, Round(perEndpoint: 3, after: batch.ResumeAfter), token);
                        taken.AddRange(batch.Deliveries.Select(delivery => delivery.DeliveryId));
                    }
                    while (batch.Deliveries.Count > 0);

                    return taken;
                },
                token)));

        DeliveryId[] claimed = [.. results.SelectMany(result => result)];

        claimed.Length.ShouldBe(Endpoints * Each);
        claimed.Distinct().Count().ShouldBe(Endpoints * Each);
    }

    [Fact]
    public async Task ClaimAsync_GivenNothingDueYet_ReturnsNothing()
    {
        await SeedAsync(3);

        await using IStoreSession worker = OpenSession();

        (await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now.AddHours(-1), TestContext.Current.CancellationToken))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task ClaimAsync_TakesNoMoreThanTheBatchSize()
    {
        await SeedAsync(5);

        await using IStoreSession worker = OpenSession();

        (await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 2, Lease, Now, TestContext.Current.CancellationToken))
            .Count.ShouldBe(2);
    }

    [Fact]
    public async Task ClaimAsync_GivenManyWorkersAtOnce_NeverHandsOutTheSameDeliveryTwice()
    {
        const int Workers = 16;
        const int Available = 20;
        const int Batch = 5;

        await SeedAsync(Available);

        CancellationToken token = TestContext.Current.CancellationToken;

        IReadOnlyList<ClaimedDelivery>[] results = await Task.WhenAll(
            Enumerable.Range(0, Workers).Select(worker => Task.Run(
                async () =>
                {
                    await using IStoreSession session = OpenSession();

                    return await session.Deliveries.ClaimAsync(
                        $"worker-{worker}", Batch, Lease, Now, token);
                },
                token)));

        DeliveryId[] claimed =
        [
            .. results.SelectMany(result => result.Select(delivery => delivery.DeliveryId))
        ];

        claimed.Distinct().Count().ShouldBe(Available);
        claimed.Length.ShouldBe(Available);
    }

    [Fact]
    public async Task ClaimAsync_GivenABacklogAndManyWorkers_HandsOutEveryDeliveryExactlyOnce()
    {
        const int Backlog = 10000;
        const int Workers = 8;
        const int Batch = 100;

        await SeedAsync(Backlog);

        CancellationToken token = TestContext.Current.CancellationToken;

        List<DeliveryId>[] results = await Task.WhenAll(
            Enumerable.Range(0, Workers).Select(worker => Task.Run(
                async () =>
                {
                    List<DeliveryId> taken = [];
                    IReadOnlyList<ClaimedDelivery> claimed;

                    await using IStoreSession session = OpenSession();

                    do
                    {
                        claimed = await session.Deliveries.ClaimAsync($"worker-{worker}", Batch, Lease, Now, token);
                        taken.AddRange(claimed.Select(delivery => delivery.DeliveryId));
                    }
                    while (claimed.Count > 0);

                    return taken;
                },
                token)));

        DeliveryId[] claimed = [.. results.SelectMany(result => result)];

        claimed.Length.ShouldBe(Backlog);
        claimed.Distinct().Count().ShouldBe(Backlog);
    }

    [Fact]
    public async Task ClaimAsync_CountsAnAttemptEvenWhenTheWorkerNeverReports()
    {
        await SeedAsync(1);

        await using IStoreSession dying = OpenSession();
        (await dying.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem()
            .AttemptCount.ShouldBe(1);

        DateTimeOffset afterTheLease = Now + Lease + TimeSpan.FromMinutes(1);

        await using IStoreSession session = OpenSession();
        (await session.Deliveries.ReclaimExpiredLeasesAsync(afterTheLease, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem()
            .ShouldBe(new ReclaimedLeases("web-01:4242:a1b2c3", 1));

        await using IStoreSession next = OpenSession();
        (await next.Deliveries.ClaimAsync(
            "web-02:4242:a1b2c3", 10, Lease, afterTheLease, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem()
            .AttemptCount.ShouldBe(2);
    }

    [Fact]
    public async Task CompleteAsync_GivenAHeldLease_CompletesTheDelivery()
    {
        await SeedAsync(1);

        await using IStoreSession worker = OpenSession();
        ClaimedDelivery claimed = (await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

        (await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3", [Completion(claimed, new RetryDecision.Succeeded(), Now.AddSeconds(1))],
            TestContext.Current.CancellationToken))
            .Applied.ShouldBe(1);

        await using IStoreSession anotherWorker = OpenSession();
        (await anotherWorker.Deliveries.ClaimAsync(
            "web-02:4242:a1b2c3", 10, Lease, Now.AddHours(1), TestContext.Current.CancellationToken))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task CompleteAsync_GivenARetry_ReturnsTheDeliveryToTheQueueWhenItIsDue()
    {
        await SeedAsync(1);
        DateTimeOffset retryAt = Now.AddMinutes(5);

        await using IStoreSession worker = OpenSession();

        ClaimedDelivery claimed = (await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3", [Completion(claimed, new RetryDecision.Retry(retryAt), Now.AddSeconds(1))],
            TestContext.Current.CancellationToken);

        await using IStoreSession early = OpenSession();
        (await early.Deliveries.ClaimAsync(
            "web-02:4242:a1b2c3", 10, Lease, retryAt.AddSeconds(-1), TestContext.Current.CancellationToken))
            .ShouldBeEmpty();

        await using IStoreSession due = OpenSession();
        (await due.Deliveries.ClaimAsync(
            "web-02:4242:a1b2c3", 10, Lease, retryAt, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem()
            .AttemptCount.ShouldBe(2);
    }

    [Fact]
    public async Task CompleteAsync_GivenALapsedLease_ChangesNothing()
    {
        await SeedAsync(1);

        await using IStoreSession stalled = OpenSession();
        ClaimedDelivery claimed = (await stalled.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

        (await stalled.Deliveries.CompleteAsync(
            "web-02:4242:a1b2c3", [Completion(claimed, new RetryDecision.Succeeded(), Now.AddSeconds(1))],
            TestContext.Current.CancellationToken))
            .Applied.ShouldBe(0);

        DateTimeOffset afterLease = Now + Lease + TimeSpan.FromMinutes(1);

        await using IStoreSession alive = OpenSession();
        (await alive.Deliveries.ReclaimExpiredLeasesAsync(
            afterLease, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem()
            .ShouldBe(new ReclaimedLeases("web-01:4242:a1b2c3", 1));
    }

    [Fact]
    public async Task CompleteAsync_GivenGone_DisablesTheEndpoint()
    {
        WebhookEndpoint endpoint = await SeedAsync(1);

        await using IStoreSession worker = OpenSession();
        ClaimedDelivery claimed = (await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

        CompletionReport report = await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3",
            [Completion(claimed, new RetryDecision.RetireEndpoint(), Now.AddSeconds(1), AttemptOutcome.Gone, 410)],
            TestContext.Current.CancellationToken);

        report.Retired.ShouldHaveSingleItem().Id.ShouldBe(endpoint.Id);

        await using IStoreSession reader = OpenSession();

        WebhookEndpoint retired = (await reader.Endpoints.FindAsync(
            endpoint.Id, TestContext.Current.CancellationToken)).ShouldNotBeNull();

        retired.IsEnabled.ShouldBeFalse();
        retired.DisabledReason.ShouldBe(DeliveryCompletion.GoneReason);
        retired.DisabledAt.ShouldBe(Now.AddSeconds(1));

        (await reader.Endpoints.ListForSubscriberAsync(
            endpoint.SubscriberId, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem()
            .Id.ShouldBe(endpoint.Id);
    }

    [Fact]
    public async Task CompleteAsync_GivenABatchOfMixedOutcomes_AppliesEachToItsOwnDelivery()
    {
        await SeedAsync(3);
        DateTimeOffset retryAt = Now.AddMinutes(5);


        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken);
        claimed.Count.ShouldBe(3);

        (await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3",
            [
                Completion(claimed[0], new RetryDecision.Succeeded(), Now.AddSeconds(1)),
                Completion(claimed[1], new RetryDecision.Retry(retryAt), Now.AddSeconds(1), AttemptOutcome.ServerError, 503),
                Completion(claimed[2], new RetryDecision.Fail(), Now.AddSeconds(1), AttemptOutcome.Rejected, 400)
            ],
            TestContext.Current.CancellationToken))
            .Applied.ShouldBe(3);

        await using IStoreSession early = OpenSession();
        (await early.Deliveries.ClaimAsync(
            "web-02:4242:a1b2c3", 10, Lease, retryAt.AddSeconds(-1), TestContext.Current.CancellationToken))
            .ShouldBeEmpty();

        await using IStoreSession due = OpenSession();
        ClaimedDelivery retried = (await due.Deliveries.ClaimAsync(
            "web-02:4242:a1b2c3", 10, Lease, Now.AddHours(1), TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

        retried.DeliveryId.ShouldBe(claimed[1].DeliveryId);
        retried.AttemptCount.ShouldBe(2);
    }

    [Fact]
    public async Task CompleteAsync_GivenADeferral_ReturnsTheDeliveryToTheQueueWithItsAttemptGivenBack()
    {
        await SeedAsync(1);
        DateTimeOffset dueAt = Now.AddSeconds(30);

        await using IStoreSession worker = OpenSession();
        ClaimedDelivery claimed = (await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

        (await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3", [DeliveryCompletion.Deferred(claimed, dueAt)], TestContext.Current.CancellationToken))
            .Applied.ShouldBe(1);

        await using IStoreSession early = OpenSession();
        (await early.Deliveries.ClaimAsync(
            "web-02:4242:a1b2c3", 10, Lease, dueAt.AddSeconds(-1), TestContext.Current.CancellationToken))
            .ShouldBeEmpty();

        await using IStoreSession due = OpenSession();
        (await due.Deliveries.ClaimAsync(
            "web-02:4242:a1b2c3", 10, Lease, dueAt, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem()
            .AttemptCount.ShouldBe(1);

        (await CountAttemptsAsync(due)).ShouldBe(0);
    }

    [Fact]
    public async Task CompleteAsync_GivenACancellation_AbandonsTheDeliveryWithoutAnAttempt()
    {
        await SeedAsync(1);

        await using IStoreSession worker = OpenSession();
        ClaimedDelivery claimed = (await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

        (await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3", [DeliveryCompletion.Cancelled(claimed, Now.AddSeconds(1))], TestContext.Current.CancellationToken))
            .Applied.ShouldBe(1);

        await using IStoreSession later = OpenSession();
        (await later.Deliveries.ClaimAsync(
            "web-02:4242:a1b2c3", 10, Lease, Now.AddHours(1), TestContext.Current.CancellationToken))
            .ShouldBeEmpty();
        (await later.Deliveries.ReclaimExpiredLeasesAsync(
            Now + Lease + TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))
            .ShouldBeEmpty();
        (await CountAttemptsAsync(later)).ShouldBe(0);
    }

    [Fact]
    public async Task CompleteAsync_GivenARetirement_DisablesTheEndpointForTheReasonAndReportsItOnce()
    {
        WebhookEndpoint endpoint = await SeedAsync(2);

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken);
        claimed.Count.ShouldBe(2);

        CompletionReport first = await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3",
            [Retirement(claimed[0], "The endpoint has failed continuously since 2025-12-27.", Now.AddSeconds(1))],
            TestContext.Current.CancellationToken);

        first.Applied.ShouldBe(1);
        first.Retired.ShouldHaveSingleItem().Id.ShouldBe(endpoint.Id);

        CompletionReport second = await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3",
            [Retirement(claimed[1], "The endpoint has failed continuously since 2025-12-28.", Now.AddSeconds(2))],
            TestContext.Current.CancellationToken);

        second.Applied.ShouldBe(1);
        second.Retired.ShouldBeEmpty();

        await using IStoreSession reader = OpenSession();
        WebhookEndpoint retired = (await reader.Endpoints.FindAsync(
            endpoint.Id, TestContext.Current.CancellationToken)).ShouldNotBeNull();

        retired.IsEnabled.ShouldBeFalse();
        retired.DisabledReason.ShouldBe("The endpoint has failed continuously since 2025-12-27.");
        retired.DisabledAt.ShouldBe(Now.AddSeconds(1));
        (await CountAttemptsAsync(reader)).ShouldBe(2);
    }

    [Fact]
    public async Task CompleteAsync_GivenAFailureThatPassesWhileTheBatchIsWritten_WritesTheBatchOnce()
    {
        TransientFaults faults = new();
        faults.FailNextSave();

        await WritesTheBatchOnceAsync(faults);
    }

    [Fact]
    public async Task CompleteAsync_GivenACommitThatNeverArrives_WritesTheBatchOnce()
    {
        TransientFaults faults = new();
        faults.FailNextCommit();

        await WritesTheBatchOnceAsync(faults);
    }

    [Fact]
    public async Task CompleteAsync_GivenACommitWhoseAnswerIsLost_ReportsTheBatchItWroteAndWritesNoneOfItAgain()
    {
        TransientFaults faults = new();
        faults.LoseNextCommitAnswer();

        await WritesTheBatchOnceAsync(faults);
    }

    [Fact]
    public async Task CompleteAsync_GivenACommitThatNeverArrivesAndABatchWithNoAttempt_WritesTheBatchOnce()
    {
        TransientFaults faults = new();
        faults.FailNextCommit();

        await WritesABatchWithNoAttemptOnceAsync(faults);
    }

    [Fact]
    public async Task CompleteAsync_GivenACommitWhoseAnswerIsLostAndABatchWithNoAttempt_ReportsTheBatchItWrote()
    {
        TransientFaults faults = new();
        faults.LoseNextCommitAnswer();

        await WritesABatchWithNoAttemptOnceAsync(faults);
    }

    [Theory]
    [InlineData(2, EndpointHealth.Healthy)]
    [InlineData(3, EndpointHealth.Degraded)]
    [InlineData(10, EndpointHealth.Failing)]
    public async Task CompleteAsync_GivenFailures_CountsThemAgainstTheEndpointFromTheFirst(int failures, EndpointHealth expected)
    {
        WebhookEndpoint endpoint = await SeedAsync(failures);

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", failures, Lease, Now, TestContext.Current.CancellationToken);

        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3",
            [.. claimed.Select((delivery, i) => Failure(delivery, Now.AddSeconds(i + 1)))],
            TestContext.Current.CancellationToken);

        WebhookEndpoint found = await FindAsync(endpoint.Id);
        found.ConsecutiveFailures.ShouldBe(failures);
        found.FailingSince.ShouldBe(Now.AddSeconds(1));
        found.Health.ShouldBe(expected);
    }

    [Fact]
    public async Task CompleteAsync_GivenFailuresInSeparateBatches_AddsThemToWhatTheEndpointHad()
    {
        WebhookEndpoint endpoint = await SeedAsync(2);

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 2, Lease, Now, TestContext.Current.CancellationToken);

        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3", [Failure(claimed[0], Now.AddSeconds(1))], TestContext.Current.CancellationToken);
        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3", [Failure(claimed[1], Now.AddSeconds(2))], TestContext.Current.CancellationToken);

        WebhookEndpoint found = await FindAsync(endpoint.Id);
        found.ConsecutiveFailures.ShouldBe(2);
        found.FailingSince.ShouldBe(Now.AddSeconds(1));
        found.Health.ShouldBe(EndpointHealth.Healthy);
    }

    [Fact]
    public async Task CompleteAsync_GivenAnAnswer_EndsTheEndpointsRunOfFailures()
    {
        WebhookEndpoint endpoint = await SeedAsync(2);

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 2, Lease, Now, TestContext.Current.CancellationToken);

        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3", [Failure(claimed[0], Now.AddSeconds(1))], TestContext.Current.CancellationToken);
        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3",
            [Completion(claimed[1], new RetryDecision.Fail(), Now.AddSeconds(2), AttemptOutcome.Rejected, 403)],
            TestContext.Current.CancellationToken);

        WebhookEndpoint found = await FindAsync(endpoint.Id);
        found.ConsecutiveFailures.ShouldBe(0);
        found.FailingSince.ShouldBeNull();
        found.Health.ShouldBe(EndpointHealth.Healthy);
    }

    [Fact]
    public async Task CompleteAsync_GivenABatchInWhichTheEndpointAnswersThenFails_KeepsOnlyWhatFollowedTheAnswer()
    {
        WebhookEndpoint endpoint = await SeedAsync(4);

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 4, Lease, Now, TestContext.Current.CancellationToken);

        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3", [Failure(claimed[0], Now.AddSeconds(1))], TestContext.Current.CancellationToken);
        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3",
            [
                Failure(claimed[3], Now.AddSeconds(4)),
                Completion(claimed[2], new RetryDecision.Succeeded(), Now.AddSeconds(3)),
                Failure(claimed[1], Now.AddSeconds(2))
            ],
            TestContext.Current.CancellationToken);

        WebhookEndpoint found = await FindAsync(endpoint.Id);
        found.ConsecutiveFailures.ShouldBe(1);
        found.FailingSince.ShouldBe(Now.AddSeconds(4));
        found.Health.ShouldBe(EndpointHealth.Healthy);
    }

    [Fact]
    public async Task CompleteAsync_GivenAnAttemptThatSaysNothingAboutTheEndpoint_LeavesItsHealthAlone()
    {
        WebhookEndpoint endpoint = await SeedAsync(2);

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 2, Lease, Now, TestContext.Current.CancellationToken);

        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3", [Failure(claimed[0], Now.AddSeconds(1))], TestContext.Current.CancellationToken);
        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3", [Unsendable(claimed[1], Now.AddSeconds(2))], TestContext.Current.CancellationToken);

        WebhookEndpoint found = await FindAsync(endpoint.Id);
        found.ConsecutiveFailures.ShouldBe(1);
        found.FailingSince.ShouldBe(Now.AddSeconds(1));
    }

    [Fact]
    public async Task CompleteAsync_GivenADisabledEndpoint_LeavesItsHealthAlone()
    {
        WebhookEndpoint endpoint = await SeedAsync(2);

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(
            "web-01:4242:a1b2c3", 2, Lease, Now, TestContext.Current.CancellationToken);

        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3",
            [Retirement(claimed[0], "The endpoint has failed continuously since 2025-12-27.", Now.AddSeconds(1))],
            TestContext.Current.CancellationToken);
        await worker.Deliveries.CompleteAsync(
            "web-01:4242:a1b2c3", [Failure(claimed[1], Now.AddSeconds(2))], TestContext.Current.CancellationToken);

        WebhookEndpoint found = await FindAsync(endpoint.Id);
        found.Health.ShouldBe(EndpointHealth.Disabled);
        found.ConsecutiveFailures.ShouldBe(1);
        found.FailingSince.ShouldBe(Now.AddSeconds(1));
    }

    [Fact]
    public async Task ReclaimExpiredLeasesAsync_GivenALiveLease_LeavesItAlone()
    {
        await SeedAsync(1);

        await using IStoreSession worker = OpenSession();
        await worker.Deliveries.ClaimAsync("web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken);

        (await worker.Deliveries.ReclaimExpiredLeasesAsync(
            Now.AddSeconds(30), TestContext.Current.CancellationToken))
            .ShouldBeEmpty();

        (await worker.Deliveries.ClaimAsync(
            "web-02:4242:a1b2c3", 10, Lease, Now.AddSeconds(30), TestContext.Current.CancellationToken))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task ReclaimExpiredLeasesAsync_GivenAnInstantWithAnOffset_ReclaimsByTheInstant()
    {
        await SeedAsync(1);

        await using IStoreSession dying = OpenSession();
        await dying.Deliveries.ClaimAsync("web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken);

        DateTimeOffset afterTheLease = (Now + Lease + TimeSpan.FromMinutes(1)).ToOffset(TimeSpan.FromHours(-5));

        await using IStoreSession worker = OpenSession();
        (await worker.Deliveries.ReclaimExpiredLeasesAsync(afterTheLease, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem()
            .ShouldBe(new ReclaimedLeases("web-01:4242:a1b2c3", 1));

        await using IStoreSession nextWorker = OpenSession();
        (await nextWorker.Deliveries.ClaimAsync("web-02:4242:a1b2c3", 10, Lease, afterTheLease, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem()
            .LeaseExpiresAt.ShouldBe(afterTheLease + Lease);
    }

    [Fact]
    public async Task ReclaimExpiredLeasesAsync_GivenTwoDeadWorkers_NamesEachWithWhatItDropped()
    {
        await SeedAsync(3);

        await using IStoreSession first = OpenSession();
        (await first.Deliveries.ClaimAsync("web-01:4242:a1b2c3", 2, Lease, Now, TestContext.Current.CancellationToken))
            .Count.ShouldBe(2);

        await using IStoreSession second = OpenSession();
        (await second.Deliveries.ClaimAsync("web-02:4242:a1b2c3", 2, Lease, Now, TestContext.Current.CancellationToken))
            .Count.ShouldBe(1);

        DateTimeOffset afterTheLease = Now + Lease + TimeSpan.FromMinutes(1);

        await using IStoreSession reaper = OpenSession();
        IReadOnlyList<ReclaimedLeases> reclaimed = await reaper.Deliveries.ReclaimExpiredLeasesAsync(
            afterTheLease, TestContext.Current.CancellationToken);

        reclaimed.ShouldBe(
            [new ReclaimedLeases("web-01:4242:a1b2c3", 2), new ReclaimedLeases("web-02:4242:a1b2c3", 1)],
            ignoreOrder: true);
    }

    [Fact]
    public async Task ReleaseAsync_GivenAStoppingWorker_HandsItsLeasesBackWithTheirAttempt()
    {
        await SeedAsync(2);

        await using IStoreSession stopping = OpenSession();
        (await stopping.Deliveries.ClaimAsync("web-01:4242:a1b2c3", 10, Lease, Now, TestContext.Current.CancellationToken))
            .Count.ShouldBe(2);

        (await stopping.Deliveries.ReleaseAsync("web-01:4242:a1b2c3", Now.AddSeconds(5), TestContext.Current.CancellationToken))
            .ShouldBe(2);

        await using IStoreSession next = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await next.Deliveries.ClaimAsync(
            "web-02:4242:a1b2c3", 10, Lease, Now.AddSeconds(5), TestContext.Current.CancellationToken);

        claimed.Count.ShouldBe(2);
        claimed.ShouldAllBe(delivery => delivery.AttemptCount == 1);
    }

    [Fact]
    public async Task ReleaseAsync_GivenAnotherWorkersLeases_LeavesThemAlone()
    {
        await SeedAsync(2);

        await using IStoreSession first = OpenSession();
        await first.Deliveries.ClaimAsync("web-01:4242:a1b2c3", 1, Lease, Now, TestContext.Current.CancellationToken);

        await using IStoreSession second = OpenSession();
        await second.Deliveries.ClaimAsync("web-02:4242:a1b2c3", 1, Lease, Now, TestContext.Current.CancellationToken);

        (await first.Deliveries.ReleaseAsync("web-01:4242:a1b2c3", Now, TestContext.Current.CancellationToken)).ShouldBe(1);
        (await first.Deliveries.ReleaseAsync("web-01:4242:a1b2c3", Now, TestContext.Current.CancellationToken)).ShouldBe(0);

        await using IStoreSession reaper = OpenSession();
        (await reaper.Deliveries.ReclaimExpiredLeasesAsync(
            Now + Lease + TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem()
            .ShouldBe(new ReclaimedLeases("web-02:4242:a1b2c3", 1));
    }

    [Fact]
    public async Task CompleteAsync_GivenTwoWorkersReportingOnTheSameEndpointsInOppositeOrders_WritesEveryBatch()
    {
        const int Batches = 150;

        WebhookEndpoint one = await SeedAsync(20);
        WebhookEndpoint other = await SeedAsync(20);
        using CancellationTokenSource patience = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        patience.CancelAfter(TimeSpan.FromMinutes(1));
        CancellationToken token = patience.Token;

        await Task.WhenAll(Enumerable.Range(0, 2).Select(number => Task.Run(
            async () =>
            {
                string worker = $"worker-{number}";

                await using IStoreSession session = OpenSession();

                for (int i = 0; i < Batches; i++)
                {
                    ClaimedBatch batch = await session.Deliveries.ClaimAsync(
                        worker, 2, Lease, Now, Round(perEndpoint: 1), token);
                    batch.Deliveries.Count.ShouldBe(2);

                    IEnumerable<ClaimedDelivery> reported = number == 0 ? batch.Deliveries : batch.Deliveries.Reverse();

                    await session.Deliveries.CompleteAsync(worker, [.. reported.Select(claimed => Failure(claimed, Now, Now))], token);
                }
            },
            token)));

        (await FindAsync(one.Id)).ConsecutiveFailures.ShouldBe(2 * Batches);
        (await FindAsync(other.Id)).ConsecutiveFailures.ShouldBe(2 * Batches);
    }

    [Theory]
    [InlineData("order-1")]
    [InlineData(WebhookEndpoint.SinglePartition)]
    public async Task ClaimAsync_GivenAPartition_TakesItsDeliveriesOneAtATimeOldestFirst(string partition)
    {
        WebhookEndpoint endpoint = await RegisterAsync();
        DeliveryId first = await PublishAsync(endpoint, partition, Now.AddSeconds(-3));
        DeliveryId second = await PublishAsync(endpoint, partition, Now.AddSeconds(-2));
        DeliveryId third = await PublishAsync(endpoint, partition, Now.AddSeconds(-1));
        CancellationToken token = TestContext.Current.CancellationToken;
        List<DeliveryId> sent = [];

        await using IStoreSession worker = OpenSession();

        for (int i = 0; i < 3; i++)
        {
            ClaimedDelivery claimed = (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldHaveSingleItem();
            (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldBeEmpty();

            claimed.PartitionKey.ShouldBe(partition);
            claimed.AttemptCount.ShouldBe(1);
            sent.Add(claimed.DeliveryId);
            await worker.Deliveries.CompleteAsync(
                Worker, [Completion(claimed, new RetryDecision.Succeeded(), Now)], token);
        }

        sent.ShouldBe([first, second, third]);
        (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldBeEmpty();
    }

    [Fact]
    public async Task CompleteAsync_GivenARetryInOnePartition_KeepsItsLaterDeliveriesWaitingWhileAnotherPartitionFlows()
    {
        WebhookEndpoint endpoint = await RegisterAsync();
        DeliveryId[] failing =
        [
            await PublishAsync(endpoint, "failing", Now.AddSeconds(-6)),
            await PublishAsync(endpoint, "failing", Now.AddSeconds(-4)),
            await PublishAsync(endpoint, "failing", Now.AddSeconds(-2))
        ];
        DeliveryId[] flowing =
        [
            await PublishAsync(endpoint, "flowing", Now.AddSeconds(-5)),
            await PublishAsync(endpoint, "flowing", Now.AddSeconds(-3)),
            await PublishAsync(endpoint, "flowing", Now.AddSeconds(-1))
        ];
        CancellationToken token = TestContext.Current.CancellationToken;
        DateTimeOffset retryAt = Now.AddMinutes(5);
        List<DeliveryId> sent = [];

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> heads = await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token);
        heads.Select(claimed => claimed.DeliveryId).ShouldBe([failing[0], flowing[0]], ignoreOrder: true);
        await worker.Deliveries.CompleteAsync(
            Worker,
            [
                .. heads.Select(claimed => claimed.DeliveryId == failing[0]
                    ? Completion(claimed, new RetryDecision.Retry(retryAt), Now, AttemptOutcome.ServerError, 503)
                    : Completion(claimed, new RetryDecision.Succeeded(), Now))
            ],
            token);

        for (DateTimeOffset now = Now; now <= retryAt.AddMinutes(2); now = now.AddMinutes(1))
        {
            foreach (ClaimedDelivery claimed in await worker.Deliveries.ClaimAsync(Worker, 10, Lease, now, token))
            {
                sent.Add(claimed.DeliveryId);
                await worker.Deliveries.CompleteAsync(
                    Worker, [Completion(claimed, new RetryDecision.Succeeded(), now)], token);
            }
        }

        sent.ShouldBe([flowing[1], flowing[2], failing[0], failing[1], failing[2]]);
    }

    [Fact]
    public async Task CompleteAsync_GivenDeliveriesWithOthersSetAsideBehindThem_SaysHowManyItReturnedToTheQueue()
    {
        WebhookEndpoint endpoint = await RegisterAsync();
        await PublishAsync(endpoint, "order-1", Now.AddSeconds(-5));
        await PublishAsync(endpoint, "order-1", Now.AddSeconds(-4));
        await PublishAsync(endpoint, "order-2", Now.AddSeconds(-3));
        await PublishAsync(endpoint, "order-2", Now.AddSeconds(-2));
        DeliveryId alone = await PublishAsync(endpoint, "order-3", Now.AddSeconds(-1));
        CancellationToken token = TestContext.Current.CancellationToken;

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token);
        claimed.Count.ShouldBe(3);

        CompletionReport followed = await worker.Deliveries.CompleteAsync(
            Worker,
            [.. claimed.Where(delivery => delivery.DeliveryId != alone).Select(delivery => Completion(delivery, new RetryDecision.Succeeded(), Now))],
            token);
        CompletionReport unfollowed = await worker.Deliveries.CompleteAsync(
            Worker,
            [Completion(claimed.Single(delivery => delivery.DeliveryId == alone), new RetryDecision.Succeeded(), Now)],
            token);

        followed.Unblocked.ShouldBe(2);
        unfollowed.Unblocked.ShouldBe(0);
    }

    [Fact]
    public async Task ClaimAsync_GivenAFailureThatPassesWhileDeliveriesAreSetAside_StillHandsOutWhatItClaimed()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        TransientFaults faults = new();
        WebhookEndpoint endpoint = await RegisterAsync();
        DeliveryId first = await PublishAsync(endpoint, "order-1", Now.AddSeconds(-2));
        await PublishAsync(endpoint, "order-1", Now.AddSeconds(-1));
        faults.FailNextStatement();

        await using IStoreSession worker = OpenSession(faults);
        ClaimedBatch batch = await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, Round(10), token);

        faults.Thrown.ShouldBe(1);
        batch.Deliveries.ShouldHaveSingleItem().DeliveryId.ShouldBe(first);
        batch.Blocked.ShouldBe(1);
    }

    [Fact]
    public async Task CompleteAsync_GivenAFailureThatPassesAfterTheBatchIsWritten_StillReportsTheBatch()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        TransientFaults faults = new();
        WebhookEndpoint endpoint = await RegisterAsync();
        await PublishAsync(endpoint, "order-1", Now.AddSeconds(-2));
        await PublishAsync(endpoint, "order-1", Now.AddSeconds(-1));

        await using IStoreSession worker = OpenSession(faults);
        ClaimedDelivery first = (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldHaveSingleItem();
        faults.FailTheStatementAfterTheNextCommit();

        CompletionReport report = await worker.Deliveries.CompleteAsync(
            Worker, [Completion(first, new RetryDecision.Succeeded(), Now)], token);

        faults.Thrown.ShouldBe(1);
        report.Applied.ShouldBe(1);
        report.Unblocked.ShouldBe(1);
    }

    [Fact]
    public async Task ClaimAsync_GivenTheSameKeyOnTwoEndpoints_KeepsAnOrderForEach()
    {
        WebhookEndpoint one = await RegisterAsync();
        WebhookEndpoint other = await RegisterAsync();
        DeliveryId[] oldest =
        [
            await PublishAsync(one, "order-1", Now.AddSeconds(-4)),
            await PublishAsync(other, "order-1", Now.AddSeconds(-3))
        ];
        await PublishAsync(one, "order-1", Now.AddSeconds(-2));
        await PublishAsync(other, "order-1", Now.AddSeconds(-1));
        CancellationToken token = TestContext.Current.CancellationToken;

        await using IStoreSession worker = OpenSession();
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token);

        claimed.Select(delivery => delivery.DeliveryId).ShouldBe(oldest, ignoreOrder: true);
        (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ClaimAsync_GivenDeliveriesWithNoPartitionBesideOnesWithOne_HoldsOnlyThePartitionToItsOrder()
    {
        WebhookEndpoint endpoint = await RegisterAsync();
        DeliveryId[] free =
        [
            await PublishAsync(endpoint, null, Now.AddSeconds(-5)),
            await PublishAsync(endpoint, null, Now.AddSeconds(-3)),
            await PublishAsync(endpoint, null, Now.AddSeconds(-1))
        ];
        DeliveryId oldest = await PublishAsync(endpoint, "order-1", Now.AddSeconds(-4));
        await PublishAsync(endpoint, "order-1", Now.AddSeconds(-2));

        await using IStoreSession worker = OpenSession();
        ClaimedBatch batch = await worker.Deliveries.ClaimAsync(
            Worker, 10, Lease, Now, Round(perEndpoint: 10), TestContext.Current.CancellationToken);

        batch.Deliveries.Select(delivery => delivery.DeliveryId).ShouldBe([.. free, oldest], ignoreOrder: true);
        batch.Deliveries.Count(delivery => delivery.PartitionKey is null).ShouldBe(3);
        batch.Blocked.ShouldBe(1);
    }

    [Fact]
    public async Task ClaimAsync_GivenMoreWaitingInAPartitionThanItComesTo_SetsAllOfItAsideAtOnce()
    {
        WebhookEndpoint endpoint = await RegisterAsync();
        List<DeliveryId> published = [];

        for (int i = 0; i < 12; i++)
        {
            published.Add(await PublishAsync(endpoint, "order-1", Now.AddSeconds(i - 60)));
        }

        CancellationToken token = TestContext.Current.CancellationToken;

        await using IStoreSession worker = OpenSession();
        ClaimedBatch first = await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, Round(perEndpoint: 3), token);
        ClaimedBatch second = await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, Round(perEndpoint: 3), token);

        first.Deliveries.ShouldHaveSingleItem().DeliveryId.ShouldBe(published[0]);
        first.Blocked.ShouldBe(2);
        second.Deliveries.ShouldBeEmpty();
        second.Blocked.ShouldBe(0);

        await worker.Deliveries.CompleteAsync(
            Worker, [Completion(first.Deliveries[0], new RetryDecision.Succeeded(), Now)], token);

        (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token))
            .ShouldHaveSingleItem()
            .DeliveryId.ShouldBe(published[1]);
    }

    [Fact]
    public async Task ClaimAsync_GivenABatchSpentOnSettingAside_StillSaysWhereTheRoundResumes()
    {
        WebhookEndpoint[] endpoints = [await RegisterAsync(), await RegisterAsync()];

        foreach (WebhookEndpoint endpoint in endpoints)
        {
            await PublishAsync(endpoint, "order-1", Now.AddSeconds(-3));
            await PublishAsync(endpoint, "order-1", Now.AddSeconds(-2));
            await PublishAsync(endpoint, "order-1", Now.AddSeconds(-1));
        }

        CancellationToken token = TestContext.Current.CancellationToken;

        await using IStoreSession worker = OpenSession();
        (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, Round(perEndpoint: 1), token)).Deliveries.Count.ShouldBe(2);

        ClaimedBatch first = await worker.Deliveries.ClaimAsync(Worker, 2, Lease, Now, Round(perEndpoint: 2), token);
        ClaimedBatch second = await worker.Deliveries.ClaimAsync(
            Worker, 2, Lease, Now, Round(perEndpoint: 2, after: first.ResumeAfter), token);

        first.Deliveries.ShouldBeEmpty();
        first.Blocked.ShouldBe(2);
        second.Deliveries.ShouldBeEmpty();
        second.Blocked.ShouldBe(2);
        WebhookEndpointId[] resumed = [first.ResumeAfter.ShouldNotBeNull(), second.ResumeAfter.ShouldNotBeNull()];
        resumed.ShouldBe(endpoints.Select(endpoint => endpoint.Id), ignoreOrder: true);
    }

    [Fact]
    public async Task ClaimAsync_GivenADeliveryWaitingBehindOneLeftSetAside_ReturnsThatOneToTheQueue()
    {
        WebhookEndpoint endpoint = await RegisterAsync();
        DeliveryId stranded = await PublishAsync(endpoint, "order-1", Now.AddSeconds(-2), blocked: true);
        await PublishAsync(endpoint, "order-1", Now.AddSeconds(-1));
        CancellationToken token = TestContext.Current.CancellationToken;

        await using IStoreSession worker = OpenSession();
        ClaimedBatch first = await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, Round(perEndpoint: 10), token);

        first.Deliveries.ShouldBeEmpty();
        first.Blocked.ShouldBe(1);
        (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token))
            .ShouldHaveSingleItem()
            .DeliveryId.ShouldBe(stranded);
    }

    [Fact]
    public async Task ClaimAsync_GivenDeliveriesOfAPartitionCreatedAtOneInstant_StillTakesThemOneAtATime()
    {
        WebhookEndpoint endpoint = await RegisterAsync();
        DeliveryId[] published =
        [
            await PublishAsync(endpoint, "order-1", Now.AddSeconds(-1)),
            await PublishAsync(endpoint, "order-1", Now.AddSeconds(-1)),
            await PublishAsync(endpoint, "order-1", Now.AddSeconds(-1))
        ];
        CancellationToken token = TestContext.Current.CancellationToken;
        List<DeliveryId> sent = [];

        await using IStoreSession worker = OpenSession();

        for (int i = 0; i < 3; i++)
        {
            ClaimedDelivery claimed = (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldHaveSingleItem();

            sent.Add(claimed.DeliveryId);
            await worker.Deliveries.CompleteAsync(
                Worker, [Completion(claimed, new RetryDecision.Succeeded(), Now)], token);
        }

        sent.ShouldBe(published, ignoreOrder: true);
    }

    [Fact]
    public async Task ClaimAsync_GivenPartitionsAndManyWorkersAtOnce_SendsEachInOrderAndNeverTwoOfOneAtOnce()
    {
        const int Partitions = 12;
        const int Each = 12;
        const int Workers = 8;

        WebhookEndpoint[] endpoints = [await RegisterAsync(), await RegisterAsync(), await RegisterAsync()];
        Dictionary<(WebhookEndpointId, string), List<DeliveryId>> published = [];

        for (int i = 0; i < Each; i++)
        {
            for (int partition = 0; partition < Partitions; partition++)
            {
                WebhookEndpoint endpoint = endpoints[partition % endpoints.Length];
                string key = $"order-{partition}";

                if (!published.TryGetValue((endpoint.Id, key), out List<DeliveryId>? ids))
                {
                    published[(endpoint.Id, key)] = ids = [];
                }

                ids.Add(await PublishAsync(endpoint, key, Now.AddSeconds((i * Partitions) + partition - 1000)));
            }
        }

        using CancellationTokenSource patience = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        patience.CancelAfter(TimeSpan.FromMinutes(1));
        CancellationToken token = patience.Token;
        ConcurrentDictionary<(WebhookEndpointId, string), DeliveryId> inFlight = [];
        ConcurrentQueue<ClaimedDelivery> sent = [];
        int left = Partitions * Each;

        await Task.WhenAll(Enumerable.Range(0, Workers).Select(number => Task.Run(
            async () =>
            {
                string worker = $"worker-{number}";
                ClaimedBatch batch = new([], null);

                await using IStoreSession session = OpenSession();

                while (Volatile.Read(ref left) > 0)
                {
                    batch = await session.Deliveries.ClaimAsync(
                        worker, 4, Lease, Now, Round(perEndpoint: 2, after: batch.ResumeAfter), token);

                    foreach (ClaimedDelivery claimed in batch.Deliveries)
                    {
                        inFlight.TryAdd((claimed.EndpointId, claimed.PartitionKey.ShouldNotBeNull()), claimed.DeliveryId)
                            .ShouldBeTrue();
                        sent.Enqueue(claimed);
                    }

                    foreach (ClaimedDelivery claimed in batch.Deliveries)
                    {
                        inFlight.TryRemove((claimed.EndpointId, claimed.PartitionKey.ShouldNotBeNull()), out _)
                            .ShouldBeTrue();
                    }

                    await session.Deliveries.CompleteAsync(
                        worker,
                        [.. batch.Deliveries.Select(claimed => Completion(claimed, new RetryDecision.Succeeded(), Now))],
                        token);
                    Interlocked.Add(ref left, -batch.Deliveries.Count);
                }
            },
            token)));

        foreach (((WebhookEndpointId endpointId, string key), List<DeliveryId> expected) in published)
        {
            sent.Where(claimed => claimed.EndpointId == endpointId && claimed.PartitionKey == key)
                .Select(claimed => claimed.DeliveryId)
                .ShouldBe(expected);
        }
    }

    [Fact]
    public async Task UnblockAsync_GivenADeliverySetAsideWithNothingUnfinishedAheadOfIt_ReturnsItToTheQueue()
    {
        WebhookEndpoint endpoint = await RegisterAsync();
        DeliveryId stranded = await PublishAsync(endpoint, "order-1", Now.AddSeconds(-1), blocked: true);
        CancellationToken token = TestContext.Current.CancellationToken;

        await using IStoreSession worker = OpenSession();
        (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldBeEmpty();

        (await worker.Deliveries.UnblockAsync(token)).ShouldBe(1);

        (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token))
            .ShouldHaveSingleItem()
            .DeliveryId.ShouldBe(stranded);
        (await worker.Deliveries.UnblockAsync(token)).ShouldBe(0);
    }

    [Fact]
    public async Task UnblockAsync_GivenADeliverySetAsideBehindAnUnfinishedOne_LeavesItWhereItIs()
    {
        WebhookEndpoint endpoint = await RegisterAsync();
        DeliveryId oldest = await PublishAsync(endpoint, "order-1", Now.AddSeconds(-2));
        DeliveryId waiting = await PublishAsync(endpoint, "order-1", Now.AddSeconds(-1), blocked: true);
        CancellationToken token = TestContext.Current.CancellationToken;

        await using IStoreSession worker = OpenSession();
        (await worker.Deliveries.UnblockAsync(token)).ShouldBe(0);

        ClaimedDelivery claimed = (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldHaveSingleItem();
        claimed.DeliveryId.ShouldBe(oldest);
        (await worker.Deliveries.UnblockAsync(token)).ShouldBe(0);
        (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldBeEmpty();

        await worker.Deliveries.CompleteAsync(
            Worker, [Completion(claimed, new RetryDecision.Succeeded(), Now)], token);

        (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token))
            .ShouldHaveSingleItem()
            .DeliveryId.ShouldBe(waiting);
    }

    private async Task WritesTheBatchOnceAsync(TransientFaults faults)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        WebhookEndpoint failing = await SeedAsync(2);
        WebhookEndpoint retiring = await SeedAsync(1);

        await using IStoreSession worker = OpenSession(faults);
        ILookup<WebhookEndpointId, ClaimedDelivery> claimed = (await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token))
            .ToLookup(delivery => delivery.EndpointId);

        CompletionReport report = await worker.Deliveries.CompleteAsync(
            Worker,
            [
                .. claimed[failing.Id].Select(delivery => Failure(delivery, Now.AddSeconds(1))),
                Retirement(claimed[retiring.Id].Single(), "The endpoint has failed continuously since 2025-12-27.", Now.AddSeconds(1))
            ],
            token);

        faults.Thrown.ShouldBe(1);
        faults.Savepoints.ShouldBe(0);
        report.Applied.ShouldBe(3);
        report.Retired.ShouldHaveSingleItem().Id.ShouldBe(retiring.Id);

        (await FindAsync(failing.Id)).ConsecutiveFailures.ShouldBe(2);
        (await FindAsync(retiring.Id)).IsEnabled.ShouldBeFalse();

        await using IStoreSession reader = OpenSession();
        (await reader.Deliveries.ReclaimExpiredLeasesAsync(Now + Lease + TimeSpan.FromMinutes(1), token)).ShouldBeEmpty();
        (await CountAttemptsAsync(reader)).ShouldBe(3);
    }

    private async Task WritesABatchWithNoAttemptOnceAsync(TransientFaults faults)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        DateTimeOffset dueAt = Now.AddSeconds(30);
        await SeedAsync(2);

        await using IStoreSession worker = OpenSession(faults);
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token);
        claimed.Count.ShouldBe(2);

        CompletionReport report = await worker.Deliveries.CompleteAsync(
            Worker,
            [DeliveryCompletion.Deferred(claimed[0], dueAt), DeliveryCompletion.Cancelled(claimed[1], Now.AddSeconds(1))],
            token);

        faults.Thrown.ShouldBe(1);
        report.Applied.ShouldBe(2);

        await using IStoreSession later = OpenSession();
        ClaimedDelivery deferred = (await later.Deliveries.ClaimAsync("web-02:4242:a1b2c3", 10, Lease, dueAt, token))
            .ShouldHaveSingleItem();

        deferred.DeliveryId.ShouldBe(claimed[0].DeliveryId);
        deferred.AttemptCount.ShouldBe(1);
    }

    private async Task<WebhookEndpoint> SeedAsync(int count)
    {
        await using IStoreSession session = OpenSession();

        return await SeedDueDeliveriesAsync(session, count, TestContext.Current.CancellationToken);
    }

    private async Task<WebhookEndpoint> RegisterAsync()
    {
        await using IStoreSession session = OpenSession();

        return await RegisterEndpointAsync(session, TestContext.Current.CancellationToken);
    }

    private async Task<DeliveryId> PublishAsync(
        WebhookEndpoint endpoint,
        string? partitionKey,
        DateTimeOffset createdAt,
        bool blocked = false)
    {
        await using IStoreSession session = OpenSession();
        WebhookEvent published = WebhookEvent.Create(endpoint.SubscriberId, "order.created", "{}", createdAt);
        Delivery delivery = Delivery.Create(published.Id, endpoint.Id, partitionKey, createdAt);

        if (blocked)
        {
            delivery.Block();
        }

        session.Events.Append(EventPublication.Create(published, [delivery]));
        await session.Events.CommitAsync(TestContext.Current.CancellationToken);

        return delivery.Id;
    }

    private async Task<IReadOnlyList<WebhookEndpointId>> RoundOrderAsync()
    {
        await using IStoreSession session = OpenSession();
        IReadOnlyList<ClaimedDelivery> everything = await session.Deliveries.ClaimAsync(
            "probe", 10000, Lease, Now, TestContext.Current.CancellationToken);
        await session.Deliveries.ReleaseAsync("probe", Now, TestContext.Current.CancellationToken);

        return [.. everything.Select(delivery => delivery.EndpointId).Distinct()];
    }

    private static ClaimRound Round(
        int perEndpoint,
        WebhookEndpointId? after = null,
        params (WebhookEndpointId Endpoint, int Most)[] limits)
    {
        return new ClaimRound(after, perEndpoint, limits.ToDictionary(limit => limit.Endpoint, limit => limit.Most));
    }

    private static IEnumerable<WebhookEndpointId> Served(ClaimedBatch batch)
    {
        return batch.Deliveries.Select(delivery => delivery.EndpointId);
    }

    private static DeliveryCompletion Completion(
        ClaimedDelivery claimed,
        RetryDecision decision,
        DateTimeOffset at,
        AttemptOutcome outcome = AttemptOutcome.Succeeded,
        int responseStatusCode = 200)
    {
        DeliveryAttempt attempt = DeliveryAttempt.FromResponse(
            claimed.DeliveryId, outcome, responseStatusCode, "body",
            null, at, TimeSpan.FromMilliseconds(20), "web-01:4242:a1b2c3");

        return DeliveryCompletion.From(claimed, attempt, decision, at);
    }

    private static DeliveryCompletion Retirement(ClaimedDelivery claimed, string reason, DateTimeOffset at)
    {
        DeliveryAttempt attempt = DeliveryAttempt.FromResponse(
            claimed.DeliveryId, AttemptOutcome.ServerError, 503, "body",
            null, at, TimeSpan.FromMilliseconds(20), "web-01:4242:a1b2c3");

        return DeliveryCompletion.Retiring(claimed, attempt, reason, at);
    }

    private static DeliveryCompletion Failure(ClaimedDelivery claimed, DateTimeOffset at)
    {
        return Failure(claimed, at, at.AddMinutes(5));
    }

    private static DeliveryCompletion Failure(ClaimedDelivery claimed, DateTimeOffset at, DateTimeOffset retryAt)
    {
        return Completion(claimed, new RetryDecision.Retry(retryAt), at, AttemptOutcome.ServerError, 503);
    }

    private static DeliveryCompletion Unsendable(ClaimedDelivery claimed, DateTimeOffset at)
    {
        DeliveryAttempt attempt = DeliveryAttempt.FromFailure(
            claimed.DeliveryId, AttemptOutcome.Unsendable, "no key", at, TimeSpan.FromMilliseconds(1), "web-01:4242:a1b2c3");

        return DeliveryCompletion.From(claimed, attempt, new RetryDecision.Fail(), at);
    }

    private async Task<WebhookEndpoint> FindAsync(WebhookEndpointId endpointId)
    {
        await using IStoreSession reader = OpenSession();

        return (await reader.Endpoints.FindAsync(endpointId, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    private static async Task<int> CountAttemptsAsync(IStoreSession session)
    {
        RetentionOptions options = new()
        {
            Attempts = TimeSpan.FromTicks(1),
            Events = TimeSpan.FromTicks(1),
            DeadDeliveries = TimeSpan.FromTicks(1)
        };

        return (await session.Retention.PruneAsync(
            RetentionCutoffs.From(options, Now.AddYears(1)), 1000, TestContext.Current.CancellationToken))
            .Attempts;
    }
}