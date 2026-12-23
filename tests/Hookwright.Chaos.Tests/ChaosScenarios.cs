using Hookwright.Chaos.Tests.Helpers;
using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;

namespace Hookwright.Chaos.Tests;

public abstract class ChaosScenarios : IAsyncLifetime
{
    private static readonly TimeSpan Steady = TimeSpan.FromSeconds(60);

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

    private protected abstract ChaosDatabase CreateDatabase();

    private static DeliveryOptions Delivery(TimeSpan lease, TimeSpan? poll = null)
    {
        return new DeliveryOptions
        {
            BatchSize = 20,
            MaxConcurrency = 16,
            MaxConnectionsPerEndpoint = 8,
            PollInterval = poll ?? TimeSpan.FromMilliseconds(200),
            LeaseDuration = lease,
            RequestTimeout = TimeSpan.FromSeconds(2)
        };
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
}