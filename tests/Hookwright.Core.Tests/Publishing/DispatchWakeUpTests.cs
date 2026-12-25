using Hookwright.Core.Publishing;

namespace Hookwright.Core.Tests.Publishing;

public sealed class DispatchWakeUpTests
{
    [Fact]
    public void Wake_GivenNobodyListening_DoesNothing()
    {
        Should.NotThrow(() => new DispatchWakeUp().Wake());
    }

    [Fact]
    public void Wake_GivenAListener_TellsItEachTime()
    {
        DispatchWakeUp wakeUp = new();
        int heard = 0;
        wakeUp.Woken += (_, _) => heard++;

        wakeUp.Wake();
        wakeUp.Wake();

        heard.ShouldBe(2);
    }
}