using System.Data.Common;

using Hookwright.Core.Configuration;
using Hookwright.Core.Storage;
using Hookwright.Core.Subscribers;
using Hookwright.EntityFrameworkCore;
using Hookwright.EntityFrameworkCore.Stores;
using Hookwright.Store.Conformance;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Hookwright.Sqlite.Tests;

public sealed class SqliteHookwrightOptionsExtensionsTests : IAsyncDisposable
{
    private readonly string _connectionString =
        $"Data Source={Path.Combine(Path.GetTempPath(), $"hookwright-{Guid.CreateVersion7():N}.db")}";

    [Fact]
    public void UseSqlite_Always_ReturnsTheOptionsItConfigured()
    {
        HookwrightOptions options = new();

        options.UseSqlite(_connectionString).ShouldBeSameAs(options);

        options.Validate().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=hookwright;Mode=Memory;Cache=Shared")]
    [InlineData("Data Source=file:hookwright?mode=memory&cache=shared")]
    [InlineData("Mode=ReadWriteCreate")]
    public void UseSqlite_GivenADatabaseThatIsNotAFile_Refuses(string connectionString)
    {
        ArgumentException refused = Should.Throw<ArgumentException>(
            () => new HookwrightOptions().UseSqlite(connectionString));

        refused.Message.ShouldContain("has to be a file");
    }

    [Fact]
    public async Task UseSqlite_GivenProviderSettings_AppliesThemAfterItsOwn()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        HookwrightOptions options = new HookwrightOptions().UseSqlite(
            _connectionString,
            sqlite => sqlite.MigrationsHistoryTable("host_history"));
        IHookwrightStore store = options.Store.Factory.ShouldNotBeNull()(new NoServices());

        await store.MigrateAsync(token);

        (await CountTablesAsync("host_history", token)).ShouldBe(1);
        (await CountTablesAsync(HookwrightTables.MigrationsHistory, token)).ShouldBe(0);
    }

    [Fact]
    public async Task UseSqlite_Always_LeavesTheWaitOnABusyDatabaseToSqlite()
    {
        await using HookwrightDbContext context = Context();

        await context.Database.OpenConnectionAsync(TestContext.Current.CancellationToken);

        BusyTimeout(context).ShouldBe(5000);
    }

    [Fact]
    public void UseSqlite_GivenAConnectionOpenedWithoutWaiting_SetsTheSameWait()
    {
        using HookwrightDbContext context = Context();

        context.Database.OpenConnection();

        BusyTimeout(context).ShouldBe(5000);
    }

    [Fact]
    public async Task MigrateAsync_GivenASchemaThatIsUpToDateAndAMigrationLockLeftBehind_DoesNotWaitForTheLock()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        IHookwrightStore store = new HookwrightOptions().UseSqlite(_connectionString)
            .Store.Factory.ShouldNotBeNull()(new NoServices());
        await store.MigrateAsync(token);

        await using HookwrightDbContext context = Context();
        await using IMigrationsDatabaseLock left = await context.GetService<IHistoryRepository>().AcquireDatabaseLockAsync(token);

        await store.MigrateAsync(token).WaitAsync(TimeSpan.FromSeconds(10), token);
    }

    [Fact]
    public async Task MigrateAsync_GivenAFailureThatPassesWhileItLooksForWhatIsPending_LooksAgain()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        TransientFaults faults = new();
        EfStore store = new(
            new DbContextOptionsBuilder<HookwrightDbContext>(
                SqliteHookwrightOptionsExtensions.ContextOptions(
                    _connectionString, sqlite => sqlite.ExecutionStrategy(dependencies => new RetryOnTimeout(dependencies))))
                .AddInterceptors(faults)
                .Options,
            static context => new SqliteDeliveryLeaseStore(context));
        await store.MigrateAsync(token);
        faults.FailNextRead();

        await store.MigrateAsync(token);

        faults.Thrown.ShouldBe(1);
    }

    [Fact]
    public async Task MigrateAsync_GivenAModelThatNoLongerMatchesTheMigrations_RefusesAndSaysWhy()
    {
        EfStore store = new(
            new DbContextOptionsBuilder<HookwrightDbContext>(SqliteHookwrightOptionsExtensions.ContextOptions(_connectionString, null))
                .ReplaceService<IModelCustomizer, OneMoreIndex>()
                .Options,
            static context => new SqliteDeliveryLeaseStore(context));

        InvalidOperationException refused = await Should.ThrowAsync<InvalidOperationException>(
            () => store.MigrateAsync(TestContext.Current.CancellationToken));

        refused.Message.ShouldContain("no longer matches its migrations");
    }

    public async ValueTask DisposeAsync()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await using HookwrightDbContext context = Context();
                await context.Database.EnsureDeletedAsync();

                return;
            }
            catch (IOException) when (attempt < 5)
            {
                await Task.Delay(100);
            }
        }
    }

    private static long BusyTimeout(HookwrightDbContext context)
    {
        using DbCommand command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA busy_timeout";

        return (long)command.ExecuteScalar().ShouldNotBeNull();
    }

    private HookwrightDbContext Context()
    {
        return new HookwrightDbContext(SqliteHookwrightOptionsExtensions.ContextOptions(_connectionString, null));
    }

    private async Task<int> CountTablesAsync(string name, CancellationToken token)
    {
        await using HookwrightDbContext context = Context();

        return await context.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = {name}")
            .SingleAsync(token);
    }

    // What a provider setting that changes the mapping does to the model, done by hand.
    private sealed class OneMoreIndex : RelationalModelCustomizer
    {
        public OneMoreIndex(ModelCustomizerDependencies dependencies)
            : base(dependencies)
        {

        }

        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);

            modelBuilder.Entity<Subscriber>().HasIndex(subscriber => subscriber.CreatedAt);
        }
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            return null;
        }
    }
}