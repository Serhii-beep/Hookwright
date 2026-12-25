using System.Text.Json;

using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Events;
using Hookwright.Core.Publishing;
using Hookwright.Core.Storage;
using Hookwright.Core.Subscribers;
using Hookwright.EntityFrameworkCore;
using Hookwright.EntityFrameworkCore.Stores;
using Hookwright.Extensions.Hosting.Tests.Dispatch.Helpers;
using Hookwright.Signing;
using Hookwright.Sqlite;

using Microsoft.EntityFrameworkCore;

namespace Hookwright.Extensions.Hosting.Tests.Publishing;

public sealed class WebhookPublisherTests
{
    private const string Customer = "org_123";

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PublishAsync_GivenTwoEndpoints_QueuesADeliveryForEach()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        Subscriber subscriber = await AddSubscriberAsync(store, token);
        WebhookEndpoint first = await AddEndpointAsync(store, subscriber, token);
        WebhookEndpoint second = await AddEndpointAsync(store, subscriber, token);

        WebhookEvent published = await Publisher(store).PublishAsync(
            "order.created", new OrderCreated(7, 42.5m), Customer, cancellationToken: token);

        List<Delivery> deliveries = await DeliveriesAsync(database, token);
        published.SubscriberId.ShouldBe(subscriber.Id);
        deliveries.Select(delivery => delivery.EndpointId).ShouldBe([first.Id, second.Id], ignoreOrder: true);
        deliveries.ShouldAllBe(delivery => delivery.EventId == published.Id
            && delivery.State == DeliveryState.Pending
            && delivery.NextAttemptAt == published.CreatedAt);
    }

    [Fact]
    public async Task PublishAsync_Always_StoresTheBodyAConsumerReceives()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        await AddSubscriberAsync(store, token);

        WebhookEvent published = await Publisher(store).PublishAsync(
            " order.created ", new OrderCreated(7, 42.5m), Customer, cancellationToken: token);

        using JsonDocument body = JsonDocument.Parse(published.Payload);
        body.RootElement.EnumerateObject().Select(property => property.Name).ShouldBe(["type", "timestamp", "data"]);
        body.RootElement.GetProperty("type").GetString().ShouldBe("order.created");
        body.RootElement.GetProperty("timestamp").GetDateTimeOffset().ShouldBe(published.CreatedAt);
        body.RootElement.GetProperty("data").GetRawText().ShouldBe("""{"order_id":7,"total_due":42.5}""");
        (await EventsAsync(database, token)).ShouldHaveSingleItem().Payload.ShouldBe(published.Payload);
    }

    [Fact]
    public async Task PublishAsync_GivenADisabledEndpoint_PassesOverIt()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        Subscriber subscriber = await AddSubscriberAsync(store, token);
        WebhookEndpoint enabled = await AddEndpointAsync(store, subscriber, token);
        await AddEndpointAsync(store, subscriber, token, endpoint => endpoint.Disable("Switched off by its owner.", Now));

        await Publisher(store).PublishAsync("order.created", new OrderCreated(7, 42.5m), Customer, cancellationToken: token);

        (await DeliveriesAsync(database, token)).ShouldHaveSingleItem().EndpointId.ShouldBe(enabled.Id);
    }

    [Fact]
    public async Task PublishAsync_GivenAnEndpointThatAsksForOtherTypes_PassesOverIt()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        Subscriber subscriber = await AddSubscriberAsync(store, token);
        WebhookEndpoint asking = await AddEndpointAsync(store, subscriber, token, endpoint => endpoint.SetEventTypeFilter(["order.*"], Now));
        await AddEndpointAsync(store, subscriber, token, endpoint => endpoint.SetEventTypeFilter(["user.*"], Now));

        await Publisher(store).PublishAsync("order.created", new OrderCreated(7, 42.5m), Customer, cancellationToken: token);

        (await DeliveriesAsync(database, token)).ShouldHaveSingleItem().EndpointId.ShouldBe(asking.Id);
    }

    [Fact]
    public async Task PublishAsync_GivenADisabledSubscriber_RecordsTheEventAndQueuesNothing()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        Subscriber subscriber = await AddSubscriberAsync(store, token, enabled: false);
        await AddEndpointAsync(store, subscriber, token);
        DispatchWakeUp wakeUp = new();
        int woken = 0;
        wakeUp.Woken += (_, _) => woken++;

        WebhookEvent published = await Publisher(store, wakeUp).PublishAsync(
            "order.created", new OrderCreated(7, 42.5m), Customer, cancellationToken: token);

        (await EventsAsync(database, token)).ShouldHaveSingleItem().Id.ShouldBe(published.Id);
        (await DeliveriesAsync(database, token)).ShouldBeEmpty();
        woken.ShouldBe(0);
    }

    [Fact]
    public async Task PublishAsync_GivenAnUnknownSubscriber_ThrowsAndRecordsNothing()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        await AddSubscriberAsync(store, token);

        UnknownSubscriberException unknown = await Should.ThrowAsync<UnknownSubscriberException>(
            () => Publisher(store).PublishAsync("order.created", new OrderCreated(7, 42.5m), "org_124", cancellationToken: token));

        unknown.Message.ShouldContain("org_124");
        (await EventsAsync(database, token)).ShouldBeEmpty();
    }

    [Fact]
    public async Task PublishAsync_GivenATypeThatIsNotAName_ThrowsAndRecordsNothing()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        await AddSubscriberAsync(store, token);

        await Should.ThrowAsync<ArgumentException>(
            () => Publisher(store).PublishAsync("order created", new OrderCreated(7, 42.5m), Customer, cancellationToken: token));

        (await EventsAsync(database, token)).ShouldBeEmpty();
    }

    [Fact]
    public async Task PublishAsync_GivenAPartitionKey_GivesEachDeliveryThePartitionItsEndpointKeeps()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        Subscriber subscriber = await AddSubscriberAsync(store, token);
        WebhookEndpoint unordered = await AddEndpointAsync(store, subscriber, token);
        WebhookEndpoint byKey = await AddEndpointAsync(
            store, subscriber, token, endpoint => endpoint.SetDeliverySettings(PartitionMode.ByKey, null, Now));
        WebhookEndpoint whole = await AddEndpointAsync(
            store, subscriber, token, endpoint => endpoint.SetDeliverySettings(PartitionMode.ByEndpoint, null, Now));

        WebhookEvent published = await Publisher(store).PublishAsync(
            "order.created", new OrderCreated(7, 42.5m), Customer, partitionKey: "order-7", cancellationToken: token);

        Dictionary<WebhookEndpointId, string?> partitions = (await DeliveriesAsync(database, token))
            .ToDictionary(delivery => delivery.EndpointId, delivery => delivery.PartitionKey);
        published.PartitionKey.ShouldBe("order-7");
        partitions[unordered.Id].ShouldBeNull();
        partitions[byKey.Id].ShouldBe("order-7");
        partitions[whole.Id].ShouldBe(WebhookEndpoint.SinglePartition);
    }

    [Fact]
    public async Task PublishAsync_GivenHeaders_KeepsThemOnTheEvent()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        await AddSubscriberAsync(store, token);

        await Publisher(store).PublishAsync(
            "order.created",
            new OrderCreated(7, 42.5m),
            Customer,
            headers: new Dictionary<string, string> { ["x-shop"] = "north" },
            cancellationToken: token);

        (await EventsAsync(database, token)).ShouldHaveSingleItem().Headers["x-shop"].ShouldBe("north");
    }

    [Fact]
    public async Task PublishAsync_GivenDeliveries_WakesTheDispatcherOnceTheyAreCommitted()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        Subscriber subscriber = await AddSubscriberAsync(store, token);
        await AddEndpointAsync(store, subscriber, token);
        DispatchWakeUp wakeUp = new();
        List<Task<int>> queuedWhenWoken = [];
        wakeUp.Woken += (_, _) => queuedWhenWoken.Add(database.CountAsync(DeliveryState.Pending, token));

        await Publisher(store, wakeUp).PublishAsync("order.created", new OrderCreated(7, 42.5m), Customer, cancellationToken: token);

        (await queuedWhenWoken.ShouldHaveSingleItem()).ShouldBe(1);
    }

    [Fact]
    public async Task PublishAsync_GivenTwoEventsInOneInstant_StampsTheSecondLater()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        Subscriber subscriber = await AddSubscriberAsync(store, token);
        await AddEndpointAsync(store, subscriber, token);
        WebhookPublisher publisher = Publisher(store, time: new SetClock());

        WebhookEvent first = await publisher.PublishAsync("order.created", new OrderCreated(7, 42.5m), Customer, cancellationToken: token);
        WebhookEvent second = await publisher.PublishAsync("order.created", new OrderCreated(8, 10m), Customer, cancellationToken: token);

        first.CreatedAt.ShouldBe(Now);
        second.CreatedAt.ShouldBe(Now.AddMicroseconds(1));
        (await DeliveriesAsync(database, token)).Select(delivery => delivery.CreatedAt)
            .ShouldBe([first.CreatedAt, second.CreatedAt], ignoreOrder: true);
    }

    [Fact]
    public async Task PublishAsync_GivenAClockSetBack_KeepsTheOrderAndIsDueByTheClock()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore store = Store(database);
        Subscriber subscriber = await AddSubscriberAsync(store, token);
        await AddEndpointAsync(store, subscriber, token);
        SetClock time = new() { Now = Now.AddHours(1) };
        WebhookPublisher publisher = Publisher(store, time: time);
        WebhookEvent before = await publisher.PublishAsync("order.created", new OrderCreated(7, 42.5m), Customer, cancellationToken: token);

        time.Now = Now;
        WebhookEvent after = await publisher.PublishAsync("order.created", new OrderCreated(8, 10m), Customer, cancellationToken: token);

        Delivery delivery = (await DeliveriesAsync(database, token)).Single(delivery => delivery.EventId == after.Id);
        after.CreatedAt.ShouldBe(before.CreatedAt.AddMicroseconds(1));
        delivery.CreatedAt.ShouldBe(after.CreatedAt);
        delivery.NextAttemptAt.ShouldBe(Now);
    }

    private static EfStore Store(SqliteDispatchDatabase database)
    {
        return new EfStore(database.Options, static context => new SqliteDeliveryLeaseStore(context));
    }

    private static WebhookPublisher Publisher(EfStore store, DispatchWakeUp? wakeUp = null, TimeProvider? time = null)
    {
        return new WebhookPublisher(
            store, new JsonPayloadSerializer(), new PublishClock(), wakeUp ?? new DispatchWakeUp(), time ?? TimeProvider.System);
    }

    private static async Task<Subscriber> AddSubscriberAsync(EfStore store, CancellationToken token, bool enabled = true)
    {
        Subscriber subscriber = Subscriber.Create(Customer, null, Now);

        if (!enabled)
        {
            subscriber.Disable(Now);
        }

        await using IStoreSession session = store.OpenSession();
        await session.Subscribers.AddAsync(subscriber, token);

        return subscriber;
    }

    private static async Task<WebhookEndpoint> AddEndpointAsync(
        EfStore store,
        Subscriber subscriber,
        CancellationToken token,
        Action<WebhookEndpoint>? configure = null)
    {
        WebhookEndpoint endpoint = WebhookEndpoint.Create(subscriber.Id, new Uri("https://example.com/hooks"), null, Now);
        configure?.Invoke(endpoint);

        await using IStoreSession session = store.OpenSession();
        await session.Endpoints.AddAsync(
            EndpointRegistration.Create(
                endpoint, [EndpointSecret.Create(endpoint.Id, "protected-key", SignatureAlgorithm.HmacSha256, Now)]),
            token);

        return endpoint;
    }

    private static async Task<List<Delivery>> DeliveriesAsync(SqliteDispatchDatabase database, CancellationToken token)
    {
        await using HookwrightDbContext context = database.CreateContext();

        return await context.Set<Delivery>().AsNoTracking().ToListAsync(token);
    }

    private static async Task<List<WebhookEvent>> EventsAsync(SqliteDispatchDatabase database, CancellationToken token)
    {
        await using HookwrightDbContext context = database.CreateContext();

        return await context.Set<WebhookEvent>().AsNoTracking().ToListAsync(token);
    }

    private sealed record OrderCreated(int OrderId, decimal TotalDue);

    private sealed class SetClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = WebhookPublisherTests.Now;

        public override DateTimeOffset GetUtcNow()
        {
            return Now;
        }
    }
}