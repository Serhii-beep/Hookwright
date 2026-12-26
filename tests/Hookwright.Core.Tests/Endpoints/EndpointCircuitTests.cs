using System.Collections.Concurrent;

using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;

namespace Hookwright.Core.Tests.Endpoints;

public sealed class EndpointCircuitTests
{
    private const int Concurrency = 64;

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DisableAfter = TimeSpan.FromDays(5);

    [Fact]
    public void Constructor_GivenAnEndpointNeverSeenFailing_StartsHealthyAtFullConcurrency()
    {
        EndpointCircuit circuit = Circuit();

        circuit.Health.ShouldBe(EndpointHealth.Healthy);
        circuit.Limit.ShouldBe(Concurrency);
        circuit.InFlight.ShouldBe(0);
        circuit.ConsecutiveFailures.ShouldBe(0);
        circuit.FailingSince.ShouldBeNull();
        circuit.ReopensAt.ShouldBeNull();
    }

    [Theory]
    [InlineData(2, Concurrency, EndpointHealth.Healthy)]
    [InlineData(3, 32, EndpointHealth.Degraded)]
    [InlineData(5, 8, EndpointHealth.Degraded)]
    [InlineData(9, 1, EndpointHealth.Degraded)]
    public void Constructor_GivenPersistedFailures_StartsWhereTheEndpointWas(int failures, int limit, EndpointHealth health)
    {
        EndpointCircuit circuit = Circuit(failures: failures);

        circuit.ConsecutiveFailures.ShouldBe(failures);
        circuit.Limit.ShouldBe(limit);
        circuit.Health.ShouldBe(health);
    }

    [Fact]
    public void Constructor_GivenPersistedFailuresPastTheOpeningPoint_StartsOpenWithAProbeDueAtOnce()
    {
        EndpointCircuit circuit = Circuit(failures: 12, failingSince: Now.AddHours(-1));

        circuit.Health.ShouldBe(EndpointHealth.Failing);
        circuit.FailingSince.ShouldBe(Now.AddHours(-1));
        circuit.TryAdmit(Now).ShouldBe(new Admission.Granted(isProbe: true));
        circuit.TryAdmit(Now).ShouldBe(new Admission.Refused(null));
    }

    [Theory]
    [InlineData(0, 60, 5, 0)]
    [InlineData(64, 0, 5, 0)]
    [InlineData(64, 60, 0, 0)]
    [InlineData(64, 60, 5, -1)]
    public void Constructor_GivenAnImpossibleArgument_Throws(int concurrency, int cooldownSeconds, int disableAfterDays, int failures)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new EndpointCircuit(
            concurrency, TimeSpan.FromSeconds(cooldownSeconds), TimeSpan.FromDays(disableAfterDays), failures, null));
    }

    [Fact]
    public void TryAdmit_Always_GrantsNoMoreThanTheLimitAtOnce()
    {
        EndpointCircuit circuit = Circuit(concurrency: 3);

        Admission.Granted first = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();
        circuit.TryAdmit(Now).ShouldBe(new Admission.Granted(isProbe: false));
        circuit.TryAdmit(Now).ShouldBe(new Admission.Granted(isProbe: false));
        circuit.TryAdmit(Now).ShouldBe(new Admission.Refused(null));
        circuit.InFlight.ShouldBe(3);

        circuit.Record(first, AttemptOutcome.Succeeded, Now);

        circuit.InFlight.ShouldBe(2);
        circuit.TryAdmit(Now).ShouldBe(new Admission.Granted(isProbe: false));
    }

    [Fact]
    public void Record_GivenFailuresInARow_HalvesTheLimitFromTheThirdToAFloorOfOne()
    {
        EndpointCircuit circuit = Circuit();
        List<int> limits = [];
        List<CircuitChange> changes = [];

        for (int i = 0; i < 9; i++)
        {
            changes.Add(Fail(circuit, Now.AddSeconds(i)));
            limits.Add(circuit.Limit);
        }

        limits.ShouldBe([64, 64, 32, 16, 8, 4, 2, 1, 1]);
        changes.ShouldBe(
        [
            CircuitChange.None,
            CircuitChange.None,
            CircuitChange.Degraded,
            CircuitChange.None,
            CircuitChange.None,
            CircuitChange.None,
            CircuitChange.None,
            CircuitChange.None,
            CircuitChange.None
        ]);
        circuit.Health.ShouldBe(EndpointHealth.Degraded);
        circuit.ConsecutiveFailures.ShouldBe(9);
        circuit.FailingSince.ShouldBe(Now);
    }

    [Fact]
    public void Record_GivenTheTenthFailure_OpensTheCircuitForTheCooldown()
    {
        EndpointCircuit circuit = Circuit(failures: 9);

        Fail(circuit, Now).ShouldBe(CircuitChange.Opened);

        circuit.Health.ShouldBe(EndpointHealth.Failing);
        circuit.ReopensAt.ShouldBe(Now + Cooldown);
        circuit.TryAdmit(Now + Cooldown - TimeSpan.FromTicks(1)).ShouldBe(new Admission.Refused(Now + Cooldown));
    }

    [Fact]
    public void TryAdmit_OnceTheCooldownIsOver_GrantsExactlyOneProbe()
    {
        EndpointCircuit circuit = Open();
        DateTimeOffset reopened = Now + Cooldown;

        circuit.TryAdmit(reopened).ShouldBe(new Admission.Granted(isProbe: true));

        circuit.Health.ShouldBe(EndpointHealth.Recovering);
        circuit.InFlight.ShouldBe(1);
        circuit.TryAdmit(reopened).ShouldBe(new Admission.Refused(null));
    }

    [Fact]
    public void Record_GivenAProbeThatIsAnswered_ClosesTheCircuitAtALimitOfOne()
    {
        EndpointCircuit circuit = Open();
        DateTimeOffset reopened = Now + Cooldown;
        Admission.Granted probe = circuit.TryAdmit(reopened).ShouldBeOfType<Admission.Granted>();

        circuit.Record(probe, AttemptOutcome.Succeeded, reopened).ShouldBe(CircuitChange.Closed);

        circuit.Health.ShouldBe(EndpointHealth.Degraded);
        circuit.Limit.ShouldBe(1);
        circuit.ReopensAt.ShouldBeNull();
        circuit.ConsecutiveFailures.ShouldBe(0);
        circuit.FailingSince.ShouldBeNull();
    }

    [Fact]
    public void Record_GivenAnswersAfterAClose_DoublesTheLimitUntilTheEndpointHasRecovered()
    {
        EndpointCircuit circuit = Closed();
        List<int> limits = [];
        List<CircuitChange> changes = [];

        for (int i = 0; i < 6; i++)
        {
            changes.Add(Answer(circuit, Now.AddMinutes(2).AddSeconds(i)));
            limits.Add(circuit.Limit);
        }

        limits.ShouldBe([2, 4, 8, 16, 32, 64]);
        changes.ShouldBe(
        [
            CircuitChange.None,
            CircuitChange.None,
            CircuitChange.None,
            CircuitChange.None,
            CircuitChange.None,
            CircuitChange.Recovered
        ]);
        circuit.Health.ShouldBe(EndpointHealth.Healthy);
    }

    [Fact]
    public void Record_GivenAProbeThatFails_ReopensTheCircuitForAnotherCooldown()
    {
        EndpointCircuit circuit = Open();
        DateTimeOffset reopened = Now + Cooldown;
        Admission.Granted probe = circuit.TryAdmit(reopened).ShouldBeOfType<Admission.Granted>();

        circuit.Record(probe, AttemptOutcome.ServerError, reopened).ShouldBe(CircuitChange.Opened);

        circuit.Health.ShouldBe(EndpointHealth.Failing);
        circuit.ReopensAt.ShouldBe(reopened + Cooldown);
        circuit.ConsecutiveFailures.ShouldBe(11);
        circuit.TryAdmit(reopened).ShouldBe(new Admission.Refused(reopened + Cooldown));
    }

    [Fact]
    public void Record_GivenAProbeThatCouldNotBeSent_LeavesTheCircuitOpenForTheNextProbe()
    {
        EndpointCircuit circuit = Open();
        DateTimeOffset reopened = Now + Cooldown;
        Admission.Granted probe = circuit.TryAdmit(reopened).ShouldBeOfType<Admission.Granted>();

        circuit.Record(probe, AttemptOutcome.Unsendable, reopened).ShouldBe(CircuitChange.None);

        circuit.Health.ShouldBe(EndpointHealth.Failing);
        circuit.TryAdmit(reopened).ShouldBe(new Admission.Granted(isProbe: true));
    }

    [Fact]
    public void Record_GivenARefusal_CountsItAsAnAnswer()
    {
        EndpointCircuit circuit = Circuit(failures: 5, failingSince: Now.AddMinutes(-5));

        Answer(circuit, Now, AttemptOutcome.Rejected);

        circuit.ConsecutiveFailures.ShouldBe(0);
        circuit.FailingSince.ShouldBeNull();
        circuit.Limit.ShouldBe(16);
    }

    [Theory]
    [InlineData(AttemptOutcome.Gone)]
    [InlineData(AttemptOutcome.Unsendable)]
    public void Record_GivenAnOutcomeThatSaysNothingAboutTheEndpoint_OnlyFreesTheSlot(AttemptOutcome outcome)
    {
        EndpointCircuit circuit = Circuit(failures: 4, failingSince: Now.AddMinutes(-1));
        Admission.Granted granted = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();

        circuit.Record(granted, outcome, Now).ShouldBe(CircuitChange.None);

        circuit.InFlight.ShouldBe(0);
        circuit.ConsecutiveFailures.ShouldBe(4);
        circuit.FailingSince.ShouldBe(Now.AddMinutes(-1));
        circuit.Limit.ShouldBe(16);
    }

    [Fact]
    public void Record_GivenAResultAdmittedBeforeTheCircuitOpened_LetsOnlyTheProbeSpeak()
    {
        EndpointCircuit circuit = Circuit();
        Admission.Granted[] admitted =
        [
            .. Enumerable.Range(0, 11).Select(_ => circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>())
        ];

        for (int i = 0; i < 10; i++)
        {
            circuit.Record(admitted[i], AttemptOutcome.ServerError, Now);
        }

        circuit.Health.ShouldBe(EndpointHealth.Failing);

        circuit.Record(admitted[10], AttemptOutcome.Succeeded, Now.AddSeconds(1)).ShouldBe(CircuitChange.None);

        circuit.Health.ShouldBe(EndpointHealth.Failing);
        circuit.InFlight.ShouldBe(0);
        circuit.ConsecutiveFailures.ShouldBe(10);
    }

    [Fact]
    public void Release_Always_FreesTheSlotAndLearnsNothing()
    {
        EndpointCircuit circuit = Circuit(concurrency: 1);
        Admission.Granted granted = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();
        circuit.TryAdmit(Now).ShouldBe(new Admission.Refused(null));

        circuit.Release(granted);

        circuit.InFlight.ShouldBe(0);
        circuit.ConsecutiveFailures.ShouldBe(0);
        circuit.TryAdmit(Now).ShouldBe(new Admission.Granted(isProbe: false));
    }

    [Fact]
    public void Record_GivenAFailureAfterFailingForAsLongAsAllowed_ReportsExhaustion()
    {
        EndpointCircuit circuit = Circuit(failures: 4, failingSince: Now - DisableAfter);

        Fail(circuit, Now).ShouldBe(CircuitChange.Exhausted);

        circuit.ConsecutiveFailures.ShouldBe(5);
        circuit.FailingSince.ShouldBe(Now - DisableAfter);
    }

    [Fact]
    public void Record_GivenAFailureJustShortOfTheAllowance_DoesNotReportExhaustion()
    {
        EndpointCircuit circuit = Circuit(failures: 4, failingSince: Now - DisableAfter + TimeSpan.FromTicks(1));

        Fail(circuit, Now).ShouldBe(CircuitChange.None);
    }

    [Fact]
    public void Record_GivenAProbeThatFailsAfterTheAllowance_ReportsExhaustionRatherThanReopening()
    {
        EndpointCircuit circuit = Circuit(failures: 12, failingSince: Now - DisableAfter);
        Admission.Granted probe = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();

        circuit.Record(probe, AttemptOutcome.TimedOut, Now).ShouldBe(CircuitChange.Exhausted);
    }

    [Fact]
    public void Record_GivenTheFirstFailure_StartsTheFailingClockWhichAnAnswerStops()
    {
        EndpointCircuit circuit = Circuit();

        Fail(circuit, Now);
        circuit.FailingSince.ShouldBe(Now);
        Fail(circuit, Now.AddSeconds(1));
        circuit.FailingSince.ShouldBe(Now);

        Answer(circuit, Now.AddSeconds(2));

        circuit.FailingSince.ShouldBeNull();
        circuit.ConsecutiveFailures.ShouldBe(0);
        circuit.Health.ShouldBe(EndpointHealth.Healthy);
    }

    [Fact]
    public void Health_GivenAConcurrencyOfOne_ShowsDegradedByTheFailureCountAlone()
    {
        EndpointCircuit circuit = Circuit(concurrency: 1);

        for (int i = 0; i < 3; i++)
        {
            Fail(circuit, Now.AddSeconds(i));
        }

        circuit.Limit.ShouldBe(1);
        circuit.Health.ShouldBe(EndpointHealth.Degraded);
    }

    [Fact]
    public void TryAdmit_Always_HoldsTheLimitAcrossThreads()
    {
        EndpointCircuit circuit = Circuit(concurrency: 8);
        int inFlight = 0;
        int peak = 0;

        Parallel.For(0, 10_000, _ =>
        {
            if (circuit.TryAdmit(Now) is not Admission.Granted granted)
            {
                return;
            }

            RaiseTo(ref peak, Interlocked.Increment(ref inFlight));
            Interlocked.Decrement(ref inFlight);
            circuit.Record(granted, AttemptOutcome.Succeeded, Now);
        });

        peak.ShouldBeLessThanOrEqualTo(8);
        circuit.InFlight.ShouldBe(0);
    }

    [Fact]
    public void Room_GivenAClosedCircuit_IsTheLimitLessWhatIsInFlightAndWhatIsExpected()
    {
        EndpointCircuit circuit = Circuit(concurrency: 4);

        circuit.Room(Now).ShouldBe(4);

        circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();
        circuit.Expect();
        circuit.Expect();

        circuit.InFlight.ShouldBe(1);
        circuit.Expected.ShouldBe(2);
        circuit.Room(Now).ShouldBe(1);
    }

    [Fact]
    public void Room_GivenALimitCutBelowWhatIsAlreadyOnItsWay_IsNone()
    {
        EndpointCircuit circuit = Circuit(concurrency: 4, failures: 2);

        for (int i = 0; i < 4; i++)
        {
            circuit.Expect();
        }

        Fail(circuit, Now);

        circuit.Limit.ShouldBe(2);
        circuit.Expected.ShouldBe(3);
        circuit.Room(Now).ShouldBe(0);
    }

    [Fact]
    public void Room_GivenAnOpenCircuit_IsItsOneProbeOnceTheCooldownIsOverAndNoneIsOutOrOnItsWay()
    {
        EndpointCircuit circuit = Open();
        DateTimeOffset reopened = Now + Cooldown;

        circuit.Room(reopened - TimeSpan.FromTicks(1)).ShouldBe(0);
        circuit.Room(reopened).ShouldBe(1);

        circuit.Expect();

        circuit.Room(reopened).ShouldBe(0);

        circuit.TryAdmit(reopened).ShouldBe(new Admission.Granted(isProbe: true));

        circuit.Room(reopened).ShouldBe(0);
    }

    [Fact]
    public void TryAdmit_GivenADeliveryThatWasExpected_CountsItInFlightAndExpectedNoLonger()
    {
        EndpointCircuit circuit = Circuit(concurrency: 2);
        circuit.Expect();
        circuit.Expect();

        circuit.TryAdmit(Now).ShouldBe(new Admission.Granted(isProbe: false));
        circuit.TryAdmit(Now).ShouldBe(new Admission.Granted(isProbe: false));

        circuit.Expected.ShouldBe(0);
        circuit.InFlight.ShouldBe(2);
        circuit.TryAdmit(Now).ShouldBe(new Admission.Refused(null));
    }

    [Fact]
    public void TryAdmit_GivenARefusal_StopsExpectingTheDeliveryAllTheSame()
    {
        EndpointCircuit circuit = Open();
        circuit.Expect();

        circuit.TryAdmit(Now).ShouldBe(new Admission.Refused(Now + Cooldown));

        circuit.Expected.ShouldBe(0);
    }

    [Fact]
    public void Withdraw_Always_StopsExpectingOneDeliveryAndNeverFewerThanNone()
    {
        EndpointCircuit circuit = Circuit(concurrency: 1);
        circuit.Expect();
        circuit.Room(Now).ShouldBe(0);

        circuit.Withdraw();
        circuit.Withdraw();

        circuit.Expected.ShouldBe(0);
        circuit.Room(Now).ShouldBe(1);
    }

    [Fact]
    public void RoomFreed_GivenASlotGivenBackByACircuitThatHadNoRoom_IsRaisedThenAndNotAgainWhileThereIsRoom()
    {
        EndpointCircuit circuit = Circuit(concurrency: 2);
        int freed = 0;
        circuit.RoomFreed += (_, _) => freed++;
        Admission.Granted first = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();
        Admission.Granted second = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();

        circuit.Record(first, AttemptOutcome.Succeeded, Now);

        freed.ShouldBe(1);

        circuit.Record(second, AttemptOutcome.Succeeded, Now);

        freed.ShouldBe(1);
    }

    [Fact]
    public void RoomFreed_GivenAReleaseOrAWithdrawalThatMakesRoom_IsRaised()
    {
        EndpointCircuit circuit = Circuit(concurrency: 1);
        int freed = 0;
        circuit.RoomFreed += (_, _) => freed++;

        circuit.Release(circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>());

        freed.ShouldBe(1);

        circuit.Expect();
        circuit.Withdraw();

        freed.ShouldBe(2);
    }

    [Fact]
    public void RoomFreed_GivenAProbe_IsRaisedWhenItIsAnsweredAndNotWhenItFails()
    {
        EndpointCircuit circuit = Open();
        int freed = 0;
        circuit.RoomFreed += (_, _) => freed++;
        DateTimeOffset reopened = Now + Cooldown;

        circuit.Record(circuit.TryAdmit(reopened).ShouldBeOfType<Admission.Granted>(), AttemptOutcome.ServerError, reopened);

        freed.ShouldBe(0);

        DateTimeOffset again = reopened + Cooldown;
        circuit.Record(circuit.TryAdmit(again).ShouldBeOfType<Admission.Granted>(), AttemptOutcome.Succeeded, again);

        freed.ShouldBe(1);
    }

    [Fact]
    public async Task TryAdmit_GivenNoMoreExpectedThanThereWasRoomFor_RefusesNoneOfThemAcrossThreads()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        EndpointCircuit circuit = Circuit(concurrency: 2);
        using BlockingCollection<int> onTheirWay = [];
        int refused = 0;
        Task[] workers =
        [
            .. Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(
                () =>
                {
                    foreach (int _ in onTheirWay.GetConsumingEnumerable(token))
                    {
                        if (circuit.TryAdmit(Now) is Admission.Granted granted)
                        {
                            Thread.Yield();
                            circuit.Record(granted, AttemptOutcome.Succeeded, Now);
                        }
                        else
                        {
                            Interlocked.Increment(ref refused);
                        }
                    }
                },
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default))
        ];

        try
        {
            for (int claimed = 0; claimed < 20_000;)
            {
                SpinWait.SpinUntil(() => circuit.Room(Now) > 0, TimeSpan.FromSeconds(10)).ShouldBeTrue();

                for (int room = circuit.Room(Now); room > 0; room--)
                {
                    circuit.Expect();
                    onTheirWay.Add(claimed++, token);
                }
            }
        }
        finally
        {
            onTheirWay.CompleteAdding();
            await Task.WhenAll(workers);
        }

        refused.ShouldBe(0);
        circuit.Expected.ShouldBe(0);
        circuit.InFlight.ShouldBe(0);
    }

    [Fact]
    public void LimitRate_GivenALimit_LetsNoMoreStartInASecondThanItSays()
    {
        EndpointCircuit circuit = Circuit(concurrency: 8);

        circuit.LimitRate(2);

        circuit.RateLimit.ShouldBe(2);
        circuit.Room(Now).ShouldBe(2);

        Answer(circuit, Now);
        Answer(circuit, Now);

        circuit.Room(Now).ShouldBe(0);
        circuit.RoomAt(Now).ShouldBe(Now.AddSeconds(1));
        circuit.TryAdmit(Now).ShouldBe(new Admission.Refused(Now.AddSeconds(1)));
        circuit.Room(Now.AddSeconds(1)).ShouldBe(2);
        circuit.RoomAt(Now.AddSeconds(1)).ShouldBeNull();
    }

    [Fact]
    public void Room_GivenARateLimit_CountsWhatIsExpectedAgainstItAsWell()
    {
        EndpointCircuit circuit = Circuit(concurrency: 8);
        circuit.LimitRate(3);

        circuit.Expect();
        circuit.Expect();

        circuit.Room(Now).ShouldBe(1);

        circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();
        circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();

        circuit.Room(Now).ShouldBe(1);
    }

    [Fact]
    public void LimitRate_GivenAChangedLimit_HoldsToItFromNowAndToNoneOnceItIsLifted()
    {
        EndpointCircuit circuit = Circuit(concurrency: 8);
        circuit.LimitRate(1);
        Answer(circuit, Now);
        circuit.Room(Now).ShouldBe(0);

        circuit.LimitRate(3);

        circuit.Room(Now).ShouldBe(2);

        circuit.LimitRate(null);

        circuit.RateLimit.ShouldBeNull();
        circuit.Room(Now).ShouldBe(8);
    }

    [Fact]
    public void RoomAt_GivenACircuitThatWaitsForASlotOrIsOpen_IsNullBecauseTheClockWillNotMakeRoom()
    {
        EndpointCircuit busy = Circuit(concurrency: 1);
        busy.LimitRate(5);
        busy.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();

        busy.Room(Now).ShouldBe(0);
        busy.RoomAt(Now).ShouldBeNull();
        Open().RoomAt(Now).ShouldBeNull();
    }

    [Fact]
    public void Record_GivenAFailureThatAsksForAPause_HoldsTheEndpointUntilItIsOver()
    {
        EndpointCircuit circuit = Circuit();
        Admission.Granted granted = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();
        DateTimeOffset until = Now.AddSeconds(2);

        circuit.Record(granted, AttemptOutcome.Throttled, Now, TimeSpan.FromSeconds(2)).ShouldBe(CircuitChange.Held);

        circuit.HeldUntil.ShouldBe(until);
        circuit.Room(Now).ShouldBe(0);
        circuit.RoomAt(Now).ShouldBe(until);
        circuit.TryAdmit(until - TimeSpan.FromTicks(1)).ShouldBe(new Admission.Refused(until));
        circuit.Room(until).ShouldBe(Concurrency);
        circuit.RoomAt(until).ShouldBeNull();
    }

    [Theory]
    [InlineData(AttemptOutcome.Throttled, 30, 30)]
    [InlineData(AttemptOutcome.ServerError, 30, 30)]
    [InlineData(AttemptOutcome.ServerError, 172_800, 3_600)]
    [InlineData(AttemptOutcome.Throttled, 0, 0)]
    [InlineData(AttemptOutcome.Throttled, null, 0)]
    [InlineData(AttemptOutcome.ServerError, null, 0)]
    [InlineData(AttemptOutcome.Succeeded, 30, 0)]
    public void Record_GivenWhatTheEndpointAskedFor_HoldsItThatLongButNoLongerThanTheLongestHoldAndOnlyAfterAFailure(
        AttemptOutcome outcome, int? pauseSeconds, int heldSeconds)
    {
        EndpointCircuit circuit = Circuit();
        Admission.Granted granted = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();
        TimeSpan? pause = pauseSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

        CircuitChange change = circuit.Record(granted, outcome, Now, pause);

        change.ShouldBe(heldSeconds > 0 ? CircuitChange.Held : CircuitChange.None);
        circuit.HeldUntil.ShouldBe(heldSeconds > 0 ? Now.AddSeconds(heldSeconds) : null);
        circuit.Room(Now).ShouldBe(heldSeconds > 0 ? 0 : Concurrency);
    }

    [Fact]
    public void Record_GivenAShorterPauseThanTheOneInForce_KeepsTheLongerOne()
    {
        EndpointCircuit circuit = Circuit();
        Admission.Granted first = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();
        Admission.Granted second = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();
        circuit.Record(first, AttemptOutcome.Throttled, Now, TimeSpan.FromSeconds(30)).ShouldBe(CircuitChange.Held);

        circuit.Record(second, AttemptOutcome.Throttled, Now.AddSeconds(1), TimeSpan.FromSeconds(1)).ShouldBe(CircuitChange.None);

        circuit.HeldUntil.ShouldBe(Now.AddSeconds(30));
    }

    [Fact]
    public void Record_GivenAProbeThatIsToldToWait_ReopensTheCircuitAndHoldsItForAsLongAsItWasTold()
    {
        EndpointCircuit circuit = Open();
        DateTimeOffset reopened = Now + Cooldown;
        Admission.Granted probe = circuit.TryAdmit(reopened).ShouldBeOfType<Admission.Granted>();

        circuit.Record(probe, AttemptOutcome.Throttled, reopened, TimeSpan.FromMinutes(5)).ShouldBe(CircuitChange.Opened);

        circuit.ReopensAt.ShouldBe(reopened + Cooldown);
        circuit.HeldUntil.ShouldBe(reopened.AddMinutes(5));
        circuit.Room(reopened + Cooldown).ShouldBe(0);
        circuit.TryAdmit(reopened + Cooldown).ShouldBe(new Admission.Refused(reopened.AddMinutes(5)));
        circuit.TryAdmit(reopened.AddMinutes(5)).ShouldBe(new Admission.Granted(isProbe: true));
    }


    [Fact]
    public void Reconcile_GivenARecordOfALaterRun_RestartsTheClockThere()
    {
        EndpointCircuit circuit = Circuit(failures: 4, failingSince: Now - DisableAfter);

        circuit.Reconcile(Now.AddHours(-1));

        circuit.FailingSince.ShouldBe(Now.AddHours(-1));
        circuit.ConsecutiveFailures.ShouldBe(4);
        Fail(circuit, Now).ShouldNotBe(CircuitChange.Exhausted);
    }

    [Fact]
    public void Reconcile_GivenNoRunOnRecord_StopsTheClockUntilTheNextFailure()
    {
        EndpointCircuit circuit = Circuit(failures: 12, failingSince: Now - DisableAfter);

        circuit.Reconcile(null);

        circuit.FailingSince.ShouldBeNull();
        circuit.ConsecutiveFailures.ShouldBe(12);
        circuit.Health.ShouldBe(EndpointHealth.Failing);

        Admission.Granted probe = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();

        circuit.Record(probe, AttemptOutcome.TimedOut, Now).ShouldBe(CircuitChange.Opened);
        circuit.FailingSince.ShouldBe(Now);
    }

    [Fact]
    public void Reconcile_GivenARecordOfTheSameRunOrAnEarlierOne_KeepsItsOwnClock()
    {
        EndpointCircuit circuit = Circuit(failures: 4, failingSince: Now.AddHours(-1));

        circuit.Reconcile(Now.AddHours(-1));
        circuit.FailingSince.ShouldBe(Now.AddHours(-1));

        circuit.Reconcile(Now.AddHours(-2));
        circuit.FailingSince.ShouldBe(Now.AddHours(-1));
    }

    [Fact]
    public void Reconcile_GivenACircuitThatIsTimingNoRun_LeavesItThatWay()
    {
        EndpointCircuit circuit = Circuit();

        circuit.Reconcile(Now - DisableAfter);

        circuit.FailingSince.ShouldBeNull();
        Fail(circuit, Now).ShouldBe(CircuitChange.None);
        circuit.FailingSince.ShouldBe(Now);
    }

    private static EndpointCircuit Circuit(int concurrency = Concurrency, int failures = 0, DateTimeOffset? failingSince = null)
    {
        return new EndpointCircuit(concurrency, Cooldown, DisableAfter, failures, failingSince);
    }

    private static EndpointCircuit Open()
    {
        EndpointCircuit circuit = Circuit(failures: 9, failingSince: Now.AddMinutes(-1));
        Fail(circuit, Now);

        return circuit;
    }

    private static EndpointCircuit Closed()
    {
        EndpointCircuit circuit = Open();
        DateTimeOffset reopened = Now + Cooldown;
        circuit.Record(circuit.TryAdmit(reopened).ShouldBeOfType<Admission.Granted>(), AttemptOutcome.Succeeded, reopened);

        return circuit;
    }

    private static CircuitChange Fail(EndpointCircuit circuit, DateTimeOffset at)
    {
        return circuit.Record(circuit.TryAdmit(at).ShouldBeOfType<Admission.Granted>(), AttemptOutcome.ServerError, at);
    }

    private static CircuitChange Answer(EndpointCircuit circuit, DateTimeOffset at, AttemptOutcome outcome = AttemptOutcome.Succeeded)
    {
        return circuit.Record(circuit.TryAdmit(at).ShouldBeOfType<Admission.Granted>(), outcome, at);
    }

    private static void RaiseTo(ref int peak, int seen)
    {
        int current = Volatile.Read(ref peak);

        while (current < seen)
        {
            int previous = Interlocked.CompareExchange(ref peak, seen, current);

            if (previous == current)
            {
                return;
            }

            current = previous;
        }
    }
}