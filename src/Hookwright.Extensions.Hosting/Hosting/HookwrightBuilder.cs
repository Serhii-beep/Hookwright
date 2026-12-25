using Hookwright.Core.Endpoints;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Hookwright.Hosting;

/// <summary>
/// What <c>AddHookwright</c> returns: where a host adds the parts it supplies itself.
/// </summary>
public sealed class HookwrightBuilder
{
    internal HookwrightBuilder(IServiceCollection services)
    {
        Services = services;
    }

    /// <summary>
    /// The host's services.
    /// </summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// Has <typeparamref name="TNotifier"/> told when the engine disables an endpoint, so that the
    /// host can tell the endpoint's owner.
    /// </summary>
    /// <typeparam name="TNotifier">
    /// The host's notifier. It is made once and used for as long as the host runs, so it keeps
    /// nothing that belongs to one request.
    /// </typeparam>
    /// <returns>This builder.</returns>
    public HookwrightBuilder AddEndpointNotifier<TNotifier>()
        where TNotifier : class, IEndpointNotifier
    {
        Services.Replace(ServiceDescriptor.Singleton<IEndpointNotifier, TNotifier>());

        return this;
    }
}