using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Publishing;
using Hookwright.Core.Storage;
using Hookwright.Core.Subscribers;
using Hookwright.Core.Transport;
using Hookwright.EntityFrameworkCore.Stores;
using Hookwright.Extensions.Hosting.Tests.Dispatch.Helpers;
using Hookwright.Extensions.Hosting.Tests.Hosting.Helpers;
using Hookwright.Hosting;
using Hookwright.Signing;
using Hookwright.Sqlite;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;

namespace Hookwright.Extensions.Hosting.Tests.Hosting;

[Collection("Dispatch")]
public sealed class AddHookwrightTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task StartAsync_GivenNoStore_FailsAndSaysHowToChooseOne()
    {
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<ISecretProtector, PlaintextSecretProtector>();
        builder.Services.AddHookwright(_ => { });
        using IHost host = builder.Build();

        OptionsValidationException refused = await Should.ThrowAsync<OptionsValidationException>(
            () => host.StartAsync(TestContext.Current.CancellationToken));

        refused.Failures.ShouldHaveSingleItem().ShouldContain("UseSqlite");
    }

    [Fact]
    public async Task StartAsync_GivenALeaseNoLongerThanTheRequestTimeout_FailsBeforeTheStoreIsTouched()
    {
        RecordingStore store = new();
        using IHost host = Builder(store, options => options.Delivery.LeaseDuration = options.Delivery.RequestTimeout).Build();

        OptionsValidationException refused = await Should.ThrowAsync<OptionsValidationException>(
            () => host.StartAsync(TestContext.Current.CancellationToken));

        refused.Failures.ShouldHaveSingleItem().ShouldStartWith("Delivery: LeaseDuration");
        store.Leases.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task StartAsync_GivenSeveralProblems_NamesEachOfThem()
    {
        using IHost host = Builder(new RecordingStore(), options =>
        {
            options.Delivery.BatchSize = 0;
            options.Circuit.Cooldown = TimeSpan.Zero;
        }).Build();

        OptionsValidationException refused = await Should.ThrowAsync<OptionsValidationException>(
            () => host.StartAsync(TestContext.Current.CancellationToken));

        refused.Failures.ShouldContain(problem => problem.StartsWith("Delivery: BatchSize", StringComparison.Ordinal));
        refused.Failures.ShouldContain(problem => problem.StartsWith("Circuit: Cooldown", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartAsync_GivenAStoreStillBeingBroughtUpToDate_StartsNothingUntilItIs()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        TaskCompletionSource migrated = new();
        RecordingStore store = new() { MigrateGate = migrated.Task };
        StartProbe hosted = new();
        HostApplicationBuilder builder = Builder(store);

        builder.Services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(hosted));
        using IHost host = builder.Build();

        Task starting = host.StartAsync(token);
        await store.Migrating.WaitAsync(Patience, token);

        hosted.Started.ShouldBeFalse();
        store.Leases.Calls.ShouldBeEmpty();
        store.Leases.Reaps.ShouldBeEmpty();
        host.Services.GetFakeLogCollector().GetSnapshot()
            .ShouldContain(record => record.Message == "Bringing the store's schema up to date");

        migrated.SetResult();
        await starting;
        await store.Leases.NextClaimAsync(token);
        await host.StopAsync(token);

        hosted.Started.ShouldBeTrue();
        store.Leases.Calls[0].ShouldBe("migrate");
        store.Leases.Calls.Count(call => call == "migrate").ShouldBe(1);
    }

    [Fact]
    public async Task StartAsync_GivenAStoreThatTakesLongToBringUpToDate_SaysWhatMayBeHoldingIt()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        TaskCompletionSource migrated = new();
        RecordingStore store = new() { MigrateGate = migrated.Task };
        using IHost host = Builder(store).Build();
        SignallingTimeProvider clock = host.Services.GetRequiredService<TimeProvider>().ShouldBeOfType<SignallingTimeProvider>();

        Task starting = host.StartAsync(token);
        await store.Migrating.WaitAsync(Patience, token);
        await clock.TimerCreatedAsync(token);

        clock.Advance(TimeSpan.FromSeconds(29));
        host.Services.GetFakeLogCollector().GetSnapshot().ShouldNotContain(record => record.Level == LogLevel.Warning);

        clock.Advance(TimeSpan.FromSeconds(1));
        migrated.SetResult();
        await starting;
        await store.Leases.NextClaimAsync(token);
        await host.StopAsync(token);

        host.Services.GetFakeLogCollector().GetSnapshot()
            .Single(record => record.Level == LogLevel.Warning)
            .Message.ShouldStartWith("The store's schema is still being brought up to date after 30 s.");
    }

    [Fact]
    public async Task StartAsync_GivenMigrationsLeftToTheHost_LeavesTheSchemaAlone()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingStore store = new();
        using IHost host = Builder(store, options => options.Store.MigrateOnStartup = false).Build();

        await host.StartAsync(token);
        await store.Leases.NextClaimAsync(token);
        await host.StopAsync(token);

        store.Leases.Calls.ShouldNotContain("migrate");
    }

    [Fact]
    public async Task StartAsync_GivenDeliverySwitchedOff_ClaimsNothingAndAsksForNoPartOfTheEngine()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingStore store = new();
        int transports = 0;
        HostApplicationBuilder builder = Builder(store, options => options.Delivery.Enabled = false);
        builder.Services.AddSingleton<IDeliveryTransport>(_ =>
        {
            transports++;

            return new ScriptedTransport();
        });
        using IHost host = builder.Build();

        await host.StartAsync(token);
        await host.StopAsync(token);

        transports.ShouldBe(0);
        store.Leases.Calls.ShouldBe(["migrate"]);
        store.Leases.Reaps.ShouldBeEmpty();
        host.Services.GetFakeLogCollector().GetSnapshot()
            .ShouldContain(record => record.Level == LogLevel.Information && record.Message.StartsWith("Delivery is off", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StopAsync_GivenARunningDispatcher_HandsBackWhatItHolds()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingStore store = new();
        using IHost host = Builder(store).Build();

        await host.StartAsync(token);
        RecordingLeaseStore.ClaimCall claim = await store.Leases.NextClaimAsync(token);

        await store.Leases.NextUnblockAsync(token);
        await host.StopAsync(token);

        store.Leases.Releases.ShouldHaveSingleItem().LeaseOwner.ShouldBe(claim.LeaseOwner);
        store.Leases.Calls[^1].ShouldBe("release");
        claim.LeaseOwner.ShouldStartWith($"{Environment.MachineName}:{Environment.ProcessId}:");
    }

    [Fact]
    public async Task StopAsync_GivenARunningDispatcher_HasClosedEverySessionItOpened()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingStore store = new();
        using IHost host = Builder(store).Build();

        await host.StartAsync(token);
        await store.Leases.NextClaimAsync(token);
        await host.StopAsync(token);

        store.Opened.ShouldBeGreaterThanOrEqualTo(2);
        store.Closed.ShouldBe(store.Opened);
    }

    [Fact]
    public async Task ExecuteAsync_GivenAPartOfTheEngineThatFails_StopsTheHostAndHandsNothingBack()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RecordingStore store = new();
        InvalidOperationException failure = new("A policy of the host's own threw.");
        HostApplicationBuilder builder = Builder(store);
        builder.Services.AddSingleton<IDeliveryTransport>(new ScriptedTransport());
        builder.Services.AddSingleton<IRetryPolicy>(new ThrowingPolicy(failure));
        using IHost host = builder.Build();
        TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = host.Services.GetRequiredService<IHostApplicationLifetime>()
            .ApplicationStopping.Register(() => stopping.TrySetResult());
        store.Leases.MakeDue(1, host.Services.GetRequiredService<TimeProvider>().GetUtcNow() + TimeSpan.FromSeconds(60));

        await host.StartAsync(token);
        await stopping.Task.WaitAsync(Patience, token);
        await host.StopAsync(token);

        store.Leases.Releases.ShouldBeEmpty();
        FakeLogRecord said = host.Services.GetFakeLogCollector().GetSnapshot()
            .Single(record => record.Message.EndsWith("delivers nothing more until it is restarted", StringComparison.Ordinal));
        said.Level.ShouldBe(LogLevel.Critical);
        said.Exception.ShouldBeSameAs(failure);
    }

    [Fact]
    public async Task PublishAsync_GivenADispatcherBetweenTwoClaims_HasItClaimAtOnce()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using SqliteDispatchDatabase database = await SqliteDispatchDatabase.CreateAsync(token);
        EfStore kept = new(database.Options, static context => new SqliteDeliveryLeaseStore(context));
        Subscriber subscriber = await AddSubscriberWithAnEndpointAsync(kept, token);
        RecordingStore store = new() { Publishing = kept };
        using IHost host = Builder(store).Build();
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();

        await host.StartAsync(token);
        await store.Leases.NextClaimAsync(token);

        await scope.ServiceProvider.GetRequiredService<IWebhookPublisher>()
            .PublishAsync("order.created", new OrderCreated(7), subscriber.ExternalId, cancellationToken: token);

        await store.Leases.NextClaimAsync(token);
        await host.StopAsync(token);
    }

    [Fact]
    public void AddHookwright_Always_PassesTheContainersOwnChecks()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<ISecretProtector, PlaintextSecretProtector>();
        services.AddHookwright(options => options.Store.Factory = _ => new RecordingStore());

        using ServiceProvider provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        using IServiceScope scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IWebhookPublisher>().ShouldBeOfType<WebhookPublisher>();
        provider.GetServices<IHostedService>().Count().ShouldBe(2);
    }

    [Fact]
    public void AddHookwright_GivenNoProtectorOfTheHostsOwn_KeepsSecretsWithDataProtection()
    {
        ServiceCollection services = new();
        services.AddLogging();

        services.AddHookwright(options => options.Store.Factory = _ => new RecordingStore());

        services.ShouldContain(service => service.ServiceType == typeof(IDataProtectionProvider));
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        using ServiceProvider provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        ISecretProtector protector = provider.GetRequiredService<ISecretProtector>();
        WebhookSecret secret = WebhookSecret.Generate();
        string kept = protector.Protect(secret);

        kept.ShouldNotContain(Convert.ToBase64String(secret.Key));
        protector.Unprotect(kept).Reveal().ShouldBe(secret.Reveal());
    }

    [Fact]
    public void AddHookwright_GivenOnlyAProtectorRegisteredUnderAKey_StillAddsItsOwn()
    {
        ServiceCollection services = new();
        services.AddKeyedSingleton<ISecretProtector, PlaintextSecretProtector>("another");

        services.AddHookwright(options => options.Store.Factory = _ => new RecordingStore());

        services.ShouldContain(service => service.ServiceType == typeof(ISecretProtector)
            && service.ImplementationType == typeof(DataProtectionSecretProtector));
    }

    [Fact]
    public void AddHookwright_GivenAProtectorTheHostRegisteredFirst_LeavesDataProtectionOut()
    {
        ServiceCollection services = new();
        services.AddSingleton<ISecretProtector, PlaintextSecretProtector>();

        services.AddHookwright(options => options.Store.Factory = _ => new RecordingStore());

        services.ShouldNotContain(service => service.ServiceType == typeof(IDataProtectionProvider));
        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<ISecretProtector>().ShouldBeOfType<PlaintextSecretProtector>();
    }

    [Fact]
    public void AddHookwright_Always_GivesEachScopeAPublisherOfItsOwn()
    {
        ServiceCollection services = new();
        services.AddHookwright(options => options.Store.Factory = _ => new RecordingStore());

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope first = provider.CreateScope();
        using IServiceScope second = provider.CreateScope();
        IWebhookPublisher publisher = first.ServiceProvider.GetRequiredService<IWebhookPublisher>();

        first.ServiceProvider.GetRequiredService<IWebhookPublisher>().ShouldBeSameAs(publisher);
        second.ServiceProvider.GetRequiredService<IWebhookPublisher>().ShouldNotBeSameAs(publisher);
    }

    [Fact]
    public void AddHookwright_GivenPartsTheHostRegistered_LeavesThemAsTheyAre()
    {
        SignallingTimeProvider clock = new();
        DefaultRetryPolicy policy = new(RetrySchedule.Default, Random.Shared);
        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IRetryPolicy>(policy);

        services.AddHookwright(options => options.Store.Factory = _ => new RecordingStore());

        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<TimeProvider>().ShouldBeSameAs(clock);
        provider.GetRequiredService<IRetryPolicy>().ShouldBeSameAs(policy);
    }

    [Fact]
    public void AddHookwright_GivenNoPolicyOfTheHostsOwn_BuildsOneFromTheOptions()
    {
        ServiceCollection services = new();
        services.AddHookwright(options =>
        {
            options.Store.Factory = _ => new RecordingStore();
            options.Retry.Schedule = new RetrySchedule([TimeSpan.FromSeconds(1)], jitterFactor: 0);
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        IRetryPolicy policy = provider.GetRequiredService<IRetryPolicy>();
        DateTimeOffset now = TimeProvider.System.GetUtcNow();

        policy.Decide(AttemptOutcome.ServerError, 1, null, now).ShouldBe(new RetryDecision.Retry(now.AddSeconds(1)));
        policy.Decide(AttemptOutcome.ServerError, 2, null, now).ShouldBeOfType<RetryDecision.Exhausted>();
    }

    [Fact]
    public void AddHookwright_CalledTwice_StillRunsOneDispatcher()
    {
        ServiceCollection services = new();

        services.AddHookwright(options => options.Store.Factory = _ => new RecordingStore());
        services.AddHookwright(options => options.Delivery.BatchSize = 7);

        using ServiceProvider provider = services.BuildServiceProvider();
        services.Count(service => service.ImplementationType == typeof(DispatcherHostedService)).ShouldBe(1);
        services.Count(service => service.ImplementationType == typeof(StoreMigrationService)).ShouldBe(1);
        provider.GetRequiredService<IOptions<HookwrightOptions>>().Value.Delivery.BatchSize.ShouldBe(7);
    }

    [Fact]
    public void AddEndpointNotifier_Always_ReplacesTheNotifierThatTellsNobody()
    {
        ServiceCollection services = new();

        services
            .AddHookwright(options => options.Store.Factory = _ => new RecordingStore())
            .AddEndpointNotifier<RecordingNotifier>();

        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetServices<IEndpointNotifier>().ShouldHaveSingleItem().ShouldBeOfType<RecordingNotifier>();
    }

    private static HostApplicationBuilder Builder(RecordingStore store, Action<HookwrightOptions>? configure = null)
    {
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(null);

        builder.Logging.AddFakeLogging();
        builder.Services.AddSingleton<TimeProvider>(new SignallingTimeProvider());
        builder.Services.AddSingleton<ISecretProtector, PlaintextSecretProtector>();
        builder.Services.AddHookwright(options =>
        {
            options.Store.Factory = _ => store;
            configure?.Invoke(options);
        });

        return builder;
    }

    private static async Task<Subscriber> AddSubscriberWithAnEndpointAsync(EfStore store, CancellationToken token)
    {
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        Subscriber subscriber = Subscriber.Create("org_123", null, now);
        WebhookEndpoint endpoint = WebhookEndpoint.Create(subscriber.Id, new Uri("https://example.com/hooks"), null, now);
        EndpointSecret secret = EndpointSecret.Create(endpoint.Id, "protected-key", SignatureAlgorithm.HmacSha256, now);

        await using IStoreSession session = store.OpenSession();
        await session.Subscribers.AddAsync(subscriber, token);
        await session.Endpoints.AddAsync(EndpointRegistration.Create(endpoint, [secret]), token);

        return subscriber;
    }

    private sealed record OrderCreated(int OrderId);

    private sealed class StartProbe : IHostedService
    {
        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }
}