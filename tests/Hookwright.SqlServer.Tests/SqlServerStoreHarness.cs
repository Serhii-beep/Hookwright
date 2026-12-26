using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;
using Hookwright.EntityFrameworkCore.Stores;
using Hookwright.Store.Conformance;

using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

using Testcontainers.MsSql;

namespace Hookwright.SqlServer.Tests;

internal sealed class SqlServerStoreHarness : IStoreHarness
{
    private readonly string _database = $"hw_{Guid.CreateVersion7():N}"[..20];

    private MsSqlContainer? _server;

    public async Task InitialiseAsync()
    {
        _server = await SqlServerTestServer.StartedAsync();

        await using SqlConnection connection = new(_server.GetConnectionString());
        await connection.OpenAsync();

        await using SqlCommand create = new($"CREATE DATABASE [{_database}]", connection);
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
        DbContextOptions<HookwrightDbContext> retrying = Options(sqlServer => sqlServer.EnableRetryOnFailure());

        return Store(new DbContextOptionsBuilder<HookwrightDbContext>(retrying).AddInterceptors(faults).Options).OpenSession();
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is null)
        {
            return;
        }

        await using SqlConnection connection = new(_server.GetConnectionString());
        await connection.OpenAsync();

        await using SqlCommand drop = new(
            $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]",
            connection);
        await drop.ExecuteNonQueryAsync();
    }

    private static EfStore Store(DbContextOptions<HookwrightDbContext> options)
    {
        return new EfStore(options, static context => new SqlServerDeliveryLeaseStore(context));
    }

    private DbContextOptions<HookwrightDbContext> Options(Action<SqlServerDbContextOptionsBuilder>? configure)
    {
        SqlConnectionStringBuilder connectionString = new(_server!.GetConnectionString())
        {
            InitialCatalog = _database
        };

        return SqlServerHookwrightOptionsExtensions.ContextOptions(connectionString.ConnectionString, configure);
    }
}