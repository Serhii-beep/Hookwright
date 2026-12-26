using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;
using Hookwright.EntityFrameworkCore.Stores;
using Hookwright.Store.Conformance;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Hookwright.Sqlite.Tests;

internal sealed class SqliteStoreHarness : IStoreHarness
{
    private readonly string _connectionString =
        $"Data Source=file:hookwright-{Guid.CreateVersion7():N}?mode=memory&cache=shared";

    private SqliteConnection? _keepAlive;

    public async Task InitialiseAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();

        await using HookwrightDbContext context = new(Options(null));
        await context.Database.EnsureCreatedAsync();
    }

    public IStoreSession OpenSession()
    {
        return Store(Options(null)).OpenSession();
    }

    public IStoreSession OpenSession(TransientFaults faults)
    {
        DbContextOptions<HookwrightDbContext> retrying = Options(
            sqlite => sqlite.ExecutionStrategy(dependencies => new RetryOnTimeout(dependencies)));

        return Store(new DbContextOptionsBuilder<HookwrightDbContext>(retrying).AddInterceptors(faults).Options).OpenSession();
    }

    public async ValueTask DisposeAsync()
    {
        if (_keepAlive is not null)
        {
            await _keepAlive.DisposeAsync();
        }
    }

    private static EfStore Store(DbContextOptions<HookwrightDbContext> options)
    {
        return new EfStore(options, static context => new SqliteDeliveryLeaseStore(context));
    }

    private DbContextOptions<HookwrightDbContext> Options(Action<SqliteDbContextOptionsBuilder>? configure)
    {
        return new DbContextOptionsBuilder<HookwrightDbContext>().UseSqlite(_connectionString, configure).Options;
    }
}