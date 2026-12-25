using Hookwright.Core.Configuration;
using Hookwright.EntityFrameworkCore;
using Hookwright.Store.Conformance;

using Microsoft.Data.SqlClient;

using Testcontainers.MsSql;

namespace Hookwright.SqlServer.Tests;

public sealed class SqlServerHookwrightStoreConformance : HookwrightStoreConformance
{
    private readonly string _database = $"hw_{Guid.CreateVersion7():N}"[..20];

    private string? _connectionString;

    protected override async Task ChooseAsync(HookwrightOptions options)
    {
        MsSqlContainer server = await SqlServerTestServer.StartedAsync();
        _connectionString = new SqlConnectionStringBuilder(server.GetConnectionString()) { InitialCatalog = _database }.ConnectionString;

        options.UseSqlServer(_connectionString);
    }

    protected override async Task DropAsync()
    {
        if (_connectionString is null)
        {
            return;
        }

        await using HookwrightDbContext context = new(SqlServerHookwrightOptionsExtensions.ContextOptions(_connectionString, null));
        await context.Database.EnsureDeletedAsync();
    }
}