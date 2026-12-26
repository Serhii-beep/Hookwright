using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;
using Hookwright.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

using Testcontainers.MsSql;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class SqlServerChaosDatabase : ChaosDatabase
{
    private const string KillEveryOtherSession =
        """
        DECLARE @kill nvarchar(max) = N'';

        SELECT @kill += N'BEGIN TRY KILL ' + CAST(session_id AS nvarchar(10)) + N'; END TRY BEGIN CATCH END CATCH;'
        FROM sys.dm_exec_sessions
        WHERE database_id = DB_ID() AND is_user_process = 1 AND session_id <> @@SPID;

        EXEC sp_executesql @kill;
        """;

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

    public override async Task SeverAsync(CancellationToken token)
    {
        SqlConnectionStringBuilder apart = new(_connection) { Pooling = false };

        await using HookwrightDbContext context = new(
            new DbContextOptionsBuilder<HookwrightDbContext>().UseSqlServer(apart.ConnectionString).Options);
        await context.Database.ExecuteSqlRawAsync(KillEveryOtherSession, token);
    }

    protected override DbContextOptions<HookwrightDbContext> Shipped()
    {
        Action<SqlServerDbContextOptionsBuilder>? once = Retries
            ? null
            : sqlServer => sqlServer.ExecutionStrategy(dependencies => new NonRetryingExecutionStrategy(dependencies));

        return SqlServerHookwrightOptionsExtensions.ContextOptions(_connection, once);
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