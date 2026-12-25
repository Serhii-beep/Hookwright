using Hookwright.Core.Configuration;
using Hookwright.Core.Storage;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hookwright.Hosting;

/// <summary>
/// Brings the store's schema up to date as the host starts, unless the host has said it does
/// that itself.
/// </summary>
/// <remarks>
/// It is done in the step before any hosted service starts, the host's own included, so that
/// nothing that starts with the host finds a schema half applied, in whatever order the services
/// were registered and whether or not the host starts them at the same time.
/// </remarks>
internal sealed class StoreMigrationService : IHostedLifecycleService
{
    private readonly IHookwrightStore _store;
    private readonly StoreOptions _options;
    private readonly ILogger<StoreMigrationService> _logger;

    public StoreMigrationService(
        IHookwrightStore store,
        IOptions<HookwrightOptions> options,
        ILogger<StoreMigrationService> logger)
    {
        _store = store;
        _options = options.Value.Store;
        _logger = logger;
    }

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        if (!_options.MigrateOnStartup)
        {
            return;
        }

        HostingLog.Migrating(_logger);
        await _store.MigrateAsync(cancellationToken).ConfigureAwait(false);
        HostingLog.Migrated(_logger);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}