using Hookwright.Core.Configuration;
using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Storage;
using Hookwright.Dispatch;
using Hookwright.Extensions.Hosting.Tests.Dispatch.Helpers;

namespace Hookwright.Extensions.Hosting.Tests.Dispatch;

public sealed class EndpointCircuitsTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    private static readonly CircuitOptions Circuit = new()
    {
        Cooldown = TimeSpan.FromMinutes(1),
        DisableAfter = TimeSpan.FromDays(5)
    };

    [Fact]
    public void For_GivenAnEndpointNotSeenBefore_SeedsItsCircuitFromTheClaim()
    {
        EndpointCircuits circuits = Circuits(connectionsPerEndpoint: 8);
        ClaimedDelivery claimed = TestDeliveries.Claimed(
            Now + Lease, WebhookEndpointId.New(), consecutiveFailures: 5, failingSince: Now.AddMinutes(-10));

        EndpointCircuit circuit = circuits.For(claimed);

        circuit.ConsecutiveFailures.ShouldBe(5);
        circuit.FailingSince.ShouldBe(Now.AddMinutes(-10));
        circuit.Limit.ShouldBe(1);
        circuit.Health.ShouldBe(EndpointHealth.Degraded);
        circuits.Count.ShouldBe(1);
        circuits.Find(claimed.EndpointId).ShouldBeSameAs(circuit);
    }

    [Fact]
    public void For_GivenAnEndpointSeenBefore_ReturnsItsCircuitWhateverTheClaimSays()
    {
        EndpointCircuits circuits = Circuits(connectionsPerEndpoint: 8);
        WebhookEndpointId endpoint = WebhookEndpointId.New();
        EndpointCircuit first = circuits.For(TestDeliveries.Claimed(Now + Lease, endpoint));

        EndpointCircuit second = circuits.For(TestDeliveries.Claimed(Now + Lease, endpoint, consecutiveFailures: 12));

        second.ShouldBeSameAs(first);
        second.ConsecutiveFailures.ShouldBe(0);
        circuits.Count.ShouldBe(1);
    }

    [Fact]
    public void For_Always_CapsTheCircuitAtTheConnectionsPerEndpointNotThePool()
    {
        EndpointCircuits circuits = new(
            new DeliveryOptions { MaxConcurrency = 64, MaxConnectionsPerEndpoint = 8 }, Circuit);

        circuits.For(TestDeliveries.Claimed(Now + Lease)).Limit.ShouldBe(8);
    }

    [Fact]
    public void Room_Always_NamesTheEndpointsWithLessRoomThanAnIdleOneAndSaysHowMuch()
    {
        EndpointCircuits circuits = Circuits(connectionsPerEndpoint: 2);
        ClaimedDelivery busy = TestDeliveries.Claimed(Now + Lease);
        ClaimedDelivery expected = TestDeliveries.Claimed(Now + Lease);
        ClaimedDelivery open = TestDeliveries.Claimed(Now + Lease, WebhookEndpointId.New(), consecutiveFailures: 10, failingSince: Now.AddHours(-1));
        ClaimedDelivery idle = TestDeliveries.Claimed(Now + Lease);

        circuits.For(busy).TryAdmit(Now).ShouldBeOfType<Admission.Granted>();
        circuits.For(busy).TryAdmit(Now).ShouldBeOfType<Admission.Granted>();
        circuits.For(expected).Expect();
        EndpointCircuit opened = circuits.For(open);
        opened.Record(opened.TryAdmit(Now).ShouldBeOfType<Admission.Granted>(), AttemptOutcome.ServerError, Now);
        circuits.For(idle);

        circuits.Room(Now).ShouldBe(
            new Dictionary<WebhookEndpointId, int> { [busy.EndpointId] = 0, [expected.EndpointId] = 1, [open.EndpointId] = 0 },
            ignoreOrder: true);
        circuits.Room(Now + Circuit.Cooldown)[open.EndpointId].ShouldBe(1);
    }

    [Fact]
    public void Room_GivenMoreEndpointsThanAClaimShouldName_KeepsTheClosedOnesTheTightestFirst()
    {
        EndpointCircuits circuits = Circuits(connectionsPerEndpoint: 4);

        for (int i = 0; i < EndpointCircuits.MaxLimited; i++)
        {
            circuits.For(TestDeliveries.Claimed(Now + Lease)).Expect();
        }

        ClaimedDelivery open = TestDeliveries.Claimed(
            Now + Lease, WebhookEndpointId.New(), EndpointHealth.Failing, consecutiveFailures: 10, failingSince: Now.AddHours(-1));
        circuits.For(open).TryAdmit(Now).ShouldBe(new Admission.Granted(isProbe: true));
        ClaimedDelivery full = TestDeliveries.Claimed(Now + Lease);

        for (int i = 0; i < 4; i++)
        {
            circuits.For(full).Expect();
        }

        IReadOnlyDictionary<WebhookEndpointId, int> room = circuits.Room(Now);

        room.Count.ShouldBe(EndpointCircuits.MaxLimited);
        room[full.EndpointId].ShouldBe(0);
        room.ShouldNotContainKey(open.EndpointId);
    }

    [Fact]
    public void RoomFreed_GivenAnEndpointThatHasRoomAgain_IsRaised()
    {
        EndpointCircuits circuits = Circuits(connectionsPerEndpoint: 1);
        int freed = 0;
        circuits.RoomFreed += (_, _) => freed++;
        EndpointCircuit circuit = circuits.For(TestDeliveries.Claimed(Now + Lease));
        Admission.Granted granted = circuit.TryAdmit(Now).ShouldBeOfType<Admission.Granted>();

        freed.ShouldBe(0);

        circuit.Record(granted, AttemptOutcome.Succeeded, Now);

        freed.ShouldBe(1);
    }


    [Fact]
    public void For_GivenAClaimThatShowsTheRunOfFailuresEnded_StopsTheCircuitsClock()
    {
        EndpointCircuits circuits = Circuits(connectionsPerEndpoint: 8);
        WebhookEndpointId endpoint = WebhookEndpointId.New();
        EndpointCircuit circuit = circuits.For(
            TestDeliveries.Claimed(Now + Lease, endpoint, EndpointHealth.Failing, consecutiveFailures: 12, failingSince: Now.AddDays(-6)));

        circuits.For(TestDeliveries.Claimed(Now + Lease, endpoint)).ShouldBeSameAs(circuit);

        circuit.FailingSince.ShouldBeNull();
        circuit.ConsecutiveFailures.ShouldBe(12);
        circuit.Health.ShouldBe(EndpointHealth.Failing);
    }

    [Fact]
    public void Find_GivenAnEndpointNotSeen_ReturnsNull()
    {
        Circuits(connectionsPerEndpoint: 8).Find(WebhookEndpointId.New()).ShouldBeNull();
    }

    private static EndpointCircuits Circuits(int connectionsPerEndpoint)
    {
        return new EndpointCircuits(new DeliveryOptions { MaxConnectionsPerEndpoint = connectionsPerEndpoint }, Circuit);
    }
}