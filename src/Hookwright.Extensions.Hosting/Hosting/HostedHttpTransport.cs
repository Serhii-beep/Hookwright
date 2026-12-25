using Hookwright.Core.Configuration;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Storage;
using Hookwright.Core.Transport;
using Hookwright.Signing;

using Microsoft.Extensions.Options;

namespace Hookwright.Hosting;

/// <summary>
/// The HTTP transport as a host runs it: one guarded handler for the life of the host,
/// disposed with it.
/// </summary>
internal sealed class HostedHttpTransport : IDeliveryTransport, IDisposable
{
    private readonly SocketsHttpHandler _handler;
    private readonly HttpDeliveryTransport _transport;

    public HostedHttpTransport(
        SsrfGuard guard,
        IWebhookSigner signer,
        ISecretProtector protector,
        IOptions<HookwrightOptions> options)
    {
        HookwrightOptions configured = options.Value;

        _handler = DeliveryHttpHandler.Create(configured.Delivery, guard);
        _transport = new HttpDeliveryTransport(_handler, signer, protector, configured.Delivery, configured.Retention);
    }

    public Task<DeliveryResult> SendAsync(
        ClaimedDelivery delivery,
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        return _transport.SendAsync(delivery, workerId, now, cancellationToken);
    }

    public void Dispose()
    {
        _transport.Dispose();
        _handler.Dispose();
    }
}