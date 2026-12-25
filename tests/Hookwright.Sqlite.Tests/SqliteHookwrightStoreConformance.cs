using Hookwright.Core.Configuration;
using Hookwright.EntityFrameworkCore;
using Hookwright.Store.Conformance;

namespace Hookwright.Sqlite.Tests;

public sealed class SqliteHookwrightStoreConformance : HookwrightStoreConformance
{
    private readonly string _connectionString =
        $"Data Source={Path.Combine(Path.GetTempPath(), $"hookwright-{Guid.CreateVersion7():N}.db")}";

    protected override Task ChooseAsync(HookwrightOptions options)
    {
        options.UseSqlite(_connectionString);

        return Task.CompletedTask;
    }

    protected override async Task DropAsync()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await using HookwrightDbContext context = new(SqliteHookwrightOptionsExtensions.ContextOptions(_connectionString, null));
                await context.Database.EnsureDeletedAsync();

                return;
            }
            catch (IOException) when (attempt < 5)
            {
                await Task.Delay(100);
            }
        }
    }
}