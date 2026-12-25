using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hookwright.Core.Publishing;

/// <summary>
/// Serialises payloads with <see cref="JsonSerializer"/>. Property names are written in snake
/// case unless the options given say otherwise.
/// </summary>
/// <remarks>
/// A payload is written as what it is, not as what its variable was declared to be: one held as a
/// base type or an interface keeps the properties of its own type. The exception is a declared
/// type that names its derived types to the serialiser, which is written the way it asks. A
/// string is sent as a JSON string. JSON a host already holds goes through unchanged as a
/// <see cref="JsonElement"/> or a <see cref="JsonNode"/>.
/// </remarks>
public sealed class JsonPayloadSerializer : IPayloadSerializer
{
    private readonly JsonSerializerOptions _options;

    /// <summary>
    /// Creates the serialiser with snake case property names.
    /// </summary>
    public JsonPayloadSerializer()
        : this(new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })
    {

    }

    /// <summary>
    /// Creates the serialiser with the host's own options, which cannot be changed afterwards.
    /// </summary>
    public JsonPayloadSerializer(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.MakeReadOnly(populateMissingResolver: true);
        _options = options;
    }

    /// <inheritdoc />
    public string Serialize<TPayload>(TPayload payload)
    {
        Type actual = payload?.GetType() ?? typeof(TPayload);

        if (actual == typeof(TPayload) || _options.GetTypeInfo(typeof(TPayload)).PolymorphismOptions is not null)
        {
            return JsonSerializer.Serialize(payload, _options);
        }

        return JsonSerializer.Serialize(payload, actual, _options);
    }
}