using Hookwright.Core.Configuration;
using Hookwright.EntityFrameworkCore;
using Hookwright.EntityFrameworkCore.Stores;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Hookwright.Sqlite;

/// <summary>
/// Chooses SQLite as the database Hookwright keeps its state in.
/// </summary>
public static class SqliteHookwrightOptionsExtensions
{
    /// <summary>
    /// Keeps Hookwright's state in a SQLite database, in tables of its own.
    /// </summary>
    /// <param name="options">The options being configured.</param>
    /// <param name="connectionString">Where the database is. It has to name a file.</param>
    /// <param name="configure">Further settings of the provider, applied after Hookwright's own.</param>
    /// <returns><paramref name="options"/>, for chaining.</returns>
    /// <exception cref="ArgumentException">The connection string names a database in memory, or names none.</exception>
    public static HookwrightOptions UseSqlite(
        this HookwrightOptions options,
        string connectionString,
        Action<SqliteDbContextOptionsBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        EfStore store = new(
            ContextOptions(connectionString, configure),
            static context => new SqliteDeliveryLeaseStore(context));

        options.Store.Factory = _ => store;

        return options;
    }

    internal static DbContextOptions<HookwrightDbContext> ContextOptions(
        string connectionString,
        Action<SqliteDbContextOptionsBuilder>? configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        if (!NamesAFile(connectionString))
        {
            throw new ArgumentException(
                "Hookwright opens a connection for each piece of work, so its SQLite database has to be a " +
                "file. A database in memory, or one with no name, is a new and empty database for every " +
                "connection, or is gone when the last connection closes.",
                nameof(connectionString));
        }

        return new DbContextOptionsBuilder<HookwrightDbContext>()
            .UseSqlite(connectionString, sqlite =>
            {
                sqlite.MigrationsAssembly(typeof(SqliteDeliveryLeaseStore).Assembly.GetName().Name);
                sqlite.MigrationsHistoryTable(HookwrightTables.MigrationsHistory);
                configure?.Invoke(sqlite);
            })
            .AddInterceptors(new BusyTimeoutInterceptor())
            .Options;
    }

    private static bool NamesAFile(string connectionString)
    {
        SqliteConnectionStringBuilder connection = new(connectionString);

        return connection.DataSource.Length > 0
            && connection.Mode is not SqliteOpenMode.Memory
            && !connection.DataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase)
            && !connection.DataSource.Contains("mode=memory", StringComparison.OrdinalIgnoreCase);
    }
}