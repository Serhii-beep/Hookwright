using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;
using Hookwright.Sqlite;

using Microsoft.EntityFrameworkCore;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class SqliteChaosDatabase : ChaosDatabase
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"hookwright-chaos-{Guid.CreateVersion7():N}.db");

    public override IDeliveryLeaseStore LeaseStore(HookwrightDbContext context)
    {
        return new SqliteDeliveryLeaseStore(context);
    }

    protected override DbContextOptions<HookwrightDbContext> Shipped()
    {
        return SqliteHookwrightOptionsExtensions.ContextOptions($"Data Source={_path}", null);
    }
}