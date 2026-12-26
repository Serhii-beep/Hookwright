using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;
using Hookwright.EntityFrameworkCore.Stores;
using Hookwright.Store.Conformance;

using Microsoft.EntityFrameworkCore;

using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

using Testcontainers.PostgreSql;

namespace Hookwright.PostgreSql.Tests;

internal sealed class PostgresStoreHarness : IStoreHarness
{
    private readonly string _database = $"hw_{Guid.CreateVersion7():N}"[..20];

    private PostgreSqlContainer? _server;

    public async Task InitialiseAsync()
    {
        _server = await PostgresTestServer.StartedAsync();

        await using NpgsqlConnection connection = new(_server.GetConnectionString());
        await connection.OpenAsync();

        await using NpgsqlCommand create = new($"CREATE DATABASE \"{_database}\"", connection);
        await create.ExecuteNonQueryAsync();

        await using HookwrightDbContext context = new(Options(null));
        await context.Database.EnsureCreatedAsync();
    }

    public IStoreSession OpenSession()
    {
        return Store(Options(null)).OpenSession();
    }

    public IStoreSession OpenSession(TransientFaults faults)
    {
        DbContextOptions<HookwrightDbContext> retrying = Options(npgsql => npgsql.EnableRetryOnFailure());

        return Store(new DbContextOptionsBuilder<HookwrightDbContext>(retrying).AddInterceptors(faults).Options).OpenSession();
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is null)
        {
            return;
        }

        await using NpgsqlConnection connection = new(_server.GetConnectionString());
        await connection.OpenAsync();

        await using NpgsqlCommand drop = new($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", connection);
        await drop.ExecuteNonQueryAsync();
    }

    private static EfStore Store(DbContextOptions<HookwrightDbContext> options)
    {
        return new EfStore(options, static context => new PostgresDeliveryLeaseStore(context));
    }

    private DbContextOptions<HookwrightDbContext> Options(Action<NpgsqlDbContextOptionsBuilder>? configure)
    {
        NpgsqlConnectionStringBuilder connectionString = new(_server!.GetConnectionString())
        {
            Database = _database
        };

        return PostgresHookwrightOptionsExtensions.ContextOptions(connectionString.ConnectionString, configure);
    }
}