using System.Text.Json.Serialization;

namespace Routines.LenovoBridge;

public sealed record BridgeRequest(
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("value")] string? Value = null);

public sealed record BridgeResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("data")] Dictionary<string, object?>? Data = null);
