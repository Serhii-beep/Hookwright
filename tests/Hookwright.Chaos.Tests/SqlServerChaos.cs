using Hookwright.Chaos.Tests.Helpers;

namespace Hookwright.Chaos.Tests;

[Collection("Chaos")]
[Trait("Requires", "Docker")]
public sealed class SqlServerChaos : ChaosScenarios
{
    [Fact]
    public Task Database_GivenEverySessionCutAgainAndAgain_LosesNothing()
    {
        return SurvivesSeveredSessionsAsync();
    }

    private protected override ChaosDatabase CreateDatabase()
    {
        return new SqlServerChaosDatabase();
    }
}