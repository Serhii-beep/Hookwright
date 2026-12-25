using Hookwright.Core.Configuration;
using Hookwright.EntityFrameworkCore;
using Hookwright.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

using Testcontainers.MsSql;

namespace Hookwright.Integration.Tests;

[Trait("Requires", "Docker")]
public sealed class SqlServerIntegrationTests : IntegrationScenarios
{
    private static readonly Lazy<Task<MsSqlContainer>> Server = new(
        async () =>
        {
            MsSqlContainer container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

            await container.StartAsync();

            return container;
        },
        LazyThreadSafetyMode.ExecutionAndPublication);

    private string _connectionString = string.Empty;

    protected override void Choose(HookwrightOptions options)
    {
        options.UseSqlServer(_connectionString);
    }

    protected override HookwrightDbContext Open()
    {
        return new HookwrightDbContext(
            new DbContextOptionsBuilder<HookwrightDbContext>().UseSqlServer(_connectionString).Options);
    }

    protected override async Task PrepareAsync()
    {
        SqlConnectionStringBuilder connection = new((await Server.Value).GetConnectionString())
        {
            InitialCatalog = "hookwright_end_to_end"
        };

        _connectionString = connection.ConnectionString;
    }
}