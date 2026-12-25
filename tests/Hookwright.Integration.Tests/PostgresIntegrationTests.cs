using Hookwright.Core.Configuration;
using Hookwright.EntityFrameworkCore;
using Hookwright.PostgreSql;

using Microsoft.EntityFrameworkCore;

using Npgsql;

using Testcontainers.PostgreSql;

namespace Hookwright.Integration.Tests;

[Trait("Requires", "Docker")]
public sealed class PostgresIntegrationTests : IntegrationScenarios
{
    private static readonly Lazy<Task<PostgreSqlContainer>> Server = new(
        async () =>
        {
            PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine").Build();

            await container.StartAsync();

            return container;
        },
        LazyThreadSafetyMode.ExecutionAndPublication);

    private string _connectionString = string.Empty;

    protected override void Choose(HookwrightOptions options)
    {
        options.UseNpgsql(_connectionString);
    }

    protected override HookwrightDbContext Open()
    {
        return new HookwrightDbContext(
            new DbContextOptionsBuilder<HookwrightDbContext>().UseNpgsql(_connectionString).Options);
    }

    protected override async Task PrepareAsync()
    {
        NpgsqlConnectionStringBuilder connection = new((await Server.Value).GetConnectionString())
        {
            Database = "hookwright_end_to_end"
        };

        _connectionString = connection.ConnectionString;
    }
}