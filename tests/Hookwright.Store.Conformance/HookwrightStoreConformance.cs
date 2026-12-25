using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Events;
using Hookwright.Core.Storage;
using Hookwright.Core.Subscribers;
using Hookwright.Signing;

namespace Hookwright.Store.Conformance;

public abstract class HookwrightStoreConformance : IAsyncLifetime
{
    private const string Worker = "web-01:4242:a1b2c3";

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    private readonly HookwrightOptions _options = new();

    public async ValueTask InitializeAsync()
    {
        await ChooseAsync(_options);
    }

    public async ValueTask DisposeAsync()
    {
        await DropAsync();

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task MigrateAsync_GivenNoDatabase_MakesOneThatEveryStoreCanUse()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        IHookwrightStore store = Store();

        await store.MigrateAsync(token);

        WebhookEndpoint endpoint = await RegisterAsync(store, token);
        await PublishAsync(store, endpoint, token);

        await using IStoreSession session = store.OpenSession();
        ClaimedDelivery claimed = (await session.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldHaveSingleItem();
        PruneResult pruned = await session.Retention.PruneAsync(RetentionCutoffs.From(_options.Retention, Now), 10, token);

        claimed.EndpointId.ShouldBe(endpoint.Id);
        pruned.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public async Task MigrateAsync_GivenADatabaseThatIsUpToDate_ChangesNothing()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        IHookwrightStore store = Store();
        await store.MigrateAsync(token);
        WebhookEndpoint endpoint = await RegisterAsync(store, token);

        await store.MigrateAsync(token);

        await using IStoreSession session = store.OpenSession();
        (await session.Endpoints.FindAsync(endpoint.Id, token)).ShouldNotBeNull();
    }

    [Fact]
    public async Task OpenSession_GivenTwoSessions_KeepsWhatOneStagesFromTheOther()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        IHookwrightStore store = Store();
        await store.MigrateAsync(token);
        WebhookEndpoint endpoint = await RegisterAsync(store, token);

        await using IStoreSession staging = store.OpenSession();
        await using IStoreSession other = store.OpenSession();
        Stage(staging, endpoint);
        await other.Events.CommitAsync(token);

        (await other.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldBeEmpty();

        await staging.Events.CommitAsync(token);

        (await other.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token)).ShouldHaveSingleItem();
    }

    // Points the options at a database that does not exist yet, with the provider's own method.
    protected abstract Task ChooseAsync(HookwrightOptions options);

    protected abstract Task DropAsync();

    private static async Task<WebhookEndpoint> RegisterAsync(IHookwrightStore store, CancellationToken token)
    {
        await using IStoreSession session = store.OpenSession();
        Subscriber subscriber = Subscriber.Create($"org_{Guid.CreateVersion7():N}", null, Now);
        WebhookEndpoint endpoint = WebhookEndpoint.Create(subscriber.Id, new Uri("https://example.com/"), null, Now);

        await session.Subscribers.AddAsync(subscriber, token);
        await session.Endpoints.AddAsync(
            EndpointRegistration.Create(
                endpoint,
                [EndpointSecret.Create(endpoint.Id, "protected-key", SignatureAlgorithm.HmacSha256, Now)]),
            token);

        return endpoint;
    }

    private static async Task PublishAsync(IHookwrightStore store, WebhookEndpoint endpoint, CancellationToken token)
    {
        await using IStoreSession session = store.OpenSession();
        Stage(session, endpoint);

        await session.Events.CommitAsync(token);
    }

    private static void Stage(IStoreSession session, WebhookEndpoint endpoint)
    {
        WebhookEvent published = WebhookEvent.Create(endpoint.SubscriberId, "order.created", "{}", Now);

        session.Events.Append(EventPublication.Create(published, [Delivery.Create(published.Id, endpoint.Id, null, Now)]));
    }

    private IHookwrightStore Store()
    {
        _options.Validate().ShouldBeEmpty();

        return _options.Store.Factory.ShouldNotBeNull()(new NoServices());
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            return null;
        }
    }
}