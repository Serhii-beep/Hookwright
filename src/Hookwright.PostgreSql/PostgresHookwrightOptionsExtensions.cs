using Hookwright.Core.Configuration;
using Hookwright.EntityFrameworkCore;
using Hookwright.EntityFrameworkCore.Stores;

using Microsoft.EntityFrameworkCore;

using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace Hookwright.PostgreSql;

/// <summary>
/// Chooses PostgreSQL as the database Hookwright keeps its state in.
/// </summary>
public static class PostgresHookwrightOptionsExtensions
{
    /// <summary>
    /// Keeps Hookwright's state in a PostgreSQL database, in tables of its own.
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

    public static HookwrightOptions UseNpgsql(
        this HookwrightOptions options,
        string connectionString,
        Action<NpgsqlDbContextOptionsBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        EfStore store = new(
            ContextOptions(connectionString, configure),
            static context => new PostgresDeliveryLeaseStore(context));

        options.Store.Factory = _ => store;

        return options;
    }

    internal static DbContextOptions<HookwrightDbContext> ContextOptions(
        string connectionString,
        Action<NpgsqlDbContextOptionsBuilder>? configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        return new DbContextOptionsBuilder<HookwrightDbContext>()
            .UseNpgsql(connectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(typeof(PostgresDeliveryLeaseStore).Assembly.GetName().Name);
                npgsql.MigrationsHistoryTable(HookwrightTables.MigrationsHistory);
                npgsql.EnableRetryOnFailure();
                configure?.Invoke(npgsql);
            })
            .Options;
    }
}