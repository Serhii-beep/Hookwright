using System.Diagnostics;
using System.Text;

using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Events;
using Hookwright.Core.Publishing;
using Hookwright.Core.Storage;
using Hookwright.Core.Subscribers;
using Hookwright.EntityFrameworkCore;
using Hookwright.Integration.Tests.Helpers;
using Hookwright.Signing;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Hookwright.Integration.Tests;

public abstract class IntegrationScenarios : IAsyncLifetime
{
    private const string Customer = "org_123";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private readonly DirectoryInfo _keyRing = new(Path.Combine(Path.GetTempPath(), $"hookwright-keys-{Guid.CreateVersion7():N}"));

    public async ValueTask InitializeAsync()
    {
        await PrepareAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await DropAsync();

        if (_keyRing.Exists)
        {
            _keyRing.Delete(recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task PublishAsync_GivenAnEndpoint_DeliversTheEventSignedAndRecordsIt()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using WebhookReceiver receiver = new();
        using IHost host = BuildHost();
        await host.StartAsync(token);
        WebhookSecret secret = WebhookSecret.Generate();
        string kept = await RegisterAsync(host.Services, receiver.Url, secret, token);

        Stopwatch taken = Stopwatch.StartNew();
        WebhookEvent published = await PublishAsync(host.Services, new OrderCreated(7, 42.5m), token);
        ReceivedWebhook received = await receiver.NextAsync(token);
        taken.Stop();
        Delivery delivery = await SettledAsync(token);
        await host.StopAsync(token);

        kept.ShouldNotContain(Convert.ToBase64String(secret.Key));
        received.RequestLine.ShouldBe("POST /hooks HTTP/1.1");
        received.Headers[SignedWebhookHeaders.IdHeaderName].ShouldBe(published.Id.ToString());
        received.Headers["Content-Type"].ShouldStartWith("application/json");
        Encoding.UTF8.GetString(received.Body.Span).ShouldBe(published.Payload);
        new WebhookVerifier(new HmacSha256Signer())
            .Verify(received.Headers, received.Body.Span, [secret], TimeProvider.System.GetUtcNow())
            .IsValid.ShouldBeTrue();
        delivery.State.ShouldBe(DeliveryState.Succeeded);
        delivery.AttemptCount.ShouldBe(1);
        (await AttemptsAsync(token)).ShouldHaveSingleItem().ResponseStatusCode.ShouldBe(200);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{published.Type} {published.Id} reached {receiver.Url} {taken.ElapsedMilliseconds} ms after it was published, " +
            "and its signature verified.");
    }

    protected abstract void Choose(HookwrightOptions options);

    protected abstract HookwrightDbContext Open();

    protected virtual Task PrepareAsync()
    {
        return Task.CompletedTask;
    }

    protected virtual async Task DropAsync()
    {
        await using HookwrightDbContext context = Open();
        await context.Database.EnsureDeletedAsync();
    }

    private static async Task<string> RegisterAsync(IServiceProvider services, Uri url, WebhookSecret secret, CancellationToken token)
    {
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        Subscriber subscriber = Subscriber.Create(Customer, "A customer", now);
        WebhookEndpoint endpoint = WebhookEndpoint.Create(subscriber.Id, url, null, now);
        string kept = services.GetRequiredService<ISecretProtector>().Protect(secret);

        await using IStoreSession session = services.GetRequiredService<IHookwrightStore>().OpenSession();
        await session.Subscribers.AddAsync(subscriber, token);
        await session.Endpoints.AddAsync(
            EndpointRegistration.Create(endpoint, [EndpointSecret.Create(endpoint.Id, kept, SignatureAlgorithm.HmacSha256, now)]),
            token);

        return kept;
    }

    private static async Task<WebhookEvent> PublishAsync(IServiceProvider services, OrderCreated order, CancellationToken token)
    {
        await using AsyncServiceScope scope = services.CreateAsyncScope();
        IWebhookPublisher publisher = scope.ServiceProvider.GetRequiredService<IWebhookPublisher>();

        return await publisher.PublishAsync("order.created", order, Customer, cancellationToken: token);
    }

    private IHost BuildHost()
    {
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(null);

        builder.Services.AddDataProtection().PersistKeysToFileSystem(_keyRing);
        builder.Services.AddHookwright(options =>
        {
            Choose(options);

            options.Security.RequireHttps = false;
            options.Security.AllowPrivateNetwork = true;
        });

        return builder.Build();
    }

    private async Task<Delivery> SettledAsync(CancellationToken token)
    {
        Stopwatch waited = Stopwatch.StartNew();

        while (true)
        {
            await using HookwrightDbContext context = Open();
            Delivery delivery = await context.Set<Delivery>().AsNoTracking().SingleAsync(token);

            if (delivery.IsTerminal || waited.Elapsed > Patience)
            {
                return delivery;
            }

            await Task.Delay(20, token);
        }
    }

    private async Task<List<DeliveryAttempt>> AttemptsAsync(CancellationToken token)
    {
        await using HookwrightDbContext context = Open();

        return await context.Set<DeliveryAttempt>().AsNoTracking().ToListAsync(token);
    }

    private sealed record OrderCreated(int OrderId, decimal TotalDue);
}