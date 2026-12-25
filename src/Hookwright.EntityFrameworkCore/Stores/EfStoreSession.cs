using Hookwright.Core.Storage;

using Microsoft.EntityFrameworkCore;

namespace Hookwright.EntityFrameworkCore.Stores;

internal sealed class EfStoreSession : IStoreSession
{
    private readonly DbContext _context;

    internal EfStoreSession(DbContext context, Func<DbContext, IDeliveryLeaseStore> leaseStore)
    {
        _context = context;

        Subscribers = new EfSubscriberStore(context);
        Endpoints = new EfEndpointStore(context);
        Events = new EfEventStore(context);
        Deliveries = leaseStore(context);
        Retention = new EfRetentionStore(context);
    }

    public ISubscriberStore Subscribers { get; }

    public IWebhookEndpointStore Endpoints { get; }

    public IWebhookEventStore Events { get; }

    public IDeliveryLeaseStore Deliveries { get; }

    public IRetentionStore Retention { get; }

    public ValueTask DisposeAsync()
    {
        return _context.DisposeAsync();
    }
}