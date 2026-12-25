using System.Text.Json;
using System.Text.Json.Serialization;

using Hookwright.Core.Publishing;

namespace Hookwright.Core.Tests.Publishing;

public sealed class JsonPayloadSerializerTests
{
    [Fact]
    public void Serialize_GivenAnObject_WritesItsPropertiesInSnakeCase()
    {
        string json = new JsonPayloadSerializer().Serialize(new OrderCreated(7, 42.5m));

        json.ShouldBe("""{"order_id":7,"total_due":42.5}""");
    }

    [Fact]
    public void Serialize_GivenAString_WritesAJsonString()
    {
        new JsonPayloadSerializer().Serialize("paid").ShouldBe("\"paid\"");
    }

    [Fact]
    public void Serialize_GivenJsonTheHostAlreadyHolds_PassesItThrough()
    {
        using JsonDocument held = JsonDocument.Parse("""{"OrderId":7,"lines":[1,2]}""");

        new JsonPayloadSerializer().Serialize(held.RootElement).ShouldBe("""{"OrderId":7,"lines":[1,2]}""");
    }

    [Fact]
    public void Serialize_GivenOptionsOfTheHostsOwn_UsesThem()
    {
        JsonPayloadSerializer serializer = new(new JsonSerializerOptions());

        serializer.Serialize(new OrderCreated(7, 42.5m)).ShouldBe("""{"OrderId":7,"TotalDue":42.5}""");
    }

    [Fact]
    public void Serialize_GivenAPayloadHeldAsItsBaseType_WritesTheWholeOfIt()
    {
        Happened held = new Refunded("order.refunded", 7);

        new JsonPayloadSerializer().Serialize(held).ShouldBe("""{"order_id":7,"name":"order.refunded"}""");
    }

    [Fact]
    public void Serialize_GivenAPayloadHeldAsAnInterface_WritesTheWholeOfIt()
    {
        IHappened held = new Refunded("order.refunded", 7);

        new JsonPayloadSerializer().Serialize(held).ShouldBe("""{"order_id":7,"name":"order.refunded"}""");
    }

    [Fact]
    public void Serialize_GivenABaseTypeThatNamesItsDerivedTypes_WritesItTheWayItAsks()
    {
        Shape held = new Circle(2);

        new JsonPayloadSerializer().Serialize(held).ShouldBe("""{"$type":"circle","radius":2}""");
    }

    [Fact]
    public void Serialize_GivenNothing_WritesNull()
    {
        new JsonPayloadSerializer().Serialize<Happened?>(null).ShouldBe("null");
    }

    private interface IHappened
    {
        string Name { get; }
    }

    private sealed record OrderCreated(int OrderId, decimal TotalDue);

    private abstract record Happened(string Name) : IHappened;

    private sealed record Refunded(string Name, int OrderId) : Happened(Name);

    [JsonDerivedType(typeof(Circle), "circle")]
    private abstract record Shape;

    private sealed record Circle(int Radius) : Shape;
}