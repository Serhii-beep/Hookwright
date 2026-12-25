using System.Data.Common;

using Hookwright.Core.Configuration;
using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore;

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

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            return null;
        }
    }
}