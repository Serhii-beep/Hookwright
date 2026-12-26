using Hookwright.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Hookwright.SqlServer.Tests;

public sealed class SqlServerHookwrightOptionsExtensionsTests
{
    [Fact]
    public void UseSqlServer_Always_TriesAgainACallThatFailedForAReasonThatPasses()
    {
        using HookwrightDbContext context = Context(null);

        context.Database.CreateExecutionStrategy().RetriesOnFailure.ShouldBeTrue();
    }

    [Fact]
    public void UseSqlServer_GivenAStrategyOfTheHostsOwn_UsesThatOne()
    {
        using HookwrightDbContext context = Context(
            sqlServer => sqlServer.ExecutionStrategy(dependencies => new NonRetryingExecutionStrategy(dependencies)));

        context.Database.CreateExecutionStrategy().RetriesOnFailure.ShouldBeFalse();
    }

    [Fact]
    public void UseSqlServer_Always_TriesAgainWhenTheSessionIsGone()
    {
        using HookwrightDbContext context = Context(null);

        context.Database.CreateExecutionStrategy().ShouldBeOfType<LostConnectionRetryingStrategy>();
    }

    [Fact]
    public void UseSqlServer_GivenTheProvidersOwnRetry_GoesBackToIt()
    {
        using HookwrightDbContext context = Context(sqlServer => sqlServer.EnableRetryOnFailure());

        context.Database.CreateExecutionStrategy().ShouldBeOfType<SqlServerRetryingExecutionStrategy>();
    }

    [Fact]
    public void UseSqlServer_GivenTheCompatibilityLevelOfSqlServer2025_StillMatchesItsMigrations()
    {
        using HookwrightDbContext context = Context(sqlServer => sqlServer.UseCompatibilityLevel(170));

        context.Database.HasPendingModelChanges().ShouldBeFalse();
    }

    private static HookwrightDbContext Context(Action<SqlServerDbContextOptionsBuilder>? configure)
    {
        return new HookwrightDbContext(
            SqlServerHookwrightOptionsExtensions.ContextOptions("Server=localhost;Database=hookwright;TrustServerCertificate=True", configure));
    }
}