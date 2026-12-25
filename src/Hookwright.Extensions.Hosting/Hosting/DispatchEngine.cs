using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Storage;
using Hookwright.Core.Transport;
using Hookwright.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hookwright.Hosting;

/// <summary>
/// The delivery engine as one instance runs it: the pipeline, and the reaper beside it.
/// </summary>
/// <remarks>
/// The two run and stop together. If either ends before the stop, because it failed, the other is
/// stopped as for a stop and the failure is handed to whoever runs the engine.
/// </remarks>
internal sealed class DispatchEngine
{
    private readonly DeliveryClaimer _claimer;
    private readonly DispatchPipeline _pipeline;
    private readonly LeaseReaper _reaper;

    private DispatchEngine(DeliveryClaimer claimer, DispatchPipeline pipeline, LeaseReaper reaper)
    {
        _claimer = claimer;
        _pipeline = pipeline;
        _reaper = reaper;
    }

    public string WorkerId => _claimer.WorkerId;

    public static DispatchEngine Create(IServiceProvider services, HookwrightOptions options)
    {
        DeliveryOptions delivery = options.Delivery;
        TimeProvider time = services.GetRequiredService<TimeProvider>();
        ILoggerFactory loggers = services.GetRequiredService<ILoggerFactory>();
        string workerId = WorkerIdentity.Create();
        SessionPerCallLeaseStore leases = new(services.GetRequiredService<IHookwrightStore>());
        EndpointCircuits circuits = new(delivery, options.Circuit);
        DeliveryClaimer claimer = new(leases, delivery, circuits, workerId, time, loggers.CreateLogger<DeliveryClaimer>());
        DeliveryWorker worker = new(
            services.GetRequiredService<IDeliveryTransport>(),
            services.GetRequiredService<IRetryPolicy>(),
            circuits,
            delivery,
            options.Retention,
            workerId,
            time,
            loggers.CreateLogger<DeliveryWorker>());
        CompletionWriter writer = new(
            leases,
            services.GetRequiredService<IEndpointNotifier>(),
            delivery,
            workerId,
            time,
            loggers.CreateLogger<CompletionWriter>());

        return new DispatchEngine(
            claimer,
            new DispatchPipeline(claimer, worker, writer, delivery),
            new LeaseReaper(leases, delivery, time, loggers.CreateLogger<LeaseReaper>()));
    }

    public void Wake()
    {
        _claimer.Wake();
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        using CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task delivering = _pipeline.RunAsync(stopping.Token);
        Task reaping = _reaper.RunAsync(stopping.Token);

        await Task.WhenAny(delivering, reaping).ConfigureAwait(false);
        await stopping.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(delivering, reaping).ConfigureAwait(false);
    }
}