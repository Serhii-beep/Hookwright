using Hookwright;
using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Publishing;
using Hookwright.Core.Storage;
using Hookwright.Core.Transport;
using Hookwright.Hosting;
using Hookwright.Signing;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Adds Hookwright to a host.
/// </summary>
public static class HookwrightServiceCollectionExtensions
{
    /// <summary>
    /// Adds Hookwright: the publisher, and the dispatcher that delivers what is published, which
    /// starts and stops with the host.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="configure">
    /// Chooses the database, with <c>UseSqlite</c>, <c>UseNpgsql</c> or <c>UseSqlServer</c>, and
    /// changes whatever default the host wants changed.
    /// </param>
    /// <returns>A builder for the parts a host supplies itself.</returns>
    /// <remarks>
    /// <para>
    /// The configuration is checked as the host starts, and a host with a problem in it does not
    /// start. Anything the host registered for itself is left as it is: a transport, a retry
    /// policy, a signer, a payload serialiser, a destination policy, a clock. Such a part is asked
    /// for once and used for as long as the host runs, from several threads at once, so it is
    /// registered as a singleton and keeps nothing that belongs to one request.
    /// </para>
    /// <para>
    /// Signing secrets are stored encrypted with Data Protection, which this adds unless the host
    /// has registered an <see cref="ISecretProtector"/> of its own before the call. A secret can
    /// be read only where the key it was protected with is held, so the key ring has to outlast
    /// the process and be shared by every instance.
    /// </para>
    /// </remarks>
    public static HookwrightBuilder AddHookwright(this IServiceCollection services, Action<HookwrightOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<HookwrightOptions>().Configure(configure).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<HookwrightOptions>, HookwrightOptionsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(Store);
        services.TryAddSingleton<IWebhookSigner, HmacSha256Signer>();
        services.TryAddSingleton(RetryPolicy);
        services.TryAddSingleton<IEndpointNotifier>(NullEndpointNotifier.Instance);
        services.TryAddSingleton<IHostResolver, DnsHostResolver>();
        services.TryAddSingleton<IDestinationPolicy>(static provider => new DefaultDestinationPolicy(Configured(provider).Security));
        services.TryAddSingleton<SsrfGuard>();
        services.TryAddSingleton<IDeliveryTransport, HostedHttpTransport>();

        if (!services.Any(static service => service.ServiceType == typeof(ISecretProtector) && !service.IsKeyedService))
        {
            services.AddDataProtection();
            services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
        }

        services.TryAddSingleton<IPayloadSerializer>(static _ => new JsonPayloadSerializer());
        services.TryAddSingleton<PublishClock>();
        services.TryAddSingleton<DispatchWakeUp>();
        services.TryAddScoped<IWebhookPublisher, WebhookPublisher>();

        services.AddHostedService<StoreMigrationService>();
        services.AddHostedService<DispatcherHostedService>();

        return new HookwrightBuilder(services);
    }

    private static HookwrightOptions Configured(IServiceProvider provider)
    {
        return provider.GetRequiredService<IOptions<HookwrightOptions>>().Value;
    }

    private static IHookwrightStore Store(IServiceProvider provider)
    {
        Func<IServiceProvider, IHookwrightStore> factory = Configured(provider).Store.Factory
            ?? throw new InvalidOperationException("No store is configured.");

        return factory(provider);
    }

    private static IRetryPolicy RetryPolicy(IServiceProvider provider)
    {
        RetryOptions retry = Configured(provider).Retry;

        return new DefaultRetryPolicy(retry.Schedule, Random.Shared, retry.MaxDelay);
    }
}