using Hookwright.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore.Storage;

using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace Hookwright.PostgreSql.Tests;

public sealed class PostgresHookwrightOptionsExtensionsTests
{
    [Fact]
    public void UseNpgsql_Always_TriesAgainACallThatFailedForAReasonThatPasses()
    {
        using HookwrightDbContext context = Context(null);

        context.Database.CreateExecutionStrategy().RetriesOnFailure.ShouldBeTrue();
    }

    [Fact]
    public void UseNpgsql_GivenAStrategyOfTheHostsOwn_UsesThatOne()
    {
        using HookwrightDbContext context = Context(
            npgsql => npgsql.ExecutionStrategy(dependencies => new NonRetryingExecutionStrategy(dependencies)));

        context.Database.CreateExecutionStrategy().RetriesOnFailure.ShouldBeFalse();
    }

    private static HookwrightDbContext Context(Action<NpgsqlDbContextOptionsBuilder>? configure)
    {
        return new HookwrightDbContext(
            PostgresHookwrightOptionsExtensions.ContextOptions("Host=localhost;Database=hookwright", configure));
    }
}