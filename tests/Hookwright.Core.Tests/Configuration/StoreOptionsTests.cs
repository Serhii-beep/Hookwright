using Hookwright.Core.Configuration;

namespace Hookwright.Core.Tests.Configuration;

public sealed class StoreOptionsTests
{
    [Fact]
    public void Validate_GivenNoStore_SaysHowToChooseOne()
    {
        string problem = new StoreOptions().Validate().ShouldHaveSingleItem();

        problem.ShouldContain("UseSqlite");
        problem.ShouldContain("UseNpgsql");
        problem.ShouldContain("UseSqlServer");
    }

    [Fact]
    public void Validate_GivenAStore_ReportsNoProblems()
    {
        StoreOptions options = new()
        {
            Factory = _ => throw new NotSupportedException("No test opens this store.")
        };

        options.Validate().ShouldBeEmpty();
    }
}