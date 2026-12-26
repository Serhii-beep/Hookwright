using Hookwright.Core.Configuration;
using Hookwright.EntityFrameworkCore;
using Hookwright.EntityFrameworkCore.Stores;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Hookwright.SqlServer;

/// <summary>
/// Chooses SQL Server as the database Hookwright keeps its state in.
/// </summary>
public static class SqlServerHookwrightOptionsExtensions
{
    /// <summary>
    /// Keeps Hookwright's state in a SQL Server database, in tables of its own.
    /// </summary>
    /// <param name="options">The options being configured.</param>
    /// <param name="connectionString">Where the database is.</param>
    /// <param name="configure">Further settings of the provider, applied after Hookwright's own.</param>
    /// <returns><paramref name="options"/>, for chaining.</returns>
    /// <remarks>
    /// A call that fails for a reason that passes, a connection that dropped or a deadlock, is tried
    /// again within the provider's own limits: six more times, with waits between them that add up
    /// to about a minute. A publish waits as long before it fails. What passes is what the
    /// provider's execution strategy lists, and besides that a session that is gone: killed, or
    /// lost with its connection in the middle of a transaction. <paramref name="configure"/> can
    /// name another strategy, or go back to the provider's own with <c>EnableRetryOnFailure</c>.
    /// </remarks>

    public static HookwrightOptions UseSqlServer(
        this HookwrightOptions options,
        string connectionString,
        Action<SqlServerDbContextOptionsBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        EfStore store = new(
            ContextOptions(connectionString, configure),
            static context => new SqlServerDeliveryLeaseStore(context));

        options.Store.Factory = _ => store;

        return options;
    }

    internal static DbContextOptions<HookwrightDbContext> ContextOptions(
        string connectionString,
        Action<SqlServerDbContextOptionsBuilder>? configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        return new DbContextOptionsBuilder<HookwrightDbContext>()
            .UseSqlServer(connectionString, sqlServer =>
            {
                sqlServer.MigrationsAssembly(typeof(SqlServerDeliveryLeaseStore).Assembly.GetName().Name);
                sqlServer.MigrationsHistoryTable(HookwrightTables.MigrationsHistory);
                sqlServer.ExecutionStrategy(static dependencies => new LostConnectionRetryingStrategy(dependencies));
                configure?.Invoke(sqlServer);
            })
            .AddInterceptors(new RowCountInterceptor())
            .Options;
    }
}