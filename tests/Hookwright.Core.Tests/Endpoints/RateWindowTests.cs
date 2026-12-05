using Hookwright.Core.Endpoints;

namespace Hookwright.Core.Tests.Endpoints;

public sealed class RateWindowTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TryStart_GivenABurst_StartsAsManyAsTheLimitAndNoMore()
    {
        RateWindow window = new(perSecond: 3);

        window.Room(Now).ShouldBe(3);
        window.TryStart(Now).ShouldBeTrue();
        window.TryStart(Now).ShouldBeTrue();
        window.TryStart(Now).ShouldBeTrue();

        window.TryStart(Now).ShouldBeFalse();
        window.Room(Now).ShouldBe(0);
    }

    [Fact]
    public void TryStart_GivenAFullWindow_StartsTheNextASecondAfterTheOneItReplacesAndNotATickSooner()
    {
        RateWindow window = new(perSecond: 2);
        window.TryStart(Now).ShouldBeTrue();
        window.TryStart(Now.AddMilliseconds(400)).ShouldBeTrue();

        window.TryStart(Now + RateWindow.Span - TimeSpan.FromTicks(1)).ShouldBeFalse();
        window.TryStart(Now + RateWindow.Span).ShouldBeTrue();
        window.TryStart(Now.AddMilliseconds(1399)).ShouldBeFalse();
        window.TryStart(Now.AddMilliseconds(1400)).ShouldBeTrue();
    }

    [Fact]
    public void TryStart_GivenMoreDemandThanTheLimit_NeverStartsMoreInAnyOneSecondAndWastesLittle()
    {
        const int limit = 10;
        RateWindow window = new(limit);
        List<DateTimeOffset> started = [];
        DateTimeOffset at = Now;

        for (int i = 0; i < 5_000; i++)
        {
            at += TimeSpan.FromMilliseconds(i * 7919 % 40);

            if (window.TryStart(at))
            {
                started.Add(at);
            }
        }

        for (int i = 0; i + limit < started.Count; i++)
        {
            (started[i + limit] - started[i]).ShouldBeGreaterThanOrEqualTo(RateWindow.Span);
        }

        double seconds = (at - Now).TotalSeconds;
        started.Count.ShouldBeGreaterThan((int)(0.95 * limit * seconds));
    }

    [Fact]
    public void RoomAt_GivenAFullWindow_IsASecondAfterTheStartThatWillMakeRoom()
    {
        RateWindow window = new(perSecond: 2);

        window.RoomAt(Now).ShouldBeNull();

        window.TryStart(Now).ShouldBeTrue();
        window.TryStart(Now.AddMilliseconds(250)).ShouldBeTrue();

        window.RoomAt(Now.AddMilliseconds(300)).ShouldBe(Now + RateWindow.Span);
        window.RoomAt(Now + RateWindow.Span).ShouldBeNull();
    }

    [Fact]
    public void LimitTo_GivenALowerLimit_HoldsToItAtOnceAndRemembersWhatAlreadyStarted()
    {
        RateWindow window = new(perSecond: 3);
        window.TryStart(Now).ShouldBeTrue();
        window.TryStart(Now.AddMilliseconds(100)).ShouldBeTrue();
        window.TryStart(Now.AddMilliseconds(200)).ShouldBeTrue();

        window.LimitTo(1);

        window.PerSecond.ShouldBe(1);
        window.Room(Now.AddMilliseconds(300)).ShouldBe(0);
        window.RoomAt(Now.AddMilliseconds(300)).ShouldBe(Now.AddMilliseconds(1200));
        window.TryStart(Now.AddMilliseconds(1199)).ShouldBeFalse();
        window.TryStart(Now.AddMilliseconds(1200)).ShouldBeTrue();
    }
}