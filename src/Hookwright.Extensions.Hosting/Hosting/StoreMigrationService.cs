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
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(30);

    private readonly IHookwrightStore _store;
    private readonly StoreOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<StoreMigrationService> _logger;

    public StoreMigrationService(
        IHookwrightStore store,
        IOptions<HookwrightOptions> options,
        TimeProvider timeProvider,
        ILogger<StoreMigrationService> logger)
    {
        _store = store;
        _options = options.Value.Store;
        _time = timeProvider;
        _logger = logger;
    }

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        if (!_options.MigrateOnStartup)
        {
            return;
        }

        HostingLog.Migrating(_logger);

        using CancellationTokenSource watching = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task migrating = _store.MigrateAsync(cancellationToken);
        Task slow = Task.Delay(Slow, _time, watching.Token);

        if (await Task.WhenAny(migrating, slow).ConfigureAwait(false) == slow && !cancellationToken.IsCancellationRequested)
        {
            HostingLog.StillMigrating(_logger, Slow.TotalSeconds);
        }

        await watching.CancelAsync().ConfigureAwait(false);
        await migrating.ConfigureAwait(false);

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