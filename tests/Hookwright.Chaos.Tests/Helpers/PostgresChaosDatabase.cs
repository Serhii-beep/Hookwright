using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;
using Hookwright.PostgreSql;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

using Testcontainers.PostgreSql;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class PostgresChaosDatabase : ChaosDatabase
{
    private const string KillEveryOtherSession =
        """
        SELECT pg_terminate_backend(pid)
        FROM pg_stat_activity
        WHERE datname = current_database() AND backend_type = 'client backend' AND pid <> pg_backend_pid();
        """;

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

    public override async Task SeverAsync(CancellationToken token)
    {
        NpgsqlConnectionStringBuilder apart = new(_connection) { Pooling = false };

        await using HookwrightDbContext context = new(
            new DbContextOptionsBuilder<HookwrightDbContext>().UseNpgsql(apart.ConnectionString).Options);
        await context.Database.ExecuteSqlRawAsync(KillEveryOtherSession, token);
    }

    protected override DbContextOptions<HookwrightDbContext> Shipped()
    {
        Action<NpgsqlDbContextOptionsBuilder>? once = Retries
            ? null
            : npgsql => npgsql.ExecutionStrategy(dependencies => new NonRetryingExecutionStrategy(dependencies));

        return PostgresHookwrightOptionsExtensions.ContextOptions(_connection, once);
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