using Hookwright.Core.Storage;
using Hookwright.Extensions.Hosting.Tests.Dispatch.Helpers;

namespace Hookwright.Extensions.Hosting.Tests.Hosting.Helpers;

internal sealed class RecordingStore : IHookwrightStore
{
    private readonly TaskCompletionSource _migrating = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _opened;
    private int _closed;

    public RecordingLeaseStore Leases { get; } = new();

    public IHookwrightStore? Publishing { get; init; }

    public Task MigrateGate { get; set; } = Task.CompletedTask;

    public Task Migrating => _migrating.Task;

    public int Opened => Volatile.Read(ref _opened);

    public int Closed => Volatile.Read(ref _closed);

    public IStoreSession OpenSession()
    {
        Interlocked.Increment(ref _opened);

        return new Session(this, Publishing?.OpenSession());
    }

    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        _migrating.TrySetResult();

        await MigrateGate.WaitAsync(cancellationToken);

        Leases.Calls.Add("migrate");
    }

    private sealed class Session : IStoreSession
    {
        private readonly RecordingStore _store;
        private readonly IStoreSession? _publishing;

        public Session(RecordingStore store, IStoreSession? publishing)
        {
            _store = store;
            _publishing = publishing;
        }

        public ISubscriberStore Subscribers => _publishing?.Subscribers ?? throw new NotSupportedException();

        public IWebhookEndpointStore Endpoints => _publishing?.Endpoints ?? throw new NotSupportedException();

        public IWebhookEventStore Events => _publishing?.Events ?? throw new NotSupportedException();

        public IDeliveryLeaseStore Deliveries => _store.Leases;

        public IRetentionStore Retention => throw new NotSupportedException();

        public async ValueTask DisposeAsync()
        {
            if (_publishing is not null)
            {
                await _publishing.DisposeAsync();
            }

            Interlocked.Increment(ref _store._closed);
        }
    }
}