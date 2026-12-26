using System.Diagnostics;

using Hookwright.Chaos.Tests.Helpers;
using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Storage;

namespace Hookwright.Chaos.Tests;

public abstract class ChaosScenarios : IAsyncLifetime
{
    private static readonly TimeSpan Steady = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(4);

    private static readonly RetrySchedule Schedule = new(Enumerable.Repeat(TimeSpan.FromMilliseconds(500), 30), jitterFactor: 0);

    private static readonly CircuitOptions Circuit = new()
    {
        Cooldown = TimeSpan.FromMilliseconds(20),
        DisableAfter = TimeSpan.FromDays(1)
    };

    private static readonly Reply[] EveryHostility =
    [
        Reply.Accept,
        Reply.ServerError,
        Reply.Throttle,
        Reply.Hang,
        Reply.Drop,
        Reply.AcceptThenDrop,
        Reply.AcceptHalf,
        Reply.AcceptSlowly
    ];

    private ChaosDatabase? _created;

    private ChaosDatabase Database => _created ?? throw new InvalidOperationException("The database is created before each scenario.");

    public async ValueTask InitializeAsync()
    {
        _created = CreateDatabase();

        await _created.CreateAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_created is not null)
        {
            await _created.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Endpoint_GivenEveryHostilityOnce_TakesEveryEventInOrderAndIsNeverRetriedEarly()
    {
        const int Hostile = 24;
        const int Ordered = 8;
        const int Events = 40;

        CancellationToken token = TestContext.Current.CancellationToken;

        await using ChaosRun run = new(Database, Delivery(Steady), Circuit, Schedule);
        HostileEndpointServer endpoint = await run.ListenAsync(
            PartitionMode.ByKey,
            TimeSpan.FromMilliseconds(5),
            arrival => arrival.Seen == 1 && arrival.Index < Hostile ? EveryHostility[arrival.Index % EveryHostility.Length] : Reply.Accept,
            token);
        await run.PublishAsync(
            endpoint, Enumerable.Range(0, Events).Select(i => new Sent(i < Ordered ? $"order-{i % 2}" : null, i, string.Empty)), token);
        run.Start("web-01");

        IReadOnlyList<string> violations = await run.FinishAsync(token);
        ILookup<int, Arrival> arrivals = endpoint.Arrivals.ToLookup(arrival => arrival.Index);

        Say($"{Events} events, {Hostile} of them met with one of {EveryHostility.Length} kinds of hostility: " +
            $"{endpoint.Arrivals.Count} requests in {run.Took.TotalSeconds:F1} s.");

        violations.ShouldBeEmpty();
        ShouldHaveRunUndisturbed(run);

        for (int i = 0; i < Events; i++)
        {
            Arrival first = arrivals[i].First();

            arrivals[i].Count().ShouldBeInRange(first.Failed ? 2 : 1, first.MayBeRepeated ? 2 : 1, $"event {i}, first answered {first.Reply}");
        }
    }

    [Fact]
    public async Task Endpoint_GivenItAnswers410_IsDisabledOnceAndItsBacklogCancelledWhileAnotherIsServed()
    {
        const int Backlog = 400;
        const int Others = 40;
        const int GoneFrom = 10;

        CancellationToken token = TestContext.Current.CancellationToken;

        await using ChaosRun run = new(Database, Delivery(Steady), Circuit, Schedule);
        HostileEndpointServer gone = await run.ListenAsync(
            PartitionMode.None,
            TimeSpan.FromMilliseconds(20),
            arrival => arrival.Sequence < GoneFrom ? Reply.Accept : Reply.Gone,
            token);
        HostileEndpointServer other = await run.ListenAsync(
            PartitionMode.None, TimeSpan.FromMilliseconds(20), _ => Reply.Accept, token);
        await run.PublishAsync(gone, Enumerable.Range(0, Backlog).Select(i => new Sent(null, i, string.Empty)), token);
        await run.PublishAsync(other, Enumerable.Range(0, Others).Select(i => new Sent(null, i, string.Empty)), token);
        run.Start("web-01");

        IReadOnlyList<string> violations = await run.FinishAsync(token);
        WebhookEndpoint retired = await Database.FindEndpointAsync(run.EndpointOf(gone).Id, token);
        ILookup<DeliveryState, Delivery> toGone = (await Database.DeliveriesAsync(token))
            .Where(delivery => delivery.EndpointId == retired.Id)
            .ToLookup(delivery => delivery.State);

        Say($"The endpoint said it was gone from request {GoneFrom} on, and was sent {gone.Arrivals.Count - GoneFrom} more before " +
            $"the engine knew. {toGone[DeliveryState.Cancelled].Count()} were cancelled unsent. {run.Took.TotalSeconds:F1} s.");

        violations.ShouldBeEmpty();
        ShouldHaveRunUndisturbed(run);
        retired.Health.ShouldBe(EndpointHealth.Disabled);
        retired.DisabledReason.ShouldBe(DeliveryCompletion.GoneReason);
        run.Metrics["hookwright.endpoints.disabled"].ShouldBe(1);
        toGone[DeliveryState.Succeeded].Count().ShouldBe(GoneFrom - 1);
        toGone[DeliveryState.Failed].Count().ShouldBe(gone.Arrivals.Count - (GoneFrom - 1));
        toGone[DeliveryState.Cancelled].Count().ShouldBe(Backlog - gone.Arrivals.Count);
        gone.Arrivals.Count.ShouldBeLessThan(Backlog / 2);
        other.Arrivals.Count.ShouldBe(Others);
    }

    [Fact]
    public async Task Endpoint_GivenAHundredFailuresBeforeItRecovers_IsProbedUntilItAnswersAndThenTakesEverything()
    {
        const int Failures = 100;
        const int Events = 60;

        CancellationToken token = TestContext.Current.CancellationToken;

        await using ChaosRun run = new(Database, Delivery(Steady, poll: TimeSpan.FromMilliseconds(20)), Circuit, Schedule);
        HostileEndpointServer endpoint = await run.ListenAsync(
            PartitionMode.None,
            TimeSpan.FromMilliseconds(2),
            arrival => arrival.Sequence <= Failures ? Reply.ServerError : Reply.Accept,
            token);
        await run.PublishAsync(endpoint, Enumerable.Range(0, Events).Select(i => new Sent(null, i, string.Empty)), token);
        run.Start("web-01");

        IReadOnlyList<string> violations = await run.FinishAsync(token);
        WebhookEndpoint recovered = await Database.FindEndpointAsync(run.EndpointOf(endpoint).Id, token);

        Say($"{Failures} failures and then {Events} events delivered, in {run.Took.TotalSeconds:F1} s. The circuit opened " +
            $"{run.Metrics["hookwright.circuits.opened"]} times, failed probes included, and closed {run.Metrics["hookwright.circuits.closed"]}.");

        violations.ShouldBeEmpty();
        ShouldHaveRunUndisturbed(run);
        endpoint.Arrivals.Count.ShouldBe(Failures + Events);
        run.Metrics["hookwright.circuits.opened"].ShouldBeGreaterThanOrEqualTo(1);
        run.Metrics["hookwright.circuits.closed"].ShouldBe(1);
        recovered.Health.ShouldBe(EndpointHealth.Healthy);
        recovered.ConsecutiveFailures.ShouldBe(0);
        recovered.FailingSince.ShouldBeNull();
    }

    [Fact]
    public async Task Endpoint_GivenABurstOfAThousandWhileItIsSlow_TakesEachOnceWithinItsShareAndTheHeapStaysFlat()
    {
        const int Burst = 1_000;
        const int Padding = 16 * 1024;

        CancellationToken token = TestContext.Current.CancellationToken;
        DeliveryOptions delivery = Delivery(Steady);
        string padding = new('x', Padding);

        await using ChaosRun run = new(Database, delivery, Circuit, Schedule);
        HostileEndpointServer endpoint = await run.ListenAsync(
            PartitionMode.None, TimeSpan.FromMilliseconds(20), _ => Reply.Accept, token);
        run.Start("web-01");

        foreach (int[] chunk in Enumerable.Range(0, Burst).Chunk(100))
        {
            await run.PublishAsync(endpoint, chunk.Select(i => new Sent(null, i, padding)), token);
        }

        IReadOnlyList<string> violations = await run.FinishAsync(token);
        int mostAtOnce = Invariants.MostAtOnce(endpoint.Arrivals);

        Say($"{Burst} events of {Padding >> 10} KB to an endpoint that takes 20 ms: {run.Took.TotalSeconds:F1} s, {mostAtOnce} at once " +
            $"at most, the heap up {run.HeapGrowth >> 20} MB at its peak.");

        violations.ShouldBeEmpty();
        ShouldHaveRunUndisturbed(run);
        endpoint.Arrivals.Select(arrival => arrival.Index).Order().ShouldBe(Enumerable.Range(0, Burst));
        mostAtOnce.ShouldBeLessThanOrEqualTo(delivery.MaxConnectionsPerEndpoint);
        run.Metrics["hookwright.deliveries.stale"].ShouldBe(0);
    }

    [Fact]
    public async Task Instance_GivenItIsKilledWithWorkInHand_LosesNothingAndTheOthersKeepEveryPartitionInOrder()
    {
        const int Events = 160;
        const int Partitions = 4;

        CancellationToken token = TestContext.Current.CancellationToken;

        await using ChaosRun run = new(Database, Delivery(Short), Circuit, Schedule);
        HostileEndpointServer endpoint = await run.ListenAsync(
            PartitionMode.ByKey, TimeSpan.FromMilliseconds(40), _ => Reply.Accept, token);
        await run.PublishAsync(endpoint, Enumerable.Range(0, Events).Select(i => Keyed(i, Partitions)), token);
        ChaosInstance doomed = run.Start("web-01");

        await run.UntilAsync(() => HoldsWorkAsync(doomed, token), "the doomed instance to hold work", token);
        run.Start("web-02");
        run.Start("web-03");
        doomed.Kill();

        IReadOnlyList<string> violations = await run.FinishAsync(token);

        Say($"One of three instances was killed with work in hand: {endpoint.Arrivals.Count} requests for {Events} events in " +
            $"{run.Took.TotalSeconds:F1} s, {run.Metrics["hookwright.leases.reclaimed"]} leases lapsed and were returned.");

        violations.ShouldBeEmpty();
        run.StoreFailures.ShouldBeEmpty();
        run.Metrics["hookwright.leases.reclaimed"].ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task Instance_GivenItDiesBetweenWritingAResultAndReturningTheNextDelivery_LeavesAPartitionTheSweepRecovers()
    {
        const int Events = 40;

        CancellationToken token = TestContext.Current.CancellationToken;

        await using ChaosRun run = new(Database, Delivery(Short), Circuit, Schedule);
        HostileEndpointServer endpoint = await run.ListenAsync(
            PartitionMode.ByEndpoint, TimeSpan.FromMilliseconds(10), _ => Reply.Accept, token);
        await run.PublishAsync(endpoint, Enumerable.Range(0, Events).Select(i => new Sent(null, i, string.Empty)), token);
        run.Start("web-01");
        run.Start("web-02");

        await run.UntilAsync(() => Task.FromResult(endpoint.Arrivals.Count >= 5), "the partition to be under way", token);
        run.KillWhoeverCommitsNext();

        IReadOnlyList<string> violations = await run.FinishAsync(token);

        Say($"An instance died as its results landed: {endpoint.Arrivals.Count} requests for {Events} events in {run.Took.TotalSeconds:F1} s, " +
            $"{run.Metrics["hookwright.deliveries.stranded"]} found stranded by the sweep.");

        violations.ShouldBeEmpty();
        run.Killed.ShouldBe(1);
        run.Metrics["hookwright.deliveries.stranded"].ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task Database_GivenResultsCutOffBeforeTheirCommit_SendsThoseDeliveriesAgainAndLosesNone()
    {
        const int Events = 120;
        const int Partitions = 3;
        const int Cut = 2;

        CancellationToken token = TestContext.Current.CancellationToken;

        await using ChaosRun run = new(Database, Delivery(Short), Circuit, Schedule);
        HostileEndpointServer endpoint = await run.ListenAsync(
            PartitionMode.ByKey, TimeSpan.FromMilliseconds(10), _ => Reply.Accept, token);
        await run.PublishAsync(endpoint, Enumerable.Range(0, Events).Select(i => Keyed(i, Partitions)), token);
        ChaosInstance instance = run.Start("web-01");

        await run.UntilAsync(() => Task.FromResult(endpoint.Arrivals.Count >= 10), "results to be flowing", token);
        instance.Commits.LoseNext(Cut);

        IReadOnlyList<string> violations = await run.FinishAsync(token);
        long lost = run.Metrics["hookwright.completions.lost"];
        int accepted = instance.AcceptedThenLost;

        Say($"{Cut} batches of results were cut off before their commit: {lost} results lost, {accepted} of them for requests " +
                    $"the endpoint had accepted, {run.Metrics["hookwright.leases.reclaimed"]} leases lapsed, {endpoint.Arrivals.Count} requests " +
                    $"for {Events} events in {run.Took.TotalSeconds:F1} s.");

        violations.ShouldBeEmpty();
        instance.Commits.Lost.ShouldBe(Cut);
        run.StoreFailures.Count.ShouldBe(Cut);
        lost.ShouldBeGreaterThan(0);
        endpoint.Arrivals.Count.ShouldBeGreaterThanOrEqualTo(Events + accepted);
    }

    [Fact]
    public async Task Instances_GivenOneWhoseClockRunsAhead_LoseNothingAndKeepEveryPartitionInOrder()
    {
        const int Events = 160;
        const int Partitions = 4;

        CancellationToken token = TestContext.Current.CancellationToken;

        await using ChaosRun run = new(Database, Delivery(Short), Circuit, Schedule);
        HostileEndpointServer endpoint = await run.ListenAsync(
            PartitionMode.ByKey, TimeSpan.FromMilliseconds(40), _ => Reply.Accept, token);
        await run.PublishAsync(endpoint, Enumerable.Range(0, Events).Select(i => Keyed(i, Partitions)), token);
        ChaosInstance punctual = run.Start("web-01");

        await run.UntilAsync(() => HoldsWorkAsync(punctual, token), "the punctual instance to hold work", token);
        run.Start("web-02", ahead: TimeSpan.FromSeconds(30));

        IReadOnlyList<string> violations = await run.FinishAsync(token);

        Say($"One of two instances ran 30 s ahead: {endpoint.Arrivals.Count} requests for {Events} events in {run.Took.TotalSeconds:F1} s, " +
            $"{run.Metrics["hookwright.leases.reclaimed"]} leases taken back early, {run.Metrics["hookwright.completions.late"]} results late.");

        violations.ShouldBeEmpty();
        run.StoreFailures.ShouldBeEmpty();
        run.Metrics["hookwright.leases.reclaimed"].ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task Pool_GivenHangingEndpointsThatFillIt_ChargesNoAttemptToADeliveryItNeverSent()
    {
        const int Hanging = 3;
        const int Each = 4;
        const int Healthy = 24;

        CancellationToken token = TestContext.Current.CancellationToken;

        await using ChaosRun run = new(Database, Delivery(Short, concurrency: 4), Circuit, Schedule);

        for (int i = 0; i < Hanging; i++)
        {
            HostileEndpointServer hanging = await run.ListenAsync(
                PartitionMode.None, TimeSpan.Zero, arrival => arrival.Seen == 1 ? Reply.Hang : Reply.Accept, token);
            await run.PublishAsync(hanging, Enumerable.Range(0, Each).Select(index => new Sent(null, index, string.Empty)), token);
        }

        HostileEndpointServer healthy = await run.ListenAsync(
            PartitionMode.None, TimeSpan.FromMilliseconds(5), _ => Reply.Accept, token);
        await run.PublishAsync(healthy, Enumerable.Range(0, Healthy).Select(index => new Sent(null, index, string.Empty)), token);
        run.Start("web-01");

        IReadOnlyList<string> violations = await run.FinishAsync(token);
        Delivery[] toHealthy =
        [
            .. (await Database.DeliveriesAsync(token)).Where(delivery => delivery.EndpointId == run.EndpointOf(healthy).Id)
        ];

        Say($"{Hanging} endpoints hung on {Each} requests each and filled a pool of 4 for {run.Took.TotalSeconds:F1} s. " +
            $"{run.Metrics["hookwright.deliveries.stale"]} deliveries were handed back unsent, {run.Metrics["hookwright.leases.reclaimed"]} leases lapsed, " +
            $"and the healthy endpoint's {Healthy} deliveries were charged {toHealthy.Sum(delivery => delivery.AttemptCount)} attempts.");

        violations.ShouldBeEmpty();
        run.StoreFailures.ShouldBeEmpty();
        run.Metrics["hookwright.deliveries.stale"].ShouldBeGreaterThan(0);
        healthy.Arrivals.Count.ShouldBe(Healthy);
        toHealthy.ShouldAllBe(delivery => delivery.AttemptCount == 1);
    }

    private protected async Task SurvivesSeveredSessionsAsync(bool retries)
    {
        const int Events = 200;
        const int Partitions = 4;
        const int Cuts = 10;

        CancellationToken token = TestContext.Current.CancellationToken;
        Database.Retries = retries;

        await using ChaosRun run = new(Database, Delivery(Short), Circuit, Schedule);
        HostileEndpointServer endpoint = await run.ListenAsync(
            PartitionMode.ByKey, TimeSpan.FromMilliseconds(20), _ => Reply.Accept, token);
        await run.PublishAsync(endpoint, Enumerable.Range(0, Events).Select(i => Keyed(i, Partitions)), token);
        run.Start("web-01");
        run.Start("web-02");

        Stopwatch cutting = Stopwatch.StartNew();
        int cuts = 0;

        // The cutting ends before any lease can lapse. A reaper that lost its answer to a cut would
        // have returned deliveries that nobody counted.
        while (cutting.Elapsed < Short / 2 && (cuts < Cuts || (retries ? run.Retries : run.StoreFailures.Count) == 0))
        {
            await Task.Delay(100, token);
            await Database.SeverAsync(token);
            cuts++;
        }

        cutting.Stop();

        IReadOnlyList<string> violations = await run.FinishAsync(token);
        IEnumerable<string> failures = run.StoreFailures
            .GroupBy(failure => failure.GetType().Name)
            .Select(group => $"{group.Count()} {group.Key}");

        Say($"Every session was cut {cuts} times in {cutting.Elapsed.TotalSeconds:F1} s. The store tried {run.Retries} calls again, " +
            $"and {run.StoreFailures.Count} failed all the same ({string.Join(", ", failures)}): " +
            $"{run.Metrics["hookwright.completions.lost"]} results lost, {run.Metrics["hookwright.leases.reclaimed"]} leases lapsed, " +
            $"{endpoint.Arrivals.Count} requests for {Events} events in {run.Took.TotalSeconds:F1} s.");

        violations.ShouldBeEmpty();

        if (retries)
        {
            run.Retries.ShouldBeGreaterThan(0);
        }
        else
        {
            run.Retries.ShouldBe(0);
            run.StoreFailures.ShouldNotBeEmpty();
        }
    }

    private protected abstract ChaosDatabase CreateDatabase();

    private static DeliveryOptions Delivery(TimeSpan lease, TimeSpan? poll = null, int concurrency = 16)
    {
        return new DeliveryOptions
        {
            BatchSize = 20,
            MaxConcurrency = concurrency,
            MaxConnectionsPerEndpoint = Math.Min(concurrency, 8),
            PollInterval = poll ?? TimeSpan.FromMilliseconds(200),
            LeaseDuration = lease,
            RequestTimeout = TimeSpan.FromSeconds(2)
        };
    }

    private static Sent Keyed(int index, int partitions)
    {
        return new Sent(index % 2 == 0 ? $"order-{index / 2 % partitions}" : null, index, string.Empty);
    }

    private static void ShouldHaveRunUndisturbed(ChaosRun run)
    {
        run.StoreFailures.ShouldBeEmpty();
        run.Metrics["hookwright.leases.reclaimed"].ShouldBe(0);
        run.Metrics["hookwright.completions.lost"].ShouldBe(0);
        run.Metrics["hookwright.completions.late"].ShouldBe(0);
    }

    private static void Say(string what)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(what);
    }

    private async Task<bool> HoldsWorkAsync(ChaosInstance instance, CancellationToken token)
    {
        IReadOnlyList<Delivery> deliveries = await Database.DeliveriesAsync(token);

        return deliveries.Count(delivery => delivery.LeaseOwner == instance.WorkerId) >= 4;
    }
}