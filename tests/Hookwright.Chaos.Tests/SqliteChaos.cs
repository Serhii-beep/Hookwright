using Hookwright.Chaos.Tests.Helpers;

namespace Hookwright.Chaos.Tests;

[Collection("Chaos")]
public sealed class SqliteChaos : ChaosScenarios
{
    private protected override ChaosDatabase CreateDatabase()
    {
        return new SqliteChaosDatabase();
    }
}