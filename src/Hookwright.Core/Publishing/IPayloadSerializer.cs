namespace Hookwright.Core.Publishing;

/// <summary>
/// Turns what a host publishes into the JSON that is sent as an event's <c>data</c>.
/// </summary>
public interface IPayloadSerializer
{
    /// <summary>
    /// Serialises one payload. The result must be one JSON value.
    /// </summary>
    /// <typeparam name="TPayload">The type of the payload.</typeparam>
    string Serialize<TPayload>(TPayload payload);
}