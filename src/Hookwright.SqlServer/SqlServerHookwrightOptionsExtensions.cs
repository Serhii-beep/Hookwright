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
                configure?.Invoke(sqlServer);
            })
            .Options;
    }
}