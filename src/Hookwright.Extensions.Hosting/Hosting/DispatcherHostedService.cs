using Hookwright.Core.Configuration;
using Hookwright.Core.Publishing;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hookwright.Hosting;

/// <summary>
/// Runs the delivery engine for as long as the host runs.
/// </summary>
/// <remarks>
/// When the host stops, the engine stops in its own order: no more claims, the attempts in flight
/// finish and their results are written, and what was claimed and never started is handed back.
/// An engine that fails is not restarted: the failure is handed to the host, which decides what a
/// background service that fails means. An instance whose options say it does not deliver has no
/// engine, and asks the host for none of its parts.
/// </remarks>
internal sealed class DispatcherHostedService : BackgroundService
{
    private readonly DispatchEngine? _engine;
    private readonly DispatchWakeUp _wakeUp;
    private readonly ILogger<DispatcherHostedService> _logger;

    public DispatcherHostedService(
        IServiceProvider services,
        IOptions<HookwrightOptions> options,
        DispatchWakeUp wakeUp,
        ILogger<DispatcherHostedService> logger)
    {
        HookwrightOptions configured = options.Value;

        _engine = configured.Delivery.Enabled ? DispatchEngine.Create(services, configured) : null;
        _wakeUp = wakeUp;
        _logger = logger;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (_engine is null)
        {
            HostingLog.DeliveryDisabled(_logger);

            return Task.CompletedTask;
        }

        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DispatchEngine? engine = _engine;

        if (engine is null)
        {
            return;
        }

        void Wake(object? sender, EventArgs e)
        {
            engine.Wake();
        }

        _wakeUp.Woken += Wake;
        HostingLog.Delivering(_logger, engine.WorkerId);

        try
        {
            await engine.RunAsync(stoppingToken).ConfigureAwait(false);
            HostingLog.Stopped(_logger, engine.WorkerId);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            HostingLog.Failed(_logger, exception, engine.WorkerId);

            throw;
        }
        finally
        {
            _wakeUp.Woken -= Wake;
        }
    }
}