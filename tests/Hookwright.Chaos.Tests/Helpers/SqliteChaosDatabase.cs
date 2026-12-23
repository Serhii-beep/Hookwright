using System.Data.Common;

using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;
using Hookwright.Sqlite;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class SqliteChaosDatabase : ChaosDatabase
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"hookwright-chaos-{Guid.CreateVersion7():N}.db");

    public override IDeliveryLeaseStore LeaseStore(HookwrightDbContext context)
    {
        return new SqliteDeliveryLeaseStore(context);
    }

    protected override void Configure(DbContextOptionsBuilder<HookwrightDbContext> builder)
    {
        builder.UseSqlite($"Data Source={_path}").AddInterceptors(new BusyTimeout());
    }

    private sealed class BusyTimeout : DbConnectionInterceptor
    {
        private const string Pragma = "PRAGMA busy_timeout = 5000";

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using DbCommand command = connection.CreateCommand();
            command.CommandText = Pragma;
            command.ExecuteNonQuery();
        }

        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await using DbCommand command = connection.CreateCommand();
            command.CommandText = Pragma;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}