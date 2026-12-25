using Hookwright.Core.Configuration;
using Hookwright.EntityFrameworkCore;
using Hookwright.Sqlite;

using Microsoft.EntityFrameworkCore;

namespace Hookwright.Integration.Tests;

public sealed class SqliteIntegrationTests : IntegrationScenarios
{
    private readonly string _connectionString =
        $"Data Source={Path.Combine(Path.GetTempPath(), $"hookwright-{Guid.CreateVersion7():N}.db")}";

    protected override void Choose(HookwrightOptions options)
    {
        options.UseSqlite(_connectionString);
    }

    protected override HookwrightDbContext Open()
    {
        return new HookwrightDbContext(
            new DbContextOptionsBuilder<HookwrightDbContext>().UseSqlite(_connectionString).Options);
    }

    protected override async Task DropAsync()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await base.DropAsync();

                return;
            }
            catch (IOException) when (attempt < 5)
            {
                await Task.Delay(100);
            }
        }
    }
}