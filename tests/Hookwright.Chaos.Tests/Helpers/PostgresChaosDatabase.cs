using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;
using Hookwright.PostgreSql;

using Microsoft.EntityFrameworkCore;

using Npgsql;

using Testcontainers.PostgreSql;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class PostgresChaosDatabase : ChaosDatabase
{
    private static readonly Lazy<Task<PostgreSqlContainer>> Server = new(
        async () =>
        {
            PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine").Build();

            await container.StartAsync();

            return container;
        },
        LazyThreadSafetyMode.ExecutionAndPublication);

    private string _connection = string.Empty;

    public override IDeliveryLeaseStore LeaseStore(HookwrightDbContext context)
    {
        return new PostgresDeliveryLeaseStore(context);
    }

    protected override void Configure(DbContextOptionsBuilder<HookwrightDbContext> builder)
    {
        builder.UseNpgsql(_connection);
    }

    protected override async Task StartAsync()
    {
        NpgsqlConnectionStringBuilder connection = new((await Server.Value).GetConnectionString())
        {
            Database = "hookwright_chaos"
        };

        _connection = connection.ConnectionString;
    }
}