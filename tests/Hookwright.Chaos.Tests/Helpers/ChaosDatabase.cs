using System.Text.Json;

using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Events;
using Hookwright.Core.Storage;
using Hookwright.Core.Subscribers;
using Hookwright.EntityFrameworkCore;
using Hookwright.EntityFrameworkCore.Stores;
using Hookwright.Signing;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hookwright.Chaos.Tests.Helpers;

internal abstract class ChaosDatabase : IAsyncDisposable
{
    private static readonly DateTimeOffset Seeded = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly PlaintextSecretProtector Protector = new();

    private DbContextOptions<HookwrightDbContext>? _options;
    private int _published;

    public bool Retries { get; set; } = true;

    public abstract IDeliveryLeaseStore LeaseStore(HookwrightDbContext context);

    public virtual Task SeverAsync(CancellationToken token)
    {
        throw new NotSupportedException("This database has no server to cut its connections from.");
    }

    public async Task CreateAsync(CancellationToken token)
    {
        await StartAsync();
        _options = Options(null);

        await using HookwrightDbContext context = Open();
        await context.Database.EnsureDeletedAsync(token);
        await context.Database.EnsureCreatedAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        for (int attempt = 0; _options is not null; attempt++)
        {
            try
            {
                await using HookwrightDbContext context = Open();
                await context.Database.EnsureDeletedAsync();

                return;
            }
            catch (IOException) when (attempt < 5)
            {
                await Task.Delay(100);
            }
        }
    }

    public DbContextOptions<HookwrightDbContext> Options(Action? retried, params IInterceptor[] interceptors)
    {
        DbContextOptionsBuilder<HookwrightDbContext> builder = new(Shipped());

        if (retried is not null)
        {
            builder.LogTo((id, _) => id == CoreEventId.ExecutionStrategyRetrying, _ => retried());
        }

        return builder.AddInterceptors(interceptors).Options;
    }

    public async Task<WebhookEndpoint> RegisterAsync(Uri url, WebhookSecret secret, PartitionMode partitions, CancellationToken token)
    {
        Subscriber subscriber = Subscriber.Create($"org_{Guid.CreateVersion7():N}", null, Seeded);
        WebhookEndpoint endpoint = WebhookEndpoint.Create(subscriber.Id, url, null, Seeded);
        endpoint.SetDeliverySettings(partitions, null, Seeded);

        await using HookwrightDbContext context = Open();
        await new EfSubscriberStore(context).AddAsync(subscriber, token);
        await new EfEndpointStore(context).AddAsync(
            EndpointRegistration.Create(
                endpoint, [EndpointSecret.Create(endpoint.Id, Protector.Protect(secret), SignatureAlgorithm.HmacSha256, Seeded)]),
            token);

        return endpoint;
    }

    public async Task PublishAsync(WebhookEndpoint endpoint, IEnumerable<Sent> events, CancellationToken token)
    {
        await using HookwrightDbContext context = Open();
        EfEventStore store = new(context);

        foreach (Sent sent in events)
        {
            DateTimeOffset at = Seeded.AddMilliseconds(Interlocked.Increment(ref _published));
            WebhookEvent published = WebhookEvent.Create(
                endpoint.SubscriberId, "order.created", JsonSerializer.Serialize(sent), at, sent.Partition);

            store.Append(EventPublication.Create(
                published, [Delivery.Create(published.Id, endpoint.Id, endpoint.PartitionFor(published), at)]));
        }

        await store.CommitAsync(token);
    }

    public async Task<IReadOnlyList<Delivery>> DeliveriesAsync(CancellationToken token)
    {
        await using HookwrightDbContext context = Open();

        return await context.Set<Delivery>().AsNoTracking().ToListAsync(token);
    }

    public async Task<int> CountUnfinishedAsync(CancellationToken token)
    {
        await using HookwrightDbContext context = Open();

        return await context.Set<Delivery>().CountAsync(
            delivery => delivery.State == DeliveryState.Pending
                || delivery.State == DeliveryState.InFlight
                || delivery.State == DeliveryState.Blocked,
            token);
    }

    public async Task<WebhookEndpoint> FindEndpointAsync(WebhookEndpointId endpointId, CancellationToken token)
    {
        await using HookwrightDbContext context = Open();

        return (await new EfEndpointStore(context).FindAsync(endpointId, token)).ShouldNotBeNull();
    }

    // The options the provider's own UseSqlite, UseNpgsql or UseSqlServer gives a host.
    protected abstract DbContextOptions<HookwrightDbContext> Shipped();

    protected virtual Task StartAsync()
    {
        return Task.CompletedTask;
    }

    private HookwrightDbContext Open()
    {
        return new HookwrightDbContext(_options ?? throw new InvalidOperationException("The database has not been created."));
    }
}