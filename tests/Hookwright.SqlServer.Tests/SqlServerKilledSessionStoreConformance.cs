using Hookwright.Core.Deliveries;
using Hookwright.Core.Storage;
using Hookwright.Store.Conformance;

namespace Hookwright.SqlServer.Tests;

public sealed class SqlServerKilledSessionStoreConformance : StoreConformance
{
    private const string Worker = "web-01:4242:a1b2c3";

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    private readonly SessionKiller _killer;

    public SqlServerKilledSessionStoreConformance()
        : this(new SessionKiller())
    {

    }

    private SqlServerKilledSessionStoreConformance(SessionKiller killer)
        : base(new SqlServerStoreHarness(killer))
    {
        _killer = killer;
    }

    [Fact]
    public async Task CompleteAsync_GivenASessionKilledWhileTheBatchIsWritten_WritesTheBatchOnAnother()
    {
        CancellationToken token = TestContext.Current.CancellationToken;

        await using IStoreSession worker = OpenSession();
        await SeedDueDeliveriesAsync(worker, 2, token);
        IReadOnlyList<ClaimedDelivery> claimed = await worker.Deliveries.ClaimAsync(Worker, 10, Lease, Now, token);
        _killer.KillAtTheNextSave();

        CompletionReport report = await worker.Deliveries.CompleteAsync(Worker, [.. claimed.Select(Succeeded)], token);

        _killer.Killed.ShouldBe(1);
        report.Applied.ShouldBe(2);

        await using IStoreSession reader = OpenSession();
        (await reader.Deliveries.ReclaimExpiredLeasesAsync(Now + Lease + TimeSpan.FromMinutes(1), token)).ShouldBeEmpty();
    }

    private static DeliveryCompletion Succeeded(ClaimedDelivery claimed)
    {
        DeliveryAttempt attempt = DeliveryAttempt.FromResponse(
            claimed.DeliveryId, AttemptOutcome.Succeeded, 200, null, null, Now, TimeSpan.FromMilliseconds(20), Worker);

        return DeliveryCompletion.From(claimed, attempt, new RetryDecision.Succeeded(), Now);
    }
}