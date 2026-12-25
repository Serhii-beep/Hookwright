using Hookwright.Core.Deliveries;

namespace Hookwright.Extensions.Hosting.Tests.Dispatch.Helpers;

internal sealed class ThrowingPolicy : IRetryPolicy
{
    private readonly Exception _failure;

    public ThrowingPolicy(Exception failure)
    {
        _failure = failure;
    }

    public RetryDecision Decide(AttemptOutcome outcome, int completedAttempts, TimeSpan? requestedDelay, DateTimeOffset now)
    {
        throw _failure;
    }
}