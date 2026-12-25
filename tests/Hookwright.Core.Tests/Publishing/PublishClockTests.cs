using Hookwright.Core.Publishing;

namespace Hookwright.Core.Tests.Publishing;

public sealed class PublishClockTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Next_GivenTheSameInstantTwice_StepsAMicrosecond()
    {
        PublishClock clock = new();

        DateTimeOffset first = clock.Next(Now);
        DateTimeOffset second = clock.Next(Now);

        first.ShouldBe(Now);
        second.ShouldBe(Now.AddMicroseconds(1));
    }

    [Fact]
    public void Next_GivenALaterInstant_GivesIt()
    {
        PublishClock clock = new();
        clock.Next(Now);

        clock.Next(Now.AddSeconds(1)).ShouldBe(Now.AddSeconds(1));
    }

    [Fact]
    public void Next_GivenAnEarlierInstant_StillStepsForward()
    {
        PublishClock clock = new();
        clock.Next(Now);

        clock.Next(Now.AddSeconds(-5)).ShouldBe(Now.AddMicroseconds(1));
    }

    [Fact]
    public void Next_GivenAnInstantFinerThanAMicrosecond_DropsTheRest()
    {
        new PublishClock().Next(Now.AddTicks(17)).ShouldBe(Now.AddMicroseconds(1));
    }

    [Fact]
    public void Next_GivenAnInstantWithAnOffset_StampsInUniversalTime()
    {
        DateTimeOffset local = new(2026, 1, 1, 14, 0, 0, TimeSpan.FromHours(2));

        DateTimeOffset stamp = new PublishClock().Next(local);

        stamp.ShouldBe(Now);
        stamp.Offset.ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void Next_CalledFromManyThreadsAtOnce_NeverGivesAnInstantTwice()
    {
        PublishClock clock = new();
        DateTimeOffset[] stamps = new DateTimeOffset[10_000];

        Parallel.For(0, stamps.Length, index => stamps[index] = clock.Next(Now));

        stamps.Distinct().Count().ShouldBe(stamps.Length);
    }
}