using Hookwright.Core.Configuration;
using Hookwright.EntityFrameworkCore;
using Hookwright.Store.Conformance;

using Npgsql;

using Testcontainers.PostgreSql;

namespace Hookwright.PostgreSql.Tests;

public sealed class PostgresHookwrightStoreConformance : HookwrightStoreConformance
{
    private readonly string _database = $"hw_{Guid.CreateVersion7():N}"[..20];

    private string? _connectionString;

    protected override async Task ChooseAsync(HookwrightOptions options)
    {
        PostgreSqlContainer server = await PostgresTestServer.StartedAsync();
        _connectionString = new NpgsqlConnectionStringBuilder(server.GetConnectionString()) { Database = _database }.ConnectionString;

        options.UseNpgsql(_connectionString);
    }

    protected override async Task DropAsync()
    {
        if (_connectionString is null)
        {
            return;
        }

        await using HookwrightDbContext context = new(PostgresHookwrightOptionsExtensions.ContextOptions(_connectionString, null));
        await context.Database.EnsureDeletedAsync();
    }
}