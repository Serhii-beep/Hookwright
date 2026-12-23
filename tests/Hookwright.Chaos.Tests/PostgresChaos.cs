using Hookwright.Chaos.Tests.Helpers;

namespace Hookwright.Chaos.Tests;

[Collection("Chaos")]
[Trait("Requires", "Docker")]
public sealed class PostgresChaos : ChaosScenarios
{
    private protected override ChaosDatabase CreateDatabase()
    {
        return new PostgresChaosDatabase();
    }
}