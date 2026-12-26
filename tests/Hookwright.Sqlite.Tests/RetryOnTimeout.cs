using Microsoft.EntityFrameworkCore.Storage;

namespace Hookwright.Sqlite.Tests;

// SQLite's provider has no strategy that tries again, so the suite brings one.
internal sealed class RetryOnTimeout : ExecutionStrategy
{
    public RetryOnTimeout(ExecutionStrategyDependencies dependencies)
        : base(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.FromMilliseconds(10))
    {

    }

    protected override bool ShouldRetryOn(Exception exception)
    {
        return exception is TimeoutException;
    }
}