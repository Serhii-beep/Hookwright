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
    /// again by the provider's own execution strategy within the provider's own limits: six more
    /// times, with waits between them that add up to about a minute. A publish waits as long
    /// before it fails. <paramref name="configure"/> can set other limits with
    /// <c>EnableRetryOnFailure</c>, or name another strategy.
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
                sqlServer.EnableRetryOnFailure();
                configure?.Invoke(sqlServer);
            })
            .Options;
    }
}