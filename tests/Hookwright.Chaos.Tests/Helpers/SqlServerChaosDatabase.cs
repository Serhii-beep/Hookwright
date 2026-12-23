using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;
using Hookwright.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

using Testcontainers.MsSql;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class SqlServerChaosDatabase : ChaosDatabase
{
    private static readonly Lazy<Task<MsSqlContainer>> Server = new(
        async () =>
        {
            MsSqlContainer container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

            await container.StartAsync();

            return container;
        },
        LazyThreadSafetyMode.ExecutionAndPublication);

    private string _connection = string.Empty;

    public override IDeliveryLeaseStore LeaseStore(HookwrightDbContext context)
    {
        return new SqlServerDeliveryLeaseStore(context);
    }

    protected override void Configure(DbContextOptionsBuilder<HookwrightDbContext> builder)
    {
        builder.UseSqlServer(_connection);
    }

    protected override async Task StartAsync()
    {
        SqlConnectionStringBuilder connection = new((await Server.Value).GetConnectionString())
        {
            InitialCatalog = "hookwright_chaos"
        };

        _connection = connection.ConnectionString;
    }
}